using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace SkadiNet
{
    internal static class ZdoKeyPolicy
    {
        private static readonly HashSet<int> KnownHashes = new HashSet<int>();
        private static readonly HashSet<int> CriticalHashes = new HashSet<int>();
        private static readonly HashSet<int> VelocityLikeHashes = new HashSet<int>();
        private static readonly HashSet<int> PlayerLikeHashes = new HashSet<int>();
        private static readonly HashSet<int> ShipLikeHashes = new HashSet<int>();
        private static bool _ready;
        private static bool _loggedClassificationFailure;

        internal static bool Ready => _ready;

        internal static void Initialize()
        {
            KnownHashes.Clear();
            CriticalHashes.Clear();
            VelocityLikeHashes.Clear();
            PlayerLikeHashes.Clear();
            ShipLikeHashes.Clear();
            _ready = false;
            _loggedClassificationFailure = false;

            Type vars = ZdoReflection.ZDOVarsType;
            if (vars == null)
            {
                Plugin.Log?.LogWarning("ZDO key policy unavailable; payload reduction and adaptive ownership will fail closed.");
                return;
            }

            foreach (FieldInfo field in vars.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (field.FieldType != typeof(int)) continue;
                int hash;
                try { hash = (int)field.GetValue(null); }
                catch { continue; }
                KnownHashes.Add(hash);

                string n = field.Name.ToLowerInvariant();

                bool critical =
                    n.Contains("owner") || n.Contains("target") || n.Contains("health") || n.Contains("level") ||
                    n.Contains("spawn") || n.Contains("dead") || n.Contains("attack") || n.Contains("tame") ||
                    n.Contains("rider") || n.Contains("rudder") || n.Contains("bodyvel") || n.Contains("velocity") || n.Contains("velhash");

                bool velocityLike = n.Contains("vel") || n.Contains("velocity") || n.Contains("body") || n.Contains("initvel");

                // Used only by Profile A ownership scanner. False positives are safer than stealing player ZDOs.
                bool playerLike =
                    n.Contains("player") || n.Contains("username") || n.Contains("playername") ||
                    n.Contains("emote") || n.Contains("hair") || n.Contains("beard") ||
                    n.Contains("skin") || n.Contains("modelindex") || n.Contains("gender");

                bool shipLike =
                    n.Contains("ship") || n.Contains("rudder") || n.Contains("sail") ||
                    n.Contains("anchor") || n.Contains("waterlevel") || n.Contains("inwater") ||
                    n.Contains("forward") || n.Contains("ashlandsailer");

                if (critical) CriticalHashes.Add(hash);
                if (velocityLike) VelocityLikeHashes.Add(hash);
                if (playerLike) PlayerLikeHashes.Add(hash);
                if (shipLike) ShipLikeHashes.Add(hash);
            }

            _ready = KnownHashes.Count > 0 && HasRequiredExtraDataReaders();
            if (!_ready)
            {
                Plugin.Log?.LogWarning("ZDO key policy is incomplete; payload reduction and adaptive ownership will fail closed.");
                return;
            }

            if (ModConfig.DebugLogging.Value)
                Plugin.Log.LogInfo($"ZDO key policy initialized: known={KnownHashes.Count}, critical={CriticalHashes.Count}, velocityLike={VelocityLikeHashes.Count}, playerLike={PlayerLikeHashes.Count}, shipLike={ShipLikeHashes.Count}");
        }

        internal static bool ShouldNeverCull(int hash)
        {
            if (!_ready || !KnownHashes.Contains(hash)) return true;
            if (CriticalHashes.Contains(hash)) return true;
            if (VelocityLikeHashes.Contains(hash)) return true;
            return false;
        }

        internal static void ClassifyOwnership(object zdo, out bool playerLike, out bool shipLike)
        {
            playerLike = false;
            shipLike = false;
            if (!_ready || zdo == null)
            {
                playerLike = true;
                return;
            }

            object id = ZdoReflection.GetIdObject(zdo);
            if (id == null)
            {
                playerLike = true;
                return;
            }

            if (ClassifyGroup(ReflectionCache.ZDOExtraDataGetFloatsMethod, id, ref playerLike, ref shipLike)) return;
            if (ClassifyGroup(ReflectionCache.ZDOExtraDataGetVec3sMethod, id, ref playerLike, ref shipLike)) return;
            if (ClassifyGroup(ReflectionCache.ZDOExtraDataGetQuaternionsMethod, id, ref playerLike, ref shipLike)) return;
            if (ClassifyGroup(ReflectionCache.ZDOExtraDataGetIntsMethod, id, ref playerLike, ref shipLike)) return;
            if (ClassifyGroup(ReflectionCache.ZDOExtraDataGetLongsMethod, id, ref playerLike, ref shipLike)) return;
            if (ClassifyGroup(ReflectionCache.ZDOExtraDataGetStringsMethod, id, ref playerLike, ref shipLike)) return;
            ClassifyGroup(ReflectionCache.ZDOExtraDataGetByteArraysMethod, id, ref playerLike, ref shipLike);
        }

        private static bool ClassifyGroup(MethodInfo method, object id, ref bool playerLike, ref bool shipLike)
        {
            if (method == null || id == null)
                return FailClassification(ref playerLike, "missing extra-data reader or ZDO id");

            try
            {
                object list = method.Invoke(null, new[] { id });
                if (list == null) return false;
                if (!(list is IEnumerable enumerable))
                    return FailClassification(ref playerLike, $"unexpected extra-data type {list.GetType().FullName}");

                foreach (object entry in enumerable)
                {
                    if (entry == null)
                        return FailClassification(ref playerLike, "null extra-data entry");
                    if (!ReflectionCache.TryReadKeyValueKey(entry, out int key))
                        return FailClassification(ref playerLike, $"unsupported extra-data entry {entry.GetType().FullName}");
                    if (PlayerLikeHashes.Contains(key)) playerLike = true;
                    if (ShipLikeHashes.Contains(key)) shipLike = true;
                    if (playerLike && shipLike) return true;
                }
            }
            catch (Exception ex)
            {
                return FailClassification(ref playerLike, ex.Message);
            }
            return false;
        }

        private static bool HasRequiredExtraDataReaders()
        {
            return ReflectionCache.ZDOExtraDataGetFloatsMethod != null &&
                   ReflectionCache.ZDOExtraDataGetVec3sMethod != null &&
                   ReflectionCache.ZDOExtraDataGetQuaternionsMethod != null &&
                   ReflectionCache.ZDOExtraDataGetIntsMethod != null &&
                   ReflectionCache.ZDOExtraDataGetLongsMethod != null &&
                   ReflectionCache.ZDOExtraDataGetStringsMethod != null &&
                   ReflectionCache.ZDOExtraDataGetByteArraysMethod != null;
        }

        private static bool FailClassification(ref bool playerLike, string reason)
        {
            playerLike = true;
            if (!_loggedClassificationFailure)
            {
                _loggedClassificationFailure = true;
                Plugin.Log?.LogWarning($"ZDO ownership classification failed closed: {reason}");
            }
            return true;
        }
    }
}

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
        private static readonly HashSet<int> PlayerLikeHashes = new HashSet<int>();
        private static readonly HashSet<int> ShipLikeHashes = new HashSet<int>();
        private static bool _ownershipReady;
        private static bool _loggedClassificationFailure;

        internal static bool OwnershipReady => _ownershipReady;

        internal static void Initialize()
        {
            KnownHashes.Clear();
            CriticalHashes.Clear();
            PlayerLikeHashes.Clear();
            ShipLikeHashes.Clear();
            _ownershipReady = false;
            _loggedClassificationFailure = false;

            Type vars = ReflectionCache.ZDOVarsType;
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
                    n.Contains("rider") || n.Contains("rudder") || n.Contains("vel") || n.Contains("body");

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
                if (playerLike) PlayerLikeHashes.Add(hash);
                if (shipLike) ShipLikeHashes.Add(hash);
            }

            _ownershipReady =
                KnownHashes.Count > 0 &&
                PlayerLikeHashes.Count > 0 &&
                ShipLikeHashes.Count > 0 &&
                ReflectionCache.ZDOExtraDataGetDataMethod != null;
            if (!_ownershipReady)
            {
                Plugin.Log?.LogWarning("ZDO ownership classification is incomplete; adaptive ownership will fail closed.");
                return;
            }

        }

        internal static bool ShouldNeverCull(int hash)
        {
            if (KnownHashes.Count == 0 || !KnownHashes.Contains(hash)) return true;
            if (CriticalHashes.Contains(hash)) return true;
            return false;
        }

        internal static void ClassifyOwnership(object zdo, out bool playerLike, out bool shipLike)
        {
            playerLike = false;
            shipLike = false;
            if (!_ownershipReady || zdo == null)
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

            try
            {
                MethodInfo reader = ReflectionCache.ZDOExtraDataGetDataMethod;
                if (reader == null)
                {
                    FailClassification(ref playerLike, "missing extra-data reader");
                    return;
                }
                // GetData copies all seven groups. Keep the results local to this scan;
                // the connection output is not an ownership-classification policy.
                object[] groups = { id, null, null, null, null, null, null, null, null };
                reader.Invoke(null, groups);
                for (int i = 1; i <= 7; i++)
                    if (ClassifyGroup(groups[i], ref playerLike, ref shipLike)) return;
            }
            catch (Exception ex)
            {
                FailClassification(ref playerLike, ex.Message);
            }
        }

        private static bool ClassifyGroup(object list, ref bool playerLike, ref bool shipLike)
        {
            try
            {
                if (list == null)
                    return FailClassification(ref playerLike, "missing extra-data group");
                if (!(list is IEnumerable enumerable))
                    return FailClassification(ref playerLike, $"unexpected extra-data type {list.GetType().FullName}");

                foreach (object entry in enumerable)
                {
                    if (entry == null)
                        return FailClassification(ref playerLike, "null extra-data entry");
                    if (!ReflectionCache.TryReadKeyValueKey(entry, out int key))
                        return FailClassification(ref playerLike, $"unsupported extra-data entry {entry.GetType().FullName}");
                    if (PlayerLikeHashes.Contains(key))
                    {
                        playerLike = true;
                        return true;
                    }
                    if (ShipLikeHashes.Contains(key)) shipLike = true;
                }
            }
            catch (Exception ex)
            {
                return FailClassification(ref playerLike, ex.Message);
            }
            return false;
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

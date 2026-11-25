using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

namespace SkadiNet
{
    internal static class ZdoKeyPolicy
    {
        private static readonly HashSet<int> KnownHashes = new HashSet<int>();
        private static readonly HashSet<int> CriticalHashes = new HashSet<int>();
        private static readonly HashSet<int> PlayerLikeHashes = new HashSet<int>();
        private static readonly HashSet<int> ShipLikeHashes = new HashSet<int>();
        private static GroupKeys[] _groups;
        private static bool _loggedClassificationFailure;

        internal static bool OwnershipReady => _groups != null;

        // Both the older lists and the array-backed views expose Count and an int indexer.
        // Bind against each exact out type once, so individual keys need no boxing or reflection.
        private sealed class GroupKeys
        {
            internal readonly Func<object, int> Count;
            internal readonly Func<object, int, int> KeyAt;

            internal GroupKeys(Type groupType)
            {
                var group = Expression.Parameter(typeof(object), "group");
                var index = Expression.Parameter(typeof(int), "index");
                var typed = Expression.Convert(group, groupType);
                Count = Expression.Lambda<Func<object, int>>(Expression.Property(typed, "Count"), group).Compile();
                var entry = Expression.Property(typed, "Item", index);
                KeyAt = Expression.Lambda<Func<object, int, int>>(Expression.Property(entry, "Key"), group, index).Compile();
            }
        }

        internal static void Initialize()
        {
            KnownHashes.Clear();
            CriticalHashes.Clear();
            PlayerLikeHashes.Clear();
            ShipLikeHashes.Clear();
            _groups = null;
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

            var reader = ReflectionCache.ZDOExtraDataGetDataMethod;
            if (KnownHashes.Count == 0 || PlayerLikeHashes.Count == 0 || ShipLikeHashes.Count == 0 || reader == null)
            {
                Plugin.Log?.LogWarning("ZDO ownership classification is incomplete; adaptive ownership will fail closed.");
                return;
            }
            try
            {
                ParameterInfo[] parameters = reader.GetParameters();
                var groups = new GroupKeys[parameters.Length - 2]; // exclude ID and connection
                for (int i = 0; i < groups.Length; i++)
                    groups[i] = new GroupKeys(parameters[i + 1].ParameterType.GetElementType());
                _groups = groups;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"Cannot read ZDO ownership keys; adaptive ownership will fail closed: {ex.Message}");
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
            if (!OwnershipReady || zdo == null)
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
                // 1.0.30 returns views of live storage. Consume them during this scan only.
                object[] groups = { id, null, null, null, null, null, null, null, null };
                reader.Invoke(null, groups);
                for (int i = 0; i < _groups.Length; i++)
                    if (ClassifyGroup(i, groups[i + 1], ref playerLike, ref shipLike)) return;
            }
            catch (Exception ex)
            {
                FailClassification(ref playerLike, ex.Message);
            }
        }

        private static bool ClassifyGroup(int index, object group, ref bool playerLike, ref bool shipLike)
        {
            try
            {
                GroupKeys keys = _groups[index];
                int count = keys.Count(group);
                if (count < 0) return FailClassification(ref playerLike, "invalid extra-data group count");
                for (int i = 0; i < count; i++)
                {
                    int key = keys.KeyAt(group, i);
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

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SkadiNet
{
    // Only the creature-specific, already-decided write bypasses the generic filter.
    // Nested setters restore the previous scope; unrelated ZDOs/keys keep normal policy.
    internal readonly struct CreatureQuaternionWriteScope : IDisposable
    {
        [ThreadStatic] private static object _zdo;
        [ThreadStatic] private static int _hash;
        private readonly object _previousZdo;
        private readonly int _previousHash;

        internal CreatureQuaternionWriteScope(object zdo, int hash)
        {
            _previousZdo = _zdo;
            _previousHash = _hash;
            _zdo = zdo;
            _hash = hash;
        }

        internal static bool Contains(object zdo, int hash) => zdo != null && ReferenceEquals(_zdo, zdo) && _hash == hash;
        public void Dispose() { _zdo = _previousZdo; _hash = _previousHash; }
    }

    internal enum PayloadCullValueKind : byte
    {
        Vector3,
        Quaternion
    }

    internal readonly struct PayloadCullKey : IEquatable<PayloadCullKey>
    {
        private readonly ZdoIdKey _zdoId;
        private readonly int _hash;
        private readonly PayloadCullValueKind _kind;

        internal PayloadCullKey(ZdoIdKey zdoId, int hash, PayloadCullValueKind kind)
        {
            _zdoId = zdoId;
            _hash = hash;
            _kind = kind;
        }

        public bool Equals(PayloadCullKey other)
        {
            return _zdoId.Equals(other._zdoId) && _hash == other._hash && _kind == other._kind;
        }

        public override bool Equals(object obj)
        {
            return obj is PayloadCullKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = _zdoId.GetHashCode();
                hash = hash * 31 + _hash;
                hash = hash * 31 + (int)_kind;
                return hash;
            }
        }
    }

    internal static class PayloadCullState
    {
        private const int MaxEntries = 65536;
        private const double MinEntryTtlSeconds = 60.0;
        private const double PruneIntervalSeconds = 30.0;

        private static readonly Dictionary<PayloadCullKey, double> LastAllowedByZdoKey = new Dictionary<PayloadCullKey, double>();
        private static readonly object Lock = new object();
        private static double _nextPruneTime;

        internal static bool ShouldAllowByTime(object zdo, int hash, PayloadCullValueKind kind)
        {
            if (!TryBuildKey(zdo, hash, kind, out PayloadCullKey key)) return true;

            float forceRefresh = Math.Max(0.05f, EffectiveConfig.PayloadForceRefreshSeconds);
            double now = Time.realtimeSinceStartupAsDouble;

            lock (Lock)
            {
                PruneIfDue(now);
                if (LastAllowedByZdoKey.TryGetValue(key, out double last))
                {
                    if (now - last < forceRefresh) return false;
                    LastAllowedByZdoKey[key] = now;
                    return true;
                }

                if (LastAllowedByZdoKey.Count >= MaxEntries) return true;
                LastAllowedByZdoKey.Add(key, now);
                return true;
            }
        }

        internal static void MarkAllowed(object zdo, int hash, PayloadCullValueKind kind)
        {
            if (!TryBuildKey(zdo, hash, kind, out PayloadCullKey key)) return;

            double now = Time.realtimeSinceStartupAsDouble;
            lock (Lock)
            {
                PruneIfDue(now);
                if (LastAllowedByZdoKey.ContainsKey(key) || LastAllowedByZdoKey.Count < MaxEntries)
                    LastAllowedByZdoKey[key] = now;
            }
        }

        private static void PruneIfDue(double now)
        {
            if (now < _nextPruneTime) return;
            _nextPruneTime = now + PruneIntervalSeconds;

            double ttl = Math.Max(MinEntryTtlSeconds, Math.Max(0.05f, EffectiveConfig.PayloadForceRefreshSeconds) * 20.0);
            var expired = new List<PayloadCullKey>();
            foreach (KeyValuePair<PayloadCullKey, double> pair in LastAllowedByZdoKey)
            {
                if (now - pair.Value >= ttl)
                    expired.Add(pair.Key);
            }

            foreach (PayloadCullKey key in expired)
                LastAllowedByZdoKey.Remove(key);
        }

        private static bool TryBuildKey(object zdo, int hash, PayloadCullValueKind kind, out PayloadCullKey key)
        {
            key = default;
            if (!ZdoReflection.TryGetIdKey(zdo, out ZdoIdKey zdoId)) return false;
            key = new PayloadCullKey(zdoId, hash, kind);
            return true;
        }
    }

    [HarmonyPatch]
    internal static class ZDOSetVector3ReducerPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type zdo = ReflectionCache.ZDOType ?? AccessTools.TypeByName("ZDO");
            return zdo == null ? null : AccessTools.Method(zdo, "Set", new[] { typeof(int), typeof(Vector3) });
        }

        private static bool Prefix(object __instance, int __0, Vector3 __1)
        {
            if (!EffectiveConfig.PayloadReducerEnabled) return true;
            if (__instance == null || ReflectionCache.ZDOGetVec3Method == null) return true;

            int hash = __0;
            Vector3 value = __1;
            if (ZdoKeyPolicy.ShouldNeverCull(hash)) return true;

            try
            {
                Vector3 current = (Vector3)ReflectionCache.ZDOGetVec3Method.Invoke(__instance, new object[] { hash, Vector3.zero });
                float threshold = Math.Max(0f, EffectiveConfig.PayloadVec3CullSize);
                bool smallDelta = (current - value).sqrMagnitude < threshold * threshold;
                if (!smallDelta)
                {
                    PayloadCullState.MarkAllowed(__instance, hash, PayloadCullValueKind.Vector3);
                    return true;
                }

                // Safety valve missing from plain threshold culling: even tiny changes are allowed periodically.
                if (PayloadCullState.ShouldAllowByTime(__instance, hash, PayloadCullValueKind.Vector3))
                    return true;

                return false;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch]
    internal static class ZDOSetQuaternionReducerPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type zdo = ReflectionCache.ZDOType ?? AccessTools.TypeByName("ZDO");
            return zdo == null ? null : AccessTools.Method(zdo, "Set", new[] { typeof(int), typeof(Quaternion) });
        }

        private static bool Prefix(object __instance, int __0, Quaternion __1)
        {
            if (CreatureQuaternionWriteScope.Contains(__instance, __0)) return true;
            if (!EffectiveConfig.PayloadReducerEnabled) return true;
            if (__instance == null || ReflectionCache.ZDOGetQuaternionMethod == null) return true;

            int hash = __0;
            Quaternion value = __1;
            if (ZdoKeyPolicy.ShouldNeverCull(hash)) return true;

            try
            {
                Quaternion current = (Quaternion)ReflectionCache.ZDOGetQuaternionMethod.Invoke(__instance, new object[] { hash, Quaternion.identity });
                float dot = Math.Abs(Quaternion.Dot(current, value));
                bool smallDelta = dot > EffectiveConfig.PayloadQuaternionDotThreshold;
                if (!smallDelta)
                {
                    PayloadCullState.MarkAllowed(__instance, hash, PayloadCullValueKind.Quaternion);
                    return true;
                }

                // Safety valve missing from plain threshold culling: even tiny changes are allowed periodically.
                if (PayloadCullState.ShouldAllowByTime(__instance, hash, PayloadCullValueKind.Quaternion))
                    return true;

                return false;
            }
            catch { return true; }
        }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace SkadiNet
{
    internal enum OwnershipCandidateReason
    {
        Generic,
        CombatTarget,
        DisconnectedOwner,
        LongUnownedPersistent
    }

    internal sealed class OwnerState
    {
        public double LastOwnerChangeTime;
        public double LastSeenUnownedTime;
        public double LastTouchedTime;
        public long CombatTargetUid;
        public double CombatTargetHintTime;
    }

    internal sealed class OwnerCandidate
    {
        public long Uid;
        public float Distance;
        public float Quality;
        public float Score;
    }

    internal static class OwnershipManager
    {
        private const int MaxOwnerStates = 50000;
        private const double OwnerStateTtlSeconds = 600.0;
        private const double OwnerStatePruneIntervalSeconds = 30.0;

        private static readonly Dictionary<ZdoIdKey, OwnerState> ByZdoId = new Dictionary<ZdoIdKey, OwnerState>();
        private static double _nextProfileAScan;
        private static double _nextOwnerStatePrune;
        private static int _sectorCursor;
        private static int _bucketCursor;
        private static int _scanPhase;
        private static bool _loggedUnsupportedSectorShape;

        internal static void Initialize()
        {
            ByZdoId.Clear();
            _nextProfileAScan = 0;
            _nextOwnerStatePrune = 0;
            _sectorCursor = 0;
            _bucketCursor = 0;
            _scanPhase = 0;
            _loggedUnsupportedSectorShape = false;
        }

        internal static bool ProfileAEnabled
        {
            get
            {
                if (!EffectiveConfig.AdaptiveOwnershipEnabled || !ZdoKeyPolicy.OwnershipReady || !NetReflection.IsServer()) return false;
                return true;
            }
        }

        internal static bool TryTransferCombatOwnership(object monsterAI, object target)
        {
            if (!ProfileAEnabled) return false;
            if (!GameplayReflection.LooksLikePlayer(target)) return false;

            object targetZdo = GameplayReflection.GetZdoFromCharacterLike(target);
            if (targetZdo == null || !ZdoReflection.TryGetOwner(targetZdo, out long candidateUid) || candidateUid == 0)
                return false;

            object zdo = GameplayReflection.GetZdoFromCharacterLike(monsterAI);
            if (zdo == null) return false;

            return TryMaybeImproveOwner(zdo, OwnershipCandidateReason.CombatTarget, candidateUid);
        }

        internal static void ClearPeer(long uid)
        {
            if (uid == 0) return;

            foreach (OwnerState state in ByZdoId.Values)
            {
                if (state.CombatTargetUid == uid)
                {
                    state.CombatTargetUid = 0;
                    state.CombatTargetHintTime = 0;
                }
            }
        }

        internal static void TickLightweight()
        {
            if (!EffectiveConfig.AdaptiveOwnershipEnabled || !ZdoKeyPolicy.OwnershipReady) return;
            double now = Time.realtimeSinceStartupAsDouble;
            if (now < _nextProfileAScan) return;
            _nextProfileAScan = now + Math.Max(0.1f, EffectiveConfig.OwnershipScanIntervalSeconds);
            if (!NetReflection.IsServer()) return;

            object zdoMan = ZdoReflection.ZDOManInstance;

            if (!HasAnyZdoPeer(zdoMan)) return;

            PruneOwnerStatesIfDue(now);
            TryProfileAScan(zdoMan);
        }

        private static bool HasAnyZdoPeer(object zdoMan)
        {
            try
            {
                if (zdoMan == null || ReflectionCache.ZDOManPeersField == null) return false;
                object raw = ReflectionCache.ZDOManPeersField.GetValue(zdoMan);
                if (raw is ICollection collection)
                    return collection.Count > 0;
                if (raw is IEnumerable enumerable)
                {
                    foreach (object _ in enumerable)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static void TryProfileAScan(object zdoMan)
        {
            try
            {
                object sectors = ReflectionCache.ZDOObjectsBySectorField?.GetValue(zdoMan);
                if (sectors == null) return;

                int visited = 0;
                int budget = Math.Max(1, EffectiveConfig.OwnershipScanBudget);

                ScanSectorBuckets(sectors, budget, ref visited);
            }
            catch { }
        }

        private static void ScanSectorBuckets(object sectors, int budget, ref int visited)
        {
            if (!(sectors is IList buckets))
            {
                if (!_loggedUnsupportedSectorShape)
                {
                    _loggedUnsupportedSectorShape = true;
                    Plugin.Log?.LogWarning($"Adaptive ownership scan disabled: unsupported m_objectsBySector type {sectors?.GetType().FullName ?? "null"}.");
                }
                return;
            }
            if (buckets == null || buckets.Count <= 0) return;

            if (_sectorCursor < 0 || _sectorCursor >= buckets.Count)
                _sectorCursor = 0;
            int stride = Math.Max(1, EffectiveConfig.OwnershipScanStride);
            _scanPhase = Math.Max(0, _scanPhase % stride);
            int completedSectors = 0;

            while (completedSectors < buckets.Count && visited < budget)
            {
                if (!(buckets[_sectorCursor] is IList objects) || objects.Count == 0)
                {
                    _bucketCursor = 0;
                    AdvanceSector(buckets.Count, stride);
                    completedSectors++;
                    continue;
                }

                if (_bucketCursor < 0 || _bucketCursor >= objects.Count)
                    _bucketCursor = 0;

                while (_bucketCursor < objects.Count && visited < budget)
                {
                    int objectIndex = _bucketCursor++;
                    object zdo = objects[objectIndex];
                    if (zdo == null) continue;
                    if (((objectIndex + _scanPhase) % stride) != 0) continue;

                    visited++;

                    TryMaybeImproveOwner(zdo, OwnershipCandidateReason.Generic);
                }

                if (_bucketCursor >= objects.Count)
                {
                    _bucketCursor = 0;
                    AdvanceSector(buckets.Count, stride);
                    completedSectors++;
                }
            }
        }

        private static void AdvanceSector(int sectorCount, int stride)
        {
            _sectorCursor++;
            if (_sectorCursor >= sectorCount)
            {
                _sectorCursor = 0;
                _scanPhase = (_scanPhase + 1) % Math.Max(1, stride);
            }
        }

        private static bool TryMaybeImproveOwner(object zdo, OwnershipCandidateReason reason, long combatTargetUid = 0)
        {
            if (zdo == null || ReflectionCache.ZDOGetPositionMethod == null) return false;
            if (!ZdoReflection.TryGetOwner(zdo, out long currentOwner)) return false;
            if (!ZdoReflection.TryGetPersistent(zdo, out bool persistent)) return false;

            double now = Time.realtimeSinceStartupAsDouble;

            bool currentConnected = currentOwner != 0 && IsUidCurrentlyConnected(currentOwner);
            bool serverSessionKnown = ZdoReflection.TryGetServerSessionId(out long serverUid);
            bool currentIsServer = currentOwner != 0 && serverSessionKnown && currentOwner == serverUid;
            if (currentOwner != 0 && !currentConnected && !serverSessionKnown)
                return false;

            if (!currentConnected && currentOwner != 0 && !currentIsServer)
                reason = OwnershipCandidateReason.DisconnectedOwner;

            if (persistent && currentOwner != 0 && reason != OwnershipCandidateReason.DisconnectedOwner)
                return false;

            // Generic scanning is intentionally conservative: do not churn a healthy client owner.
            if (reason == OwnershipCandidateReason.Generic && currentConnected)
                return false;

            ZdoKeyPolicy.ClassifyOwnership(zdo, out bool playerLike, out bool shipLike);
            // Profile A does not steal player ZDOs. Ship ownership only recovers a disconnected owner.
            if (playerLike) return false;
            if (shipLike && reason != OwnershipCandidateReason.DisconnectedOwner) return false;

            if (!ZdoReflection.TryGetIdKey(zdo, out ZdoIdKey id)) return false;
            OwnerState state = FindOwnerState(id, now);
            bool waitingForPersistentRecovery = false;

            if (currentOwner == 0)
            {
                if (persistent && state == null)
                    state = CreateOwnerState(id, now);

                if (state != null && state.LastSeenUnownedTime <= 0)
                    state.LastSeenUnownedTime = now;

                if (persistent)
                {
                    if (now - state.LastSeenUnownedTime >= EffectiveConfig.RecoverUnownedAfterSeconds)
                        reason = OwnershipCandidateReason.LongUnownedPersistent;
                    else
                        waitingForPersistentRecovery = true;
                }
            }
            else if (state != null)
            {
                state.LastSeenUnownedTime = 0;
            }

            if (combatTargetUid != 0 && state != null)
            {
                state.CombatTargetUid = combatTargetUid;
                state.CombatTargetHintTime = now;
            }

            if (waitingForPersistentRecovery) return false;

            if (!ZdoReflection.TryGetPosition(zdo, out Vector3 pos)) return false;

            long hintedUid = combatTargetUid != 0
                ? combatTargetUid
                : IsCombatHintFresh(state) ? state.CombatTargetUid : 0;
            OwnerCandidate best = FindBestCandidate(pos, reason, hintedUid);
            if (best == null)
            {
                if (reason == OwnershipCandidateReason.LongUnownedPersistent)
                    return RecoverToServerOwner(zdo, state, currentOwner, reason);
                return false;
            }

            if (best.Uid == currentOwner) return false;

            if (!TryComputeCurrentOwnerScore(currentOwner, pos, hintedUid, currentConnected, currentIsServer, out float currentScore))
                return false;
            if (!IsCandidateBetter(best.Score, currentScore, reason)) return false;

            float cooldown = reason == OwnershipCandidateReason.CombatTarget ? EffectiveConfig.OwnerHintSwitchCooldownSeconds : EffectiveConfig.OwnerSwitchCooldownSeconds;
            if (shipLike) cooldown = Math.Max(cooldown, EffectiveConfig.ShipOwnerSwitchCooldownSeconds);
            if (now - (state?.LastOwnerChangeTime ?? 0) < cooldown) return false;

            if (state == null)
            {
                state = CreateOwnerState(id, now);
                if (currentOwner == 0) state.LastSeenUnownedTime = now;
                if (combatTargetUid != 0)
                {
                    state.CombatTargetUid = combatTargetUid;
                    state.CombatTargetHintTime = now;
                }
            }

            if (!ZdoReflection.TrySetOwner(zdo, best.Uid)) return false;

            state.LastOwnerChangeTime = now;
            ZdoReflection.ForceSend(zdo);

            return true;
        }

        private static OwnerCandidate FindBestCandidate(Vector3 zdoPosition, OwnershipCandidateReason reason, long hintedUid)
        {
            OwnerCandidate best = null;
            float radius = reason == OwnershipCandidateReason.CombatTarget
                ? Math.Max(EffectiveConfig.OwnershipCandidateRadius, EffectiveConfig.OwnerHintCandidateRadius)
                : EffectiveConfig.OwnershipCandidateRadius;

            foreach (object peer in ZdoReflection.EnumeratePeers(ZdoReflection.ZDOManInstance))
            {
                if (!NetReflection.TryGetPeerUid(peer, out long uid) || uid == 0) continue;

                if (!DungeonLayerFilter.TryGetPeerPosition(peer, out Vector3 refPos)) continue;
                if (!DungeonLayerFilter.IsOwnershipCandidateAllowed(zdoPosition, refPos)) continue;
                float distance = Vector3.Distance(zdoPosition, refPos);
                if (distance > radius) continue;

                PeerQualityState quality = PeerQualityMeter.GetByPeer(peer);
                if (!CandidateConnectionAllowed(quality, reason)) continue;

                float score = ComputeCandidateScore(uid, distance, quality, hintedUid);
                if (best == null || score < best.Score)
                {
                    best = new OwnerCandidate
                    {
                        Uid = uid,
                        Distance = distance,
                        Quality = quality?.ConnectionQualityMs ?? 999f,
                        Score = score
                    };
                }
            }
            return best;
        }

        private static float ComputeCandidateScore(long uid, float distance, PeerQualityState quality, long hintedUid)
        {
            float q = quality?.ConnectionQualityMs ?? 999f;
            float score = q;
            score += distance * Math.Max(0f, EffectiveConfig.OwnershipDistanceScoreWeight);

            if (hintedUid != 0 && uid == hintedUid)
                score -= Math.Max(0f, EffectiveConfig.OwnerHintScoreBonusMs);

            return score;
        }

        private static bool TryComputeCurrentOwnerScore(
            long currentOwner,
            Vector3 zdoPosition,
            long hintedUid,
            bool currentConnected,
            bool currentIsServer,
            out float score)
        {
            score = 999f;
            if (currentOwner == 0 || (!currentConnected && !currentIsServer)) return true;
            if (currentIsServer)
            {
                score = EffectiveConfig.ServerFallbackPenaltyMs;
                return true;
            }

            object peer = FindZdoPeerByUid(currentOwner);
            if (peer == null || !DungeonLayerFilter.TryGetPeerPosition(peer, out Vector3 refPos)) return false;
            if (!DungeonLayerFilter.IsOwnershipCandidateAllowed(zdoPosition, refPos))
            {
                score = 999f;
                return true;
            }
            PeerQualityState q = PeerQualityMeter.GetByPeer(peer);
            float distance = Vector3.Distance(zdoPosition, refPos);
            score = ComputeCandidateScore(currentOwner, distance, q, hintedUid);
            return true;
        }

        private static bool RecoverToServerOwner(object zdo, OwnerState state, long currentOwner, OwnershipCandidateReason reason)
        {
            if (!ZdoReflection.TryGetServerSessionId(out long serverUid) || serverUid == 0) return false;
            if (!ZdoReflection.TrySetOwner(zdo, serverUid)) return false;

            double now = Time.realtimeSinceStartupAsDouble;
            state.LastOwnerChangeTime = now;
            ZdoReflection.ForceSend(zdo);
            return true;
        }

        private static bool CandidateConnectionAllowed(PeerQualityState candidate, OwnershipCandidateReason reason)
        {
            if (!EffectiveConfig.PeerQualityEnabled) return true;
            if (candidate == null || !candidate.HasAnySample)
                return reason == OwnershipCandidateReason.DisconnectedOwner ||
                       reason == OwnershipCandidateReason.LongUnownedPersistent;
            if (candidate.PingEmaMs > EffectiveConfig.MaxCandidatePingMs) return false;
            if (candidate.PingJitterMs > EffectiveConfig.MaxCandidateJitterMs) return false;
            return true;
        }

        private static bool IsCandidateBetter(float candidateScore, float currentScore, OwnershipCandidateReason reason)
        {
            if (currentScore <= 0f || currentScore >= 900f) return true;

            float relative = Math.Max(0f, EffectiveConfig.OwnershipRelativeHysteresis);
            float absolute = Math.Max(0f, EffectiveConfig.OwnershipAbsoluteHysteresisMs);
            if (reason == OwnershipCandidateReason.DisconnectedOwner || reason == OwnershipCandidateReason.LongUnownedPersistent)
                absolute = Math.Min(absolute, 5f);
            float required = Math.Max(absolute, currentScore * relative);
            return currentScore - candidateScore >= required;
        }

        private static OwnerState FindOwnerState(ZdoIdKey id, double now)
        {
            if (!ByZdoId.TryGetValue(id, out OwnerState state) || state == null)
                return null;

            state.LastTouchedTime = now;
            return state;
        }

        private static OwnerState CreateOwnerState(ZdoIdKey id, double now)
        {
            if (ByZdoId.Count >= MaxOwnerStates)
            {
                bool foundOldest = false;
                ZdoIdKey oldestId = default;
                double oldestTouchedTime = double.MaxValue;
                foreach (KeyValuePair<ZdoIdKey, OwnerState> pair in ByZdoId)
                {
                    double touchedTime = pair.Value?.LastTouchedTime ?? double.MinValue;
                    if (foundOldest && touchedTime >= oldestTouchedTime) continue;
                    foundOldest = true;
                    oldestId = pair.Key;
                    oldestTouchedTime = touchedTime;
                }

                if (foundOldest)
                    ByZdoId.Remove(oldestId);
            }

            var state = new OwnerState { LastTouchedTime = now };
            ByZdoId[id] = state;
            return state;
        }

        private static void PruneOwnerStatesIfDue(double now)
        {
            if (now < _nextOwnerStatePrune) return;
            _nextOwnerStatePrune = now + OwnerStatePruneIntervalSeconds;

            var expired = new List<ZdoIdKey>();
            foreach (KeyValuePair<ZdoIdKey, OwnerState> pair in ByZdoId)
            {
                OwnerState state = pair.Value;
                if (state == null || (state.LastTouchedTime > 0 && now - state.LastTouchedTime >= OwnerStateTtlSeconds))
                    expired.Add(pair.Key);
            }

            foreach (ZdoIdKey id in expired)
                ByZdoId.Remove(id);
        }

        private static bool IsCombatHintFresh(OwnerState state)
        {
            if (state == null || state.CombatTargetUid == 0) return false;
            return Time.realtimeSinceStartupAsDouble - state.CombatTargetHintTime <= Math.Max(0.1f, EffectiveConfig.OwnerHintLifetimeSeconds);
        }

        private static bool IsUidCurrentlyConnected(long uid)
        {
            return FindZdoPeerByUid(uid) != null;
        }

        private static object FindZdoPeerByUid(long uid)
        {
            if (uid == 0) return null;
            foreach (object peer in ZdoReflection.EnumeratePeers(ZdoReflection.ZDOManInstance))
            {
                if (NetReflection.TryGetPeerUid(peer, out long peerUid) && peerUid == uid)
                    return peer;
            }
            return null;
        }
    }
}

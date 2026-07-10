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
        public double LastCombatOwnerChangeTime;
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
        private const bool AllowShipOwnership = false;
        private const bool AllowHealthyOwnerChallenge = false;
        private const bool AllowServerFallbackForPersistentRecovery = true;

        private static readonly Dictionary<ZdoIdKey, OwnerState> ByZdoId = new Dictionary<ZdoIdKey, OwnerState>();
        private static double _nextProfileAScan;
        private static double _nextOwnerStatePrune;
        private static int _sectorCursor;
        private static int _bucketCursor;
        private static int _scanPhase;
        private static bool _loggedUnsupportedSectorShape;
        private static int _lastScanPeerCount;

        internal static void Initialize()
        {
            ByZdoId.Clear();
            _nextProfileAScan = 0;
            _nextOwnerStatePrune = 0;
            _sectorCursor = 0;
            _bucketCursor = 0;
            _scanPhase = 0;
            _loggedUnsupportedSectorShape = false;
            _lastScanPeerCount = 0;
        }

        internal static bool ProfileAEnabled
        {
            get
            {
                if (!EffectiveConfig.AdaptiveOwnershipEnabled || !ZdoKeyPolicy.Ready || !NetReflection.IsServer()) return false;
                return true;
            }
        }

        internal static bool TryTransferCombatOwnership(object monsterAI, object target)
        {
            if (!ProfileAEnabled || !EffectiveConfig.OwnerHintsEnabled) return false;
            if (!GameplayReflection.LooksLikePlayer(target)) return false;
            if (!GameplayReflection.TryGetPlayerId(target, out long candidateUid) || candidateUid == 0) return false;

            object zdo = GameplayReflection.GetZdoFromCharacterLike(monsterAI);
            if (zdo == null) return false;

            OwnerState state = GetOwnerState(zdo);
            state.CombatTargetUid = candidateUid;
            state.CombatTargetHintTime = Time.realtimeSinceStartupAsDouble;

            return TryMaybeImproveOwner(zdo, OwnershipCandidateReason.CombatTarget);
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

        internal static void TickLightweight(object zdoMan)
        {
            if (!ProfileAEnabled) return;
            double now = Time.realtimeSinceStartupAsDouble;
            if (now < _nextProfileAScan) return;
            _nextProfileAScan = now + Math.Max(0.1f, EffectiveConfig.OwnershipScanIntervalSeconds);

            if (!HasAnyZdoPeer(zdoMan, out int peerCount))
            {
                _lastScanPeerCount = 0;
                return;
            }

            PruneOwnerStatesIfDue(now);
            _lastScanPeerCount = peerCount;
            TryProfileAScan(zdoMan);
        }

        private static bool HasAnyZdoPeer(object zdoMan, out int peerCount)
        {
            peerCount = 0;
            try
            {
                if (zdoMan == null || ReflectionCache.ZDOManPeersField == null) return false;
                object raw = ReflectionCache.ZDOManPeersField.GetValue(zdoMan);
                if (raw is ICollection collection)
                {
                    peerCount = collection.Count;
                    return peerCount > 0;
                }
                if (raw is IEnumerable enumerable)
                {
                    foreach (object _ in enumerable)
                    {
                        peerCount++;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static void TryProfileAScan(object zdoMan)
        {
            try
            {
                double started = Time.realtimeSinceStartupAsDouble;
                object sectors = ReflectionCache.ZDOObjectsBySectorField?.GetValue(zdoMan);
                if (sectors == null) return;

                int visited = 0;
                int acted = 0;
                int budget = Math.Max(1, EffectiveConfig.OwnershipScanBudget);

                ScanSectorBuckets(sectors, budget, ref visited, ref acted);

                double elapsed = Time.realtimeSinceStartupAsDouble - started;

                if (ModConfig.DebugLogging.Value && (acted > 0 || visited > 0))
                {
                    bool slow = elapsed >= 0.008;
                    if (acted > 0 || slow)
                        Plugin.Log.LogInfo($"Adaptive ownership scan: elapsed={elapsed * 1000.0:F2}ms slow={slow} visited={visited}/{budget}, ownerChanges={acted}, zdoPeers={_lastScanPeerCount}, sectorCursor={_sectorCursor}, stride={EffectiveConfig.OwnershipScanStride}");
                }
            }
            catch (Exception ex)
            {
                if (ModConfig.DebugLogging.Value) Plugin.Log.LogWarning($"Adaptive ownership scan failed: {ex.Message}");
            }
        }

        private static void ScanSectorBuckets(object sectors, int budget, ref int visited, ref int acted)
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

                    if (TryMaybeImproveOwner(zdo, OwnershipCandidateReason.Generic))
                        acted++;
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

        private static bool TryMaybeImproveOwner(object zdo, OwnershipCandidateReason reason)
        {
            if (zdo == null || ReflectionCache.ZDOGetPositionMethod == null) return false;
            if (!ZdoReflection.TryGetOwner(zdo, out long currentOwner)) currentOwner = 0;

            bool persistent = ZdoReflection.TryGetPersistent(zdo, out bool p) && p;
            OwnerState state = GetOwnerState(zdo);
            double now = Time.realtimeSinceStartupAsDouble;

            bool currentConnected = currentOwner != 0 && IsUidCurrentlyConnected(currentOwner);
            bool currentIsServer = currentOwner != 0 && ZdoReflection.TryGetServerSessionId(out long serverUid) && currentOwner == serverUid;

            if (currentOwner == 0)
            {
                if (state.LastSeenUnownedTime <= 0) state.LastSeenUnownedTime = now;
                if (persistent && now - state.LastSeenUnownedTime >= EffectiveConfig.RecoverUnownedAfterSeconds)
                    reason = OwnershipCandidateReason.LongUnownedPersistent;
            }
            else
            {
                state.LastSeenUnownedTime = 0;
            }

            if (!currentConnected && currentOwner != 0 && !currentIsServer)
                reason = OwnershipCandidateReason.DisconnectedOwner;

            if (persistent && reason != OwnershipCandidateReason.LongUnownedPersistent && reason != OwnershipCandidateReason.DisconnectedOwner)
                return false;

            // Generic scanning is intentionally conservative: do not churn a healthy owner.
            if (reason == OwnershipCandidateReason.Generic && currentConnected && !AllowHealthyOwnerChallenge)
                return false;

            ZdoKeyPolicy.ClassifyOwnership(zdo, out bool playerLike, out bool shipLike);
            // Profile A does not steal player ZDOs. Ship ownership stays conservative by default.
            if (playerLike) return false;
            if (shipLike && !AllowShipOwnership && reason != OwnershipCandidateReason.DisconnectedOwner) return false;

            Vector3 pos = ZdoReflection.GetPosition(zdo, Vector3.zero);

            OwnerCandidate best = FindBestCandidate(zdo, pos, state, reason);
            if (best == null)
            {
                if (reason == OwnershipCandidateReason.LongUnownedPersistent && AllowServerFallbackForPersistentRecovery)
                    return RecoverToServerOwner(zdo, state, currentOwner, reason);
                return false;
            }

            if (best.Uid == currentOwner) return false;

            float currentScore = ComputeCurrentOwnerScore(currentOwner, pos, state, reason, currentConnected, currentIsServer);
            if (!IsCandidateBetter(best.Score, currentScore, reason)) return false;

            float cooldown = reason == OwnershipCandidateReason.CombatTarget ? EffectiveConfig.OwnerHintSwitchCooldownSeconds : EffectiveConfig.OwnerSwitchCooldownSeconds;
            if (shipLike) cooldown = Math.Max(cooldown, EffectiveConfig.ShipOwnerSwitchCooldownSeconds);
            if (now - state.LastOwnerChangeTime < cooldown) return false;
            if (reason == OwnershipCandidateReason.CombatTarget && now - state.LastCombatOwnerChangeTime < EffectiveConfig.OwnerHintSwitchCooldownSeconds) return false;

            if (!ZdoReflection.TrySetOwner(zdo, best.Uid)) return false;

            state.LastOwnerChangeTime = now;
            if (reason == OwnershipCandidateReason.CombatTarget) state.LastCombatOwnerChangeTime = now;
            ZdoReflection.ForceSend(zdo);

            if (ModConfig.DebugLogging.Value)
                Plugin.Log.LogDebug($"ProfileA owner {reason}: {currentOwner}->{best.Uid}, best={best.Score:F1}, current={currentScore:F1}, q={best.Quality:F1}, dist={best.Distance:F1}");

            return true;
        }

        private static OwnerCandidate FindBestCandidate(object zdo, Vector3 zdoPosition, OwnerState state, OwnershipCandidateReason reason)
        {
            OwnerCandidate best = null;
            float radius = reason == OwnershipCandidateReason.CombatTarget
                ? Math.Max(EffectiveConfig.OwnershipCandidateRadius, EffectiveConfig.OwnerHintCandidateRadius)
                : EffectiveConfig.OwnershipCandidateRadius;

            foreach (object peer in ZdoReflection.EnumeratePeers(ZdoReflection.ZDOManInstance))
            {
                if (!NetReflection.TryGetPeerUid(peer, out long uid) || uid == 0) continue;

                Vector3 refPos = NetReflection.GetPeerRefPos(peer);
                float distance = Vector3.Distance(zdoPosition, refPos);
                if (distance > radius) continue;

                PeerQualityState quality = PeerQualityMeter.GetByUid(uid) ?? PeerQualityMeter.GetByPeer(peer);
                if (!CandidateConnectionAllowed(quality)) continue;

                float score = ComputeCandidateScore(uid, distance, quality, state);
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

        private static float ComputeCandidateScore(long uid, float distance, PeerQualityState quality, OwnerState state)
        {
            float q = quality?.ConnectionQualityMs ?? 999f;
            float score = q;
            score += distance * Math.Max(0f, EffectiveConfig.OwnershipDistanceScoreWeight);

            if (uid == state.CombatTargetUid && IsCombatHintFresh(state))
                score -= Math.Max(0f, EffectiveConfig.OwnerHintScoreBonusMs);

            return score;
        }

        private static float ComputeCurrentOwnerScore(long currentOwner, Vector3 zdoPosition, OwnerState state, OwnershipCandidateReason reason, bool currentConnected, bool currentIsServer)
        {
            if (currentOwner == 0) return 999f;
            if (!currentConnected && !currentIsServer) return 999f;
            if (currentIsServer) return EffectiveConfig.ServerFallbackPenaltyMs;

            PeerQualityState q = PeerQualityMeter.GetByUid(currentOwner);
            object peer = FindZdoPeerByUid(currentOwner);
            float distance = peer != null ? Vector3.Distance(zdoPosition, NetReflection.GetPeerRefPos(peer)) : 0f;
            return ComputeCandidateScore(currentOwner, distance, q, state);
        }

        private static bool RecoverToServerOwner(object zdo, OwnerState state, long currentOwner, OwnershipCandidateReason reason)
        {
            if (!ZdoReflection.TryGetServerSessionId(out long serverUid) || serverUid == 0) return false;
            if (!ZdoReflection.TrySetOwner(zdo, serverUid)) return false;

            double now = Time.realtimeSinceStartupAsDouble;
            state.LastOwnerChangeTime = now;
            ZdoReflection.ForceSend(zdo);

            if (ModConfig.DebugLogging.Value)
                Plugin.Log.LogDebug($"ProfileA recovery to server owner {reason}: {currentOwner}->{serverUid}");
            return true;
        }

        private static bool CandidateConnectionAllowed(PeerQualityState candidate)
        {
            if (!EffectiveConfig.PeerQualityEnabled) return true;
            if (candidate == null || !candidate.HasAnySample) return false;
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

        private static OwnerState GetOwnerState(object zdo)
        {
            if (!ZdoReflection.TryGetIdKey(zdo, out ZdoIdKey id))
                id = ZdoIdKey.FromRuntimeObject(zdo);
            if (!ByZdoId.TryGetValue(id, out OwnerState state))
            {
                state = new OwnerState();
                ByZdoId[id] = state;
            }
            state.LastTouchedTime = Time.realtimeSinceStartupAsDouble;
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

            TrimOwnerStatesToLimit();
        }

        private static void TrimOwnerStatesToLimit()
        {
            int removeCount = ByZdoId.Count - MaxOwnerStates;
            if (removeCount <= 0) return;

            var ordered = new List<KeyValuePair<ZdoIdKey, OwnerState>>(ByZdoId);
            ordered.Sort((left, right) =>
                (left.Value?.LastTouchedTime ?? 0).CompareTo(right.Value?.LastTouchedTime ?? 0));

            for (int i = 0; i < removeCount; i++)
                ByZdoId.Remove(ordered[i].Key);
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

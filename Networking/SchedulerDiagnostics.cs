using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using HarmonyLib;

namespace SkadiNet
{
    // Server scheduler observations only. No diagnostic packets or per-ZDO timestamps.
    internal static class SchedulerDiagnostics
    {
        private sealed class PhaseSample
        {
            internal long Started;
            internal int Count;
            internal double TotalMs, MaxMs;
            internal void Clear() { Started = 0; Count = 0; TotalMs = MaxMs = 0; }
        }

        private sealed class PeerSample
        {
            internal long FirstSeen, LastAttempt, LastSend;
            internal int Attempts, Sends, Errors;
            internal int QueueBytes = -1, PeakQueueBytes = -1;
            internal string Transport = "unavailable";
            internal double MaxWaitMs, TotalCostMs, MaxCostMs;
            internal readonly PhaseSample[] Phases = { new PhaseSample(), new PhaseSample(), new PhaseSample(), new PhaseSample(), new PhaseSample() };
            internal readonly Dictionary<string, int> Outcomes = new Dictionary<string, int>();
            internal readonly Dictionary<string, int> Decisions = new Dictionary<string, int>();
            internal readonly Dictionary<string, int> ObservationFailures = new Dictionary<string, int>();
            internal string Outcome;
            internal long Candidates, SentZdos, PackageBytes, Remaining;
            internal int CandidateSamples, PackageSamples;
            internal int LastCap, LastWindow;
            internal bool HasObservation;
            internal TransportObservation Observation;
            internal double LastObservationTimestamp = -1;
            internal int FreshSamples, ObservationUnavailable;
            internal double TelemetryMs;
            internal double RttTotal, RttMax, OutTotal, OutMax;
            internal int PendingPeak, UnackedPeak;
            internal float RemoteQualityMin = -1;

            internal void ClearInterval()
            {
                Attempts = Sends = Errors = 0;
                PeakQueueBytes = -1;
                MaxWaitMs = TotalCostMs = MaxCostMs = TelemetryMs = 0;
                Candidates = SentZdos = PackageBytes = Remaining = 0;
                CandidateSamples = PackageSamples = FreshSamples = ObservationUnavailable = 0;
                RttTotal = RttMax = OutTotal = OutMax = 0;
                PendingPeak = UnackedPeak = 0;
                RemoteQualityMin = -1;
                Outcomes.Clear(); Decisions.Clear(); ObservationFailures.Clear();
                foreach (PhaseSample phase in Phases) phase.Clear();
            }
        }

        private static readonly Dictionary<object, PeerSample> Samples = new Dictionary<object, PeerSample>();
        private static readonly List<object> StalePeers = new List<object>();
        [ThreadStatic] private static PeerSample _current;
        private static long _reportAt, _intervalStarted;
        private static bool _failed, _initialized;
        private static int _batches, _budgetStops, _peerLimitStops, _deferred, _batchAttempts;
        private static double _batchTotalMs, _batchMaxMs;
        internal static bool QueueHooksAvailable, SendDetailHooksAvailable, CandidateHooksAvailable;
        internal static bool Active => _current != null;
        internal static double ElapsedMs(long start, long end) => (end - start) * 1000.0 / Stopwatch.Frequency;

        internal static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            ModConfig.Enabled.SettingChanged += SettingsChanged;
            ModConfig.SchedulerThroughput.SettingChanged += SettingsChanged;
            ModConfig.SchedulerDiagnostics.SettingChanged += SettingsChanged;
            ModConfig.ExperimentalAdaptiveSendWindow.SettingChanged += SettingsChanged;
        }

        internal static void Shutdown()
        {
            if (_initialized)
            {
                ModConfig.Enabled.SettingChanged -= SettingsChanged;
                ModConfig.SchedulerThroughput.SettingChanged -= SettingsChanged;
                ModConfig.SchedulerDiagnostics.SettingChanged -= SettingsChanged;
                ModConfig.ExperimentalAdaptiveSendWindow.SettingChanged -= SettingsChanged;
                _initialized = false;
            }
            Reset();
            TransportTelemetry.Reset();
        }

        private static void SettingsChanged(object sender, EventArgs args)
        {
            if (!EffectiveConfig.SchedulerEnabled || ModConfig.SchedulerDiagnostics?.Value != true) Reset();
            // The controller owns its state. Keep shared observations while either consumer needs them.
            if (!EffectiveConfig.SchedulerEnabled ||
                (ModConfig.SchedulerDiagnostics?.Value != true && !EffectiveConfig.AdaptiveSendWindowEnabled))
                TransportTelemetry.Reset();
        }

        internal static void Reset()
        {
            _current = null;
            Samples.Clear(); StalePeers.Clear();
            _reportAt = _intervalStarted = 0;
            _failed = false;
            ClearBatchInterval();
        }

        internal static void ForgetPeer(object netPeer)
        {
            object rpc = NetReflection.GetPeerRpc(netPeer);
            if (rpc == null) return;
            StalePeers.Clear();
            foreach (object peer in Samples.Keys)
                if (ReferenceEquals(NetReflection.GetPeerRpc(peer), rpc)) StalePeers.Add(peer);
            foreach (object peer in StalePeers) Samples.Remove(peer);
            StalePeers.Clear();
        }

        internal static void BeginBatch(IList peers, long now)
        {
            if (ModConfig.SchedulerDiagnostics?.Value != true)
            {
                if (Samples.Count != 0 || _reportAt != 0 || _failed) Reset();
                return;
            }
            if (_failed) return;
            try
            {
                foreach (object peer in peers)
                    if (peer != null && !Samples.ContainsKey(peer)) Samples.Add(peer, new PeerSample { FirstSeen = now });
                if (_reportAt == 0)
                {
                    _intervalStarted = now;
                    _reportAt = now + 60 * Stopwatch.Frequency;
                }
                if (now < _reportAt) return;
                Report(peers, now);
                _intervalStarted = now;
                _reportAt = now + 60 * Stopwatch.Frequency;
            }
            catch (Exception ex) { Disable(ex); }
        }

        internal static void EndBatch(int peerCount, int attempted, int peerLimit, bool budgetStopped, long started, long ended)
        {
            if (ModConfig.SchedulerDiagnostics?.Value != true || _failed) return;
            _batches++;
            _batchAttempts += attempted;
            _deferred += Math.Max(0, peerCount - attempted);
            if (attempted < peerCount)
            {
                if (budgetStopped) _budgetStops++; else if (attempted >= peerLimit) _peerLimitStops++;
            }
            double elapsed = ElapsedMs(started, ended);
            _batchTotalMs += elapsed;
            _batchMaxMs = Math.Max(_batchMaxMs, elapsed);
        }

        internal static void BeforeSend(object peer)
        {
            _current = null;
            if (peer == null || _failed || ModConfig.SchedulerDiagnostics?.Value != true || !Samples.TryGetValue(peer, out PeerSample sample)) return;
            try
            {
                _current = sample;
                sample.Outcome = null;
                foreach (PhaseSample phase in sample.Phases) phase.Started = 0;
                object socket = NetReflection.GetSocketFromRpc(NetReflection.GetPeerRpc(peer));
                sample.Transport = socket?.GetType().Name ?? "unavailable";
                long start = Stopwatch.GetTimestamp();
                sample.HasObservation = TransportTelemetry.TryGet(socket, start / (double)Stopwatch.Frequency, out TransportObservation observation, out string observationReason);
                if (sample.HasObservation)
                {
                    sample.Observation = observation;
                    if (sample.LastObservationTimestamp != observation.TimestampSeconds)
                    {
                        sample.LastObservationTimestamp = observation.TimestampSeconds;
                        sample.FreshSamples++;
                        sample.RttTotal += observation.RttMs;
                        sample.RttMax = Math.Max(sample.RttMax, observation.RttMs);
                        sample.OutTotal += observation.OutBytesPerSecond;
                        sample.OutMax = Math.Max(sample.OutMax, observation.OutBytesPerSecond);
                        sample.PendingPeak = Math.Max(sample.PendingPeak, observation.PendingBytes);
                        sample.UnackedPeak = Math.Max(sample.UnackedPeak, observation.UnackedBytes);
                        if (observation.RemoteQuality >= 0)
                            sample.RemoteQualityMin = sample.RemoteQualityMin < 0 ? observation.RemoteQuality : Math.Min(sample.RemoteQualityMin, observation.RemoteQuality);
                    }
                }
                else
                {
                    sample.ObservationUnavailable++;
                    Increment(sample.ObservationFailures, observationReason);
                }
                sample.TelemetryMs += ElapsedMs(start, Stopwatch.GetTimestamp());
            }
            catch (Exception ex) { Disable(ex); }
        }

        // Duplicate the value returned by the ORIGINAL queue check, never a cached admission value.
        internal static void ObserveQueue(int bytes)
        {
            PeerSample sample = _current;
            if (sample == null) return;
            sample.QueueBytes = bytes;
            sample.PeakQueueBytes = Math.Max(sample.PeakQueueBytes, bytes);
        }

        internal static void RecordOutcome(string reason)
        {
            if (_current != null) _current.Outcome = reason;
        }

        internal static void BeginPhase(int phase)
        {
            PeerSample sample = _current;
            if (sample == null || (uint)phase >= sample.Phases.Length) return;
            sample.Phases[phase].Started = Stopwatch.GetTimestamp();
        }

        internal static void EndPhase(int phase)
        {
            PeerSample sample = _current;
            if (sample == null || (uint)phase >= sample.Phases.Length) return;
            PhaseSample slot = sample.Phases[phase];
            if (slot.Started == 0) return;
            double elapsed = ElapsedMs(slot.Started, Stopwatch.GetTimestamp());
            slot.Started = 0;
            slot.Count++;
            slot.TotalMs += elapsed;
            slot.MaxMs = Math.Max(slot.MaxMs, elapsed);
        }

        internal static void CandidateListBuilt(int count)
        {
            if (_current == null) return;
            _current.Candidates += Math.Max(0, count);
            _current.CandidateSamples++;
        }

        internal static void PackageBuilt(int bytes, int sentCount, int remaining)
        {
            if (_current == null) return;
            _current.PackageBytes += Math.Max(0, bytes);
            _current.SentZdos += Math.Max(0, sentCount);
            _current.Remaining += Math.Max(0, remaining);
            _current.PackageSamples++;
        }

        internal static void RecordAdaptive(object peer, int cap, int window, string reason)
        {
            if (_current == null || _failed || peer == null || !Samples.TryGetValue(peer, out PeerSample sample) || !ReferenceEquals(_current, sample)) return;
            sample.LastCap = cap;
            sample.LastWindow = window;
            Increment(sample.Decisions, reason);
        }

        internal static void AfterSend(object peer, long start, long end, bool sent, bool completed)
        {
            _current = null;
            if (peer == null || _failed || !Samples.TryGetValue(peer, out PeerSample sample)) return;
            sample.MaxWaitMs = Math.Max(sample.MaxWaitMs, ElapsedMs(sample.LastAttempt == 0 ? sample.FirstSeen : sample.LastAttempt, start));
            sample.LastAttempt = start;
            sample.Attempts++;
            if (sent) { sample.LastSend = end; sample.Sends++; }
            if (!completed) sample.Errors++;
            Increment(sample.Outcomes, !completed ? "error" : sample.Outcome ?? (sent ? "sent" : "unclassified-false"));
            double cost = ElapsedMs(start, end);
            sample.TotalCostMs += cost;
            sample.MaxCostMs = Math.Max(sample.MaxCostMs, cost);
        }

        private static void Increment(Dictionary<string, int> counts, string reason)
        {
            if (reason == null) reason = "unavailable";
            counts.TryGetValue(reason, out int count);
            counts[reason] = count + 1;
        }

        private static void Report(IList peers, long now)
        {
            double interval = ElapsedMs(_intervalStarted, now) / 1000.0;
            Plugin.Log?.LogInfo(FormattableString.Invariant($"[SchedulerBatch] intervalSec={interval:F1} batches={_batches} attempts={_batchAttempts} timeBudgetStops={_budgetStops} peerLimitStops={_peerLimitStops} deferredPeerAttempts={_deferred} meanBatchMs={(_batches == 0 ? 0 : _batchTotalMs / _batches):F3} maxBatchMs={_batchMaxMs:F3} budgetMs={EffectiveConfig.SchedulerFrameBudgetMs:F2} adaptive={EffectiveConfig.AdaptiveSendWindowEnabled} hooksQueue={QueueHooksAvailable} hooksSend={SendDetailHooksAvailable} hooksCandidates={CandidateHooksAvailable}"));
            StalePeers.Clear();
            foreach (var entry in Samples)
            {
                if (!peers.Contains(entry.Key)) { StalePeers.Add(entry.Key); continue; }
                PeerSample sample = entry.Value;
                NetReflection.TryGetPeerUid(entry.Key, out long uid);
                double wait = ElapsedMs(sample.LastAttempt == 0 ? sample.FirstSeen : sample.LastAttempt, now);
                string sinceSend = sample.LastSend == 0 ? "none" : Number(ElapsedMs(sample.LastSend, now));
                double mean = sample.Attempts == 0 ? 0 : sample.TotalCostMs / sample.Attempts;
                string queue = QueueHooksAvailable && sample.QueueBytes >= 0 ? sample.QueueBytes.ToString(CultureInfo.InvariantCulture) : "unavailable";
                string workload = SendDetailHooksAvailable ? $"candidateSamples={sample.CandidateSamples} candidates={sample.Candidates} packageSamples={sample.PackageSamples} sentZdos={sample.SentZdos} packageBytes={sample.PackageBytes} remainingCandidates={sample.Remaining}" : "workload=unavailable";
                string phases = "candidateTotal=" + Phase(sample.Phases[0]) + " rawGather=" + Phase(sample.Phases[1]) + " sort=" + Phase(sample.Phases[2]) + " candidateOther=" + CandidateOther(sample) + " packageAssembly=" + Phase(sample.Phases[3]) + " rpcHandoff=" + Phase(sample.Phases[4]);
                string window = sample.LastCap > 0 && QueueHooksAvailable ? $"windowCap={sample.LastCap} windowBytes={sample.LastWindow}" : "window=unavailable";
                Plugin.Log?.LogInfo(FormattableString.Invariant($"[Scheduler] peer={uid} transport={sample.Transport} intervalSec={interval:F1} attempts={sample.Attempts} sends={sample.Sends} errors={sample.Errors} sinceAttemptMs={wait:F1} maxServiceWaitMs={Math.Max(wait, sample.MaxWaitMs):F1} sinceSendMs={sinceSend} reportedQueueBytes={queue} peakReportedQueueBytes={sample.PeakQueueBytes} meanCostMs={mean:F3} maxCostMs={sample.MaxCostMs:F3} telemetryLookupMs={sample.TelemetryMs:F3} outcomes={Counts(sample.Outcomes)} {workload} phaseMs(mean/max)={phases} {Transport(sample, now)} {window} decisions={Counts(sample.Decisions)}"));
                sample.ClearInterval();
            }
            foreach (object peer in StalePeers) Samples.Remove(peer);
            StalePeers.Clear();
            ClearBatchInterval();
        }

        private static string Phase(PhaseSample phase) => phase.Count == 0 ? "unavailable" : Number(phase.TotalMs / phase.Count) + "/" + Number(phase.MaxMs);
        private static string CandidateOther(PeerSample sample)
        {
            PhaseSample total = sample.Phases[0];
            if (!CandidateHooksAvailable || total.Count == 0 || sample.Phases[1].Count != total.Count || sample.Phases[2].Count != total.Count)
                return "unavailable";
            return Number(Math.Max(0, total.TotalMs - sample.Phases[1].TotalMs - sample.Phases[2].TotalMs) / total.Count);
        }

        private static string Transport(PeerSample sample, long now)
        {
            string counts = $"transportFreshSamples={sample.FreshSamples} transportUnavailableAttempts={sample.ObservationUnavailable} transportFailures={Counts(sample.ObservationFailures)}";
            if (sample.FreshSamples > 0)
                counts += FormattableString.Invariant($" sampledRttMeanMs={sample.RttTotal / sample.FreshSamples:F1} sampledRttMaxMs={sample.RttMax:F1} sampledOutMeanBytesPerSec={sample.OutTotal / sample.FreshSamples:F1} sampledOutMaxBytesPerSec={sample.OutMax:F1} sampledPendingPeak={sample.PendingPeak} sampledUnackedPeak={sample.UnackedPeak} sampledRemoteQualityMin={Quality(sample.RemoteQualityMin)}");
            if (!sample.HasObservation) return counts + " observation=unavailable";
            TransportObservation value = sample.Observation;
            double age = Math.Max(0, now / (double)Stopwatch.Frequency - value.TimestampSeconds);
            // An old last observation is labelled, never presented as current transport state.
            return FormattableString.Invariant($"{counts} observationAgeSec={age:F3} observationFresh={age <= TransportTelemetry.SampleLifetimeSeconds} rttMs={value.RttMs:F1} actualOutBytesPerSec={value.OutBytesPerSecond:F1} pendingBytes={value.PendingBytes} unackedBytes={value.UnackedBytes} localQuality={Quality(value.LocalQuality)} remoteQuality={Quality(value.RemoteQuality)}");
        }

        private static string Quality(float quality) => quality < 0 ? "unavailable" : Number(quality);
        private static string Number(double value) => value.ToString("F3", CultureInfo.InvariantCulture);
        private static string Counts(Dictionary<string, int> counts)
        {
            if (counts.Count == 0) return "none";
            var text = new StringBuilder();
            foreach (var entry in counts)
            {
                if (text.Length != 0) text.Append(',');
                text.Append(entry.Key).Append(':').Append(entry.Value);
            }
            return text.ToString();
        }

        private static void ClearBatchInterval()
        {
            _batches = _budgetStops = _peerLimitStops = _deferred = _batchAttempts = 0;
            _batchTotalMs = _batchMaxMs = 0;
        }

        private static void Disable(Exception ex)
        {
            _current = null;
            Samples.Clear();
            _failed = true;
            Plugin.Log?.LogWarning($"Scheduler diagnostics disabled for this session: {ex.Message}");
        }
    }

    [HarmonyPatch]
    internal static class SchedulerSessionResetPatch
    {
        private static System.Reflection.MethodBase TargetMethod() => AccessTools.Method(ReflectionCache.ZNetType, "StopAll", new[] { typeof(bool) });
        private static bool Prepare() => TargetMethod() != null;
        private static void Prefix()
        {
            SchedulerDiagnostics.Reset();
            AdaptiveSendWindow.Reset();
            TransportTelemetry.Reset();
        }
    }
}

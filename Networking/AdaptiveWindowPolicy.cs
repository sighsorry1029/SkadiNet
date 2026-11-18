using System;

namespace SkadiNet
{
    // This limits ZDO queue admission; it does not set a transport send rate or claim
    // to discover link capacity. Recent outbound bytes are demand/window limited.
    internal sealed class AdaptiveWindowState
    {
        internal const double FreshnessSeconds = 3.0;
        private const double ControlIntervalSeconds = 1.0;
        private const int MinimumWindowBytes = 10 * 1024;
        private const double ActiveRateBytesPerSecond = 1024;

        private bool _initialized;
        private double _lastSampleSeconds;
        private double _lastControlSeconds;
        private double _lastCallSeconds;
        private double _serviceIntervalSeconds;
        private double _outRateEma;
        private double _rttEma;
        private double _baselineRtt;
        private int _congestedSamples;
        private int _healthySamples;
        private int _previousPending;

        internal int LastWindowBytes { get; private set; }
        internal string LastDecisionReason { get; private set; } = "uninitialized";

        internal int Select(TransportObservation observation, double now, int capBytes, double configuredIntervalSeconds)
        {
            int cap = Math.Max(0, capBytes);
            int floor = Math.Min(MinimumWindowBytes, cap);
            if (cap == 0 || !Valid(observation, now))
            {
                Reset(cap);
                LastDecisionReason = cap == 0 ? "fallback-disabled-cap" :
                    Finite(now) && Finite(observation.TimestampSeconds) &&
                    now - observation.TimestampSeconds > FreshnessSeconds ? "fallback-stale-telemetry" : "fallback-invalid-telemetry";
                return cap;
            }

            double interval = Finite(configuredIntervalSeconds) && configuredIntervalSeconds > 0
                ? configuredIntervalSeconds : 0.05;
            // A long observation gap starts over instead of applying old penalties to
            // a new workload/connection state. A lower slider cap applies immediately.
            if (!_initialized || now - _lastSampleSeconds > FreshnessSeconds || now < _lastCallSeconds)
            {
                _initialized = true;
                LastWindowBytes = cap;
                _lastSampleSeconds = observation.TimestampSeconds;
                _lastControlSeconds = observation.TimestampSeconds - ControlIntervalSeconds;
                _lastCallSeconds = now;
                _serviceIntervalSeconds = interval;
                _outRateEma = observation.OutBytesPerSecond;
                _rttEma = observation.RttMs;
                _baselineRtt = observation.RttMs;
                _congestedSamples = 0;
                _healthySamples = 0;
                _previousPending = observation.PendingBytes;
            }
            int previousWindow = LastWindowBytes;
            LastWindowBytes = Math.Max(floor, Math.Min(cap, LastWindowBytes));
            bool capLowered = LastWindowBytes < previousWindow;

            // Measure actual peer service cadence, including round-robin/budget waits.
            // Same-call aliases must not turn its interval into zero.
            double gap = now - _lastCallSeconds;
            if (gap >= 0.001)
            {
                _serviceIntervalSeconds += 0.25 * (gap - _serviceIntervalSeconds);
                _lastCallSeconds = now;
            }

            // Cached observations and repeated SendZDOs calls cannot accelerate AIMD.
            if (observation.TimestampSeconds < _lastSampleSeconds ||
                observation.TimestampSeconds - _lastControlSeconds < ControlIntervalSeconds)
            {
                LastDecisionReason = capLowered ? "cap-lowered" :
                    observation.TimestampSeconds < _lastSampleSeconds ? "hold-out-of-order-sample" :
                    observation.TimestampSeconds == _lastSampleSeconds ? "hold-cached-sample" : "hold-control-interval";
                return LastWindowBytes;
            }

            _lastSampleSeconds = observation.TimestampSeconds;
            _lastControlSeconds = observation.TimestampSeconds;
            _outRateEma += 0.25 * (observation.OutBytesPerSecond - _outRateEma);
            _rttEma += 0.25 * (observation.RttMs - _rttEma);
            _baselineRtt = Math.Min(_baselineRtt, observation.RttMs);

            bool active = observation.OutBytesPerSecond >= ActiveRateBytesPerSecond || observation.PendingBytes >= 2048;
            if (!active)
            {
                // Low demand is not evidence of a slow link. In particular, idle
                // samples must not repeatedly shrink the next burst's window.
                _congestedSamples = 0;
                _healthySamples = 0;
                _previousPending = observation.PendingBytes;
                LastDecisionReason = capLowered ? "cap-lowered" : "hold-idle";
                return LastWindowBytes;
            }

            bool poorRemoteQuality = observation.RemoteQuality >= 0 && observation.RemoteQuality < 0.95f;
            double pendingDelayMs = observation.PendingBytes * 1000.0 / Math.Max(ActiveRateBytesPerSecond, _outRateEma);
            double acceptableDelayMs = Math.Max(250.0, _rttEma * 2.0);
            bool excessivePending = observation.PendingBytes >= 2048 && pendingDelayMs > acceptableDelayMs;
            // A queue already draining quickly should be allowed to finish. Reliable
            // bytes awaiting ACK are deliberately excluded from this pending test.
            bool pendingNotDraining = observation.PendingBytes >= _previousPending * 0.8;
            bool congested = poorRemoteQuality || (excessivePending && pendingNotDraining);
            _previousPending = observation.PendingBytes;

            if (congested)
            {
                _healthySamples = 0;
                _congestedSamples = Math.Min(2, _congestedSamples + 1);
                LastDecisionReason = poorRemoteQuality ? "hold-quality-confirmation" : "hold-pending-confirmation";
                if (_congestedSamples >= 2)
                {
                    // Observed-rate BDP guides only the bounded 20-25% reduction;
                    // it is not a hard capacity ceiling. Cap RTT inflation so queued
                    // latency cannot increase the guide without limit.
                    double guidedRttMs = Math.Min(_rttEma, Math.Max(5.0, _baselineRtt) * 1.5);
                    double bdpGuide = _outRateEma * (guidedRttMs * 0.00125 + Math.Max(interval, _serviceIntervalSeconds));
                    double reduced = Math.Max(LastWindowBytes * 0.75, Math.Min(LastWindowBytes * 0.80, bdpGuide));
                    int beforeReduction = LastWindowBytes;
                    LastWindowBytes = Math.Max(floor, (int)Math.Floor(reduced));
                    LastDecisionReason = LastWindowBytes == beforeReduction ? "hold-minimum-window" :
                        poorRemoteQuality ? "shrink-remote-quality" : "shrink-pending";
                }
            }
            else
            {
                _congestedSamples = 0;
                // A still-large but draining queue is neither new congestion nor
                // grounds to admit more work yet.
                _healthySamples = excessivePending ? 0 : Math.Min(3, _healthySamples + 1);
                LastDecisionReason = excessivePending ? "hold-draining" : "hold-recovery-confirmation";
                if (_healthySamples >= 3)
                {
                    // Probe/recover independently of observed throughput. Otherwise
                    // a small window could suppress its own measured recovery rate.
                    int step = Math.Max(2048, (int)Math.Floor(cap * 0.05));
                    int beforeRecovery = LastWindowBytes;
                    LastWindowBytes = (int)Math.Min(cap, (long)LastWindowBytes + step);
                    LastDecisionReason = LastWindowBytes == beforeRecovery ? "hold-at-cap" : "recover-healthy";
                }
            }

            return LastWindowBytes;
        }

        private void Reset(int cap)
        {
            _initialized = false;
            LastWindowBytes = cap;
            _congestedSamples = 0;
            _healthySamples = 0;
        }

        private static bool Valid(TransportObservation observation, double now)
        {
            return Finite(now) && Finite(observation.TimestampSeconds) && observation.TimestampSeconds >= 0 &&
                now >= observation.TimestampSeconds && now - observation.TimestampSeconds <= FreshnessSeconds &&
                Finite(observation.RttMs) && observation.RttMs >= 0 &&
                Finite(observation.OutBytesPerSecond) && observation.OutBytesPerSecond >= 0 &&
                ValidQuality(observation.LocalQuality) && ValidQuality(observation.RemoteQuality) &&
                observation.PendingBytes >= 0 && observation.UnackedBytes >= 0;
        }

        private static bool ValidQuality(float value) => Finite(value) && (value == -1 || (value >= 0 && value <= 1));
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }
}

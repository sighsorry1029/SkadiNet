using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace SkadiNet
{
    // Main-thread send policy. Weak socket keys keep reconnects independent and never retain peers.
    internal static class AdaptiveSendWindow
    {
        private sealed class PeerWindow
        {
            internal uint Connection;
            internal AdaptiveWindowState Policy = new AdaptiveWindowState();
        }

        private static ConditionalWeakTable<object, PeerWindow> Windows = new ConditionalWeakTable<object, PeerWindow>();
        private static bool _initialized;

        internal static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            ModConfig.Enabled.SettingChanged += SettingsChanged;
            ModConfig.SchedulerThroughput.SettingChanged += SettingsChanged;
            ModConfig.ExperimentalAdaptiveSendWindow.SettingChanged += SettingsChanged;
            Reset();
        }

        internal static void Shutdown()
        {
            if (_initialized)
            {
                ModConfig.Enabled.SettingChanged -= SettingsChanged;
                ModConfig.SchedulerThroughput.SettingChanged -= SettingsChanged;
                ModConfig.ExperimentalAdaptiveSendWindow.SettingChanged -= SettingsChanged;
                _initialized = false;
            }
            Reset();
        }

        private static void SettingsChanged(object sender, EventArgs args)
        {
            if (!EffectiveConfig.AdaptiveSendWindowEnabled) Reset();
        }

        internal static void Reset()
        {
            Windows = new ConditionalWeakTable<object, PeerWindow>();
            // Shared transport samples also serve diagnostics. Their lifetime is owned
            // by the session/config lifecycle, not by enabling/disabling this controller.
        }

        internal static void ForgetPeer(object peer)
        {
            object socket = NetReflection.GetSocketFromRpc(NetReflection.GetPeerRpc(peer));
            if (socket == null) return;
            Windows.Remove(socket);
        }

        // Called once per SendZDOs invocation; the transpiler reuses the result for both guards.
        // Flush retains the existing common cap and never trains the normal-traffic controller.
        internal static int ForPeer(object peer, bool flush)
        {
            if (!EffectiveConfig.SchedulerEnabled) return 10240;
            int cap = EffectiveConfig.ZdoQueueLimitBytes;
            // Normal operation uses only the fixed cap. Keep this branch ahead of socket
            // resolution, timing, telemetry locks/native queries and adaptive state access.
            if (flush || !EffectiveConfig.AdaptiveSendWindowEnabled)
            {
                Record(peer, cap, cap, flush ? "fixed-flush" : "fixed-disabled");
                return cap;
            }
            // This is a server-local experiment. SendZDOs is also used by clients,
            // so checking the scheduler entry point alone is insufficient.
            if (!NetReflection.IsServer()) return cap;
            object socket = NetReflection.GetSocketFromRpc(NetReflection.GetPeerRpc(peer));
            int window = SelectForSocket(socket, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, cap, out string reason);
            Record(peer, cap, window, reason);
            return window;
        }

        internal static int ForSocket(object socket, double nowSeconds)
        {
            if (!EffectiveConfig.SchedulerEnabled) return 10240;
            int cap = EffectiveConfig.ZdoQueueLimitBytes;
            if (!EffectiveConfig.AdaptiveSendWindowEnabled || !NetReflection.IsServer()) return cap;
            return SelectForSocket(socket, nowSeconds, cap, out _);
        }

        private static int SelectForSocket(object socket, double nowSeconds, int cap, out string reason)
        {
            reason = "fallback-no-socket";
            if (socket == null) return cap;
            try
            {
                if (!TransportTelemetry.TryGet(socket, nowSeconds, out TransportObservation observation, out reason))
                {
                    Windows.Remove(socket);
                    return cap;
                }
                PeerWindow state = Windows.GetValue(socket, NewWindow);
                if (state.Connection != observation.ConnectionId)
                {
                    state.Connection = observation.ConnectionId;
                    state.Policy = new AdaptiveWindowState();
                }
                int window = state.Policy.Select(observation, nowSeconds, cap, EffectiveConfig.SendInterval);
                reason = state.Policy.LastDecisionReason;
                return window;
            }
            catch
            {
                // Telemetry/access failures must not block world synchronization.
                Windows.Remove(socket);
                reason = "fallback-controller-error";
                return cap;
            }
        }

        private static void Record(object peer, int cap, int window, string reason)
        {
            if (ModConfig.SchedulerDiagnostics?.Value == true)
                SchedulerDiagnostics.RecordAdaptive(peer, cap, window, reason);
        }

        private static PeerWindow NewWindow(object socket) => new PeerWindow();
    }
}

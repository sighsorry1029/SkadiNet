using System;
using SkadiNet;
using Steamworks;

// Linked production controller with deliberately small configuration/role fixtures.
// Native status readers still call only the fake Steamworks methods in Program.cs.
internal static class ControllerFixtures
{
    internal static void Run(Action<bool, string> check)
    {
        const int cap = 65536;
        ModConfig.Enabled.Value = true;
        ModConfig.SchedulerThroughput.Value = 35;
        ModConfig.ExperimentalAdaptiveSendWindow.Value = false;
        ModConfig.SchedulerDiagnostics.Value = false;
        NetReflection.Server = true;
        AdaptiveSendWindow.Initialize();
        AdaptiveSendWindow.Initialize();
        check(ModConfig.ExperimentalAdaptiveSendWindow.Subscribers == 1, "controller initialization subscribes once");
        var socket = new ZSteamSocket(100);
        var peer = new FixturePeer(socket);
        TransportTelemetry.Reset();
        SteamNetworkingSockets.Reset();
        SteamGameServerNetworkingSockets.Reset();
        SteamNetworkingSockets.Status.m_flConnectionQualityRemote = 0.8f;

        check(AdaptiveSendWindow.ForPeer(peer, false) == cap && SteamNetworkingSockets.Calls == 0,
            "default OFF uses fixed cap without telemetry");
        check(TransportTelemetry.TryGet(socket, 1, out _), "diagnostic-only sampler gets first observation");
        ModConfig.SchedulerDiagnostics.Value = true;
        check(AdaptiveSendWindow.ForPeer(peer, false) == cap && SteamNetworkingSockets.Calls == 1,
            "diagnostics alone never activates the controller or adds a native read");
        check(SchedulerDiagnostics.LastReason == "fixed-disabled", "fixed mode reason records without control");
        ModConfig.ExperimentalAdaptiveSendWindow.Value = true;
        check(AdaptiveSendWindow.ForSocket(socket, 1) == cap && SteamNetworkingSockets.Calls == 1,
            "controller reuses diagnostic observation");
        int reduced = AdaptiveSendWindow.ForSocket(socket, 2);
        check(reduced < cap && SteamNetworkingSockets.Calls == 2, "sustained poor quality reduces server window");
        check(TransportTelemetry.TryGet(socket, 2, out _) && SteamNetworkingSockets.Calls == 2,
            "diagnostic consumer reuses controller refresh");
        check(AdaptiveSendWindow.ForPeer(peer, true) == cap && SteamNetworkingSockets.Calls == 2,
            "flush keeps fixed cap without reading transport or training");
        check(AdaptiveSendWindow.ForSocket(socket, 2.1) == reduced && SteamNetworkingSockets.Calls == 2,
            "flush did not discard the normal controller state");

        ModConfig.ExperimentalAdaptiveSendWindow.Value = false;
        check(AdaptiveSendWindow.ForSocket(socket, 2.2) == cap && SteamNetworkingSockets.Calls == 2,
            "OFF immediately restores fixed cap");
        check(TransportTelemetry.TryGet(socket, 2.3, out TransportObservation retained) &&
            retained.TimestampSeconds == 2 && SteamNetworkingSockets.Calls == 2,
            "turning controller OFF preserves shared diagnostic sample");
        ModConfig.ExperimentalAdaptiveSendWindow.Value = true;
        check(AdaptiveSendWindow.ForSocket(socket, 2.4) == cap && SteamNetworkingSockets.Calls == 2,
            "re-enable starts fresh controller state using retained shared sample");
        reduced = AdaptiveSendWindow.ForSocket(socket, 3);
        check(reduced < cap, "re-enabled controller must confirm congestion before reducing again");
        AdaptiveSendWindow.Reset();
        check(AdaptiveSendWindow.ForSocket(socket, 3.1) == cap && SteamNetworkingSockets.Calls == 3,
            "controller reset leaves shared transport cache intact");

        int before = SteamNetworkingSockets.Calls;
        NetReflection.Server = false;
        NetReflection.PeerLookups = 0;
        check(AdaptiveSendWindow.ForPeer(peer, false) == cap && NetReflection.PeerLookups == 0 && SteamNetworkingSockets.Calls == before,
            "client role cannot activate adaptive measurement or peer lookup");
        check(AdaptiveSendWindow.ForSocket(socket, 4) == cap && SteamNetworkingSockets.Calls == before,
            "direct controller entry also rejects client role");
        NetReflection.Server = true;

        ModConfig.Enabled.Value = false;
        check(AdaptiveSendWindow.ForPeer(peer, false) == 10240 && SteamNetworkingSockets.Calls == before,
            "master OFF preserves vanilla cap without transport work");
        ModConfig.Enabled.Value = true;
        ModConfig.SchedulerThroughput.Value = 0;
        check(AdaptiveSendWindow.ForPeer(peer, false) == 10240 && SteamNetworkingSockets.Calls == before,
            "scheduler slider zero preserves vanilla cap without transport work");
        ModConfig.SchedulerThroughput.Value = 35;

        check(AdaptiveSendWindow.ForPeer(new FixturePeer(new object()), false) == cap &&
            SchedulerDiagnostics.LastReason == "fallback-unsupported-transport", "unsupported transport restores cap and records exact reason");
        check(AdaptiveSendWindow.ForPeer(new FixturePeer(null), false) == cap &&
            SchedulerDiagnostics.LastReason == "fallback-no-socket", "missing socket safely restores cap");

        TransportTelemetry.Reset();
        AdaptiveSendWindow.Reset();
        SteamNetworkingSockets.Reset();
        SteamNetworkingSockets.Status.m_flConnectionQualityRemote = 0.8f;
        AdaptiveSendWindow.ForSocket(socket, 10);
        reduced = AdaptiveSendWindow.ForSocket(socket, 11);
        check(reduced < cap, "connection fixture reaches reduced window");
        socket.SetHandle(101);
        check(AdaptiveSendWindow.ForSocket(socket, 11.1) == cap, "new connection identity does not inherit old penalty");
        AdaptiveSendWindow.ForSocket(socket, 12.1);
        AdaptiveSendWindow.ForgetPeer(peer);
        before = SteamNetworkingSockets.Calls;
        check(AdaptiveSendWindow.ForSocket(socket, 12.2) == cap && SteamNetworkingSockets.Calls == before,
            "forget clears controller state and leaves shared telemetry lifetime to caller");

        AdaptiveSendWindow.Shutdown();
        AdaptiveSendWindow.Shutdown();
        check(ModConfig.ExperimentalAdaptiveSendWindow.Subscribers == 0 && ModConfig.Enabled.Subscribers == 0 &&
            ModConfig.SchedulerThroughput.Subscribers == 0, "shutdown removes configuration handlers idempotently");
        TransportTelemetry.Reset();
    }
}

namespace SkadiNet
{
    internal sealed class FixtureSetting<T>
    {
        private T _value;
        internal FixtureSetting(T value) { _value = value; }
        internal T Value { get => _value; set { _value = value; _changed?.Invoke(this, EventArgs.Empty); } }
        private EventHandler _changed;
        internal event EventHandler SettingChanged { add => _changed += value; remove => _changed -= value; }
        internal int Subscribers => _changed?.GetInvocationList().Length ?? 0;
    }
    internal static class ModConfig
    {
        internal static readonly FixtureSetting<bool> Enabled = new FixtureSetting<bool>(true);
        internal static readonly FixtureSetting<int> SchedulerThroughput = new FixtureSetting<int>(35);
        internal static readonly FixtureSetting<bool> ExperimentalAdaptiveSendWindow = new FixtureSetting<bool>(false);
        internal static readonly FixtureSetting<bool> SchedulerDiagnostics = new FixtureSetting<bool>(false);
    }
    internal static class EffectiveConfig
    {
        internal static bool SchedulerEnabled => ModConfig.Enabled.Value && ModConfig.SchedulerThroughput.Value > 0;
        internal static bool AdaptiveSendWindowEnabled => SchedulerEnabled && ModConfig.ExperimentalAdaptiveSendWindow.Value;
        internal static int ZdoQueueLimitBytes => 65536;
        internal static double SendInterval => 0.065;
    }
    internal sealed class FixturePeer
    {
        internal readonly object Socket;
        internal FixturePeer(object socket) { Socket = socket; }
    }
    internal static class NetReflection
    {
        internal static bool Server;
        internal static int PeerLookups;
        internal static bool IsServer() => Server;
        internal static object GetPeerRpc(object peer) { PeerLookups++; return (peer as FixturePeer)?.Socket; }
        internal static object GetSocketFromRpc(object rpc) => rpc;
    }
    internal static class SchedulerDiagnostics
    {
        internal static string LastReason;
        internal static void RecordAdaptive(object peer, int cap, int window, string reason) { LastReason = reason; }
    }
}

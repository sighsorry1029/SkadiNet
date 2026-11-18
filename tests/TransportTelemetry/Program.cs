using System;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using SkadiNet;
using Steamworks;

internal static class Program
{
    private static int _assertions;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        _assertions++;
    }

    private static ZSteamSocket Fresh()
    {
        TransportTelemetry.Reset();
        SteamNetworkingSockets.Reset();
        SteamGameServerNetworkingSockets.Reset();
        return new ZSteamSocket(1);
    }

    private static bool Read(ZSteamSocket socket, double now, out TransportObservation observation) =>
        TransportTelemetry.TryGet(socket, now, out observation);

    private static int Main(string[] args)
    {
        try
        {
            RunPolicyFixtures();
            ControllerFixtures.Run(Check);
            if (args.Length != 0) CheckOriginalMetadata(args[0]);
            Console.WriteLine("Transport telemetry: " + _assertions + " assertions passed.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void RunPolicyFixtures()
    {
        ZSteamSocket socket = Fresh();
        Check(Read(socket, 0, out TransportObservation first), "first valid sample");
        Check(first.ConnectionId == 1 && first.TimestampSeconds == 0, "identity and exact sample time");
        Check(first.RttMs == 50 && first.OutBytesPerSecond == 12345, "actual traffic and ping");
        Check(first.PendingBytes == 500 && first.UnackedBytes == 700, "pending and unacked stay distinct");
        Check(first.OutBytesPerSecond != SteamNetworkingSockets.Status.m_nSendRateBytesPerSecond, "configured rate is not traffic");
        SteamNetworkingSockets.Status.m_flOutBytesPerSec = 999;
        Check(Read(socket, 0.99, out TransportObservation cached) && cached.OutBytesPerSecond == 12345 && cached.TimestampSeconds == 0, "one-second cache");
        Check(SteamNetworkingSockets.Calls == 1, "cached read does not query API");
        Check(Read(socket, 1, out cached) && cached.OutBytesPerSecond == 999 && cached.TimestampSeconds == 1, "sample refresh at interval");
        Check(SteamNetworkingSockets.Calls == 2, "one query per second");
        SteamNetworkingSockets.Result = EResult.k_EResultFail;
        Check(Read(socket, 2, out cached) && cached.TimestampSeconds == 1, "transient failure retains original time");
        Check(Read(socket, 4, out cached), "sample valid through three seconds");
        Check(!Read(socket, 4.01, out cached), "stale sample unavailable without retry storm");
        Check(!TransportTelemetry.TryGet(socket, 4.02, out cached, out string reason) && reason == "fallback-stale-telemetry",
            "stale telemetry has an explicit diagnostic reason");
        Check(SteamGameServerNetworkingSockets.Calls == 0, "invalid connection does not probe other API");

        socket = Fresh();
        SteamNetworkingSockets.Throw = true;
        Check(Read(socket, 0, out cached), "unavailable client interface uses server interface");
        Check(SteamNetworkingSockets.Calls == 1 && SteamGameServerNetworkingSockets.Calls == 1, "fallback queried once");
        Check(Read(socket, 1, out cached) && SteamNetworkingSockets.Calls == 1 && SteamGameServerNetworkingSockets.Calls == 2, "available interface remembered");

        socket = Fresh();
        Check(Read(socket, 10, out cached), "valid before connection replacement");
        socket.SetHandle(2);
        SteamNetworkingSockets.Status.m_nPing = 77;
        Check(Read(socket, 10.1, out cached) && cached.ConnectionId == 2 && cached.RttMs == 77, "handle replacement resets cache immediately");
        socket.SetHandle(0);
        Check(!Read(socket, 10.2, out cached), "closed handle cannot use cached sample");
        Check(!TransportTelemetry.TryGet(socket, 10.2, out cached, out reason) && reason == "fallback-no-connection",
            "closed handle reason differs from stale telemetry");
        socket.SetHandle(3);
        Check(Read(socket, 10.3, out cached) && cached.ConnectionId == 3, "reconnected socket fresh sample");
        Check(Read(socket, 1, out cached) && cached.TimestampSeconds == 1, "clock rollback resets cache");
        TransportTelemetry.Forget(socket);
        Check(Read(socket, 1.1, out cached) && cached.TimestampSeconds == 1.1, "forget forces fresh sample");
        TransportTelemetry.Reset();
        Check(Read(socket, 1.2, out cached) && cached.TimestampSeconds == 1.2, "session reset forces fresh sample");

        socket = Fresh();
        Check(Read(socket, 0, out cached), "connected before native disconnection");
        SteamNetworkingSockets.Status.m_eState = ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer;
        Check(!Read(socket, 1, out cached), "native disconnected state invalidates sample");
        Check(!TransportTelemetry.TryGet(socket, 1.1, out cached, out reason) && reason == "fallback-disconnected",
            "disconnected cached reason preserved between refresh attempts");
        SteamNetworkingSockets.Status = SteamNetworkingSockets.GoodStatus();
        Check(Read(socket, 2, out cached), "connected status recovers");

        socket = Fresh();
        SteamNetworkingSockets.Status.m_nPing = 0;
        Check(Read(socket, 0, out cached) && cached.RttMs == 1, "submillisecond RTT normalized");
        socket = Fresh();
        SteamNetworkingSockets.Status.m_nPing = 0;
        SteamNetworkingSockets.Status.m_flConnectionQualityLocal = 0;
        SteamNetworkingSockets.Status.m_flConnectionQualityRemote = 0;
        Check(!Read(socket, 0, out cached), "uninitialised zero ping and quality rejected");
        socket = Fresh();
        SteamNetworkingSockets.Status.m_flOutBytesPerSec = 0;
        SteamNetworkingSockets.Status.m_flConnectionQualityLocal = -1;
        SteamNetworkingSockets.Status.m_flConnectionQualityRemote = -1;
        Check(Read(socket, 0, out cached) && cached.OutBytesPerSecond == 0 && cached.RemoteQuality == -1, "idle and unknown quality allowed");
        socket = Fresh();
        SteamNetworkingSockets.Status.m_flOutBytesPerSec = float.NaN;
        Check(!Read(socket, 0, out cached), "NaN rate rejected");
        socket = Fresh();
        SteamNetworkingSockets.Status.m_flConnectionQualityRemote = float.PositiveInfinity;
        Check(!Read(socket, 0, out cached), "infinite quality rejected");
        socket = Fresh();
        SteamNetworkingSockets.Status.m_flConnectionQualityLocal = -0.1f;
        Check(!Read(socket, 0, out cached), "invalid negative quality rejected");
        socket = Fresh();
        SteamNetworkingSockets.Status.m_cbSentUnackedReliable = -1;
        Check(!Read(socket, 0, out cached), "negative queue rejected");
        socket = Fresh();
        SteamNetworkingSockets.Status.m_nPing = 60001;
        Check(!Read(socket, 0, out cached), "out-of-range RTT rejected");
        socket = Fresh();
        SteamNetworkingSockets.Status.m_cbPendingReliable = int.MaxValue;
        SteamNetworkingSockets.Status.m_cbPendingUnreliable = int.MaxValue;
        Check(Read(socket, 0, out cached) && cached.PendingBytes == int.MaxValue, "pending sum saturates safely");
        Check(!TransportTelemetry.TryGet(new object(), 0, out cached), "unsupported transport unavailable");
        Check(!TransportTelemetry.TryGet(new object(), 0, out cached, out reason) && reason == "fallback-unsupported-transport",
            "unsupported transport is identified without a native call");
        Check(!TransportTelemetry.TryGet(null, 0, out cached), "null socket unavailable");
        Check(!Read(socket, double.NaN, out cached) && !Read(socket, -1, out cached), "invalid clocks rejected");
        var independent = new ZSteamSocket(4);
        Check(Read(independent, 0, out cached) && cached.ConnectionId == 4, "per-socket identity isolated");
    }

    private static void CheckOriginalMetadata(string managedDirectory)
    {
        string directory = Path.GetFullPath(managedDirectory);
        AppDomain.CurrentDomain.AssemblyResolve += (sender, eventArgs) =>
        {
            string file = Path.Combine(directory, new AssemblyName(eventArgs.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        Assembly game = Assembly.LoadFrom(Path.Combine(directory, "assembly_valheim.dll"));
        Type originalSocket = game.GetType("ZSteamSocket", true);
        ReflectionCache.ZSteamSocketType = originalSocket;
        typeof(TransportTelemetry).GetMethod("ResolveReaders", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
        var getter = (Func<object, uint>)typeof(TransportTelemetry).GetField("_connection", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        Check(getter != null, "original private connection getter compiles");
        Check(typeof(TransportTelemetry).GetField("_clientStatus", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) != null, "original client status delegate compiles");
        Check(typeof(TransportTelemetry).GetField("_gameServerStatus", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) != null, "original server status delegate compiles");
        FieldInfo field = originalSocket.GetField("m_con", BindingFlags.Instance | BindingFlags.NonPublic);
        Check(field != null && field.IsPrivate, "original connection remains private");
        object socket = FormatterServices.GetUninitializedObject(originalSocket);
        object handle = Activator.CreateInstance(field.FieldType);
        field.FieldType.GetField("m_HSteamNetConnection").SetValue(handle, 42u);
        field.SetValue(socket, handle);
        Check(getter(socket) == 42u, "private original handle access executes");
        Check(game.Location.StartsWith(directory, StringComparison.OrdinalIgnoreCase), "loaded supplied original snapshot");
        Console.WriteLine("Original binding validated: " + game.Location + "; native status queries deliberately not invoked.");
    }
}

namespace SkadiNet
{
    internal static class ReflectionCache { internal static Type ZSteamSocketType = typeof(global::ZSteamSocket); }
}

internal sealed class ZSteamSocket
{
    private HSteamNetConnection m_con;
    internal ZSteamSocket(uint value) { SetHandle(value); }
    internal void SetHandle(uint value) { m_con = new HSteamNetConnection { m_HSteamNetConnection = value }; }
    internal uint PeekHandle => m_con.m_HSteamNetConnection;
}

namespace Steamworks
{
    public struct HSteamNetConnection { public uint m_HSteamNetConnection; }
    public enum EResult { k_EResultOK = 1, k_EResultFail = 2 }
    public enum ESteamNetworkingConnectionState { k_ESteamNetworkingConnectionState_Connected = 3, k_ESteamNetworkingConnectionState_ClosedByPeer = 4 }
    public struct SteamNetConnectionRealTimeLaneStatus_t { }
    public struct SteamNetConnectionRealTimeStatus_t
    {
        public ESteamNetworkingConnectionState m_eState;
        public int m_nPing;
        public float m_flOutBytesPerSec;
        public float m_flConnectionQualityLocal, m_flConnectionQualityRemote;
        public int m_cbPendingReliable, m_cbPendingUnreliable, m_cbSentUnackedReliable;
        public int m_nSendRateBytesPerSecond;
    }
    public static class SteamNetworkingSockets
    {
        public static int Calls;
        public static bool Throw;
        public static EResult Result;
        public static SteamNetConnectionRealTimeStatus_t Status;
        public static SteamNetConnectionRealTimeStatus_t GoodStatus() => new SteamNetConnectionRealTimeStatus_t
        {
            m_eState = ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected,
            m_nPing = 50, m_flOutBytesPerSec = 12345, m_flConnectionQualityLocal = 1, m_flConnectionQualityRemote = 0.99f,
            m_cbPendingReliable = 300, m_cbPendingUnreliable = 200, m_cbSentUnackedReliable = 700,
            m_nSendRateBytesPerSecond = 50000000
        };
        public static void Reset() { Calls = 0; Throw = false; Result = EResult.k_EResultOK; Status = GoodStatus(); }
        public static EResult GetConnectionRealTimeStatus(HSteamNetConnection connection, ref SteamNetConnectionRealTimeStatus_t status,
            int lanes, ref SteamNetConnectionRealTimeLaneStatus_t laneStatus)
        {
            Calls++;
            if (Throw) throw new InvalidOperationException("fixture interface unavailable");
            status = Status;
            return Result;
        }
    }
    public static class SteamGameServerNetworkingSockets
    {
        public static int Calls;
        public static void Reset() { Calls = 0; }
        public static EResult GetConnectionRealTimeStatus(HSteamNetConnection connection, ref SteamNetConnectionRealTimeStatus_t status,
            int lanes, ref SteamNetConnectionRealTimeLaneStatus_t laneStatus)
        {
            Calls++;
            status = SteamNetworkingSockets.GoodStatus();
            return EResult.k_EResultOK;
        }
    }
}

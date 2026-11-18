using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SkadiNet
{
    // Transport observations are independent of optional diagnostic logging. OutBytesPerSecond is
    // recent traffic actually transmitted by Steam, NOT its configured/estimated send-rate ceiling.
    internal struct TransportObservation
    {
        internal uint ConnectionId;
        internal double TimestampSeconds;
        internal float RttMs;
        internal float OutBytesPerSecond;
        internal float LocalQuality;
        internal float RemoteQuality;
        internal int PendingBytes;
        internal int UnackedBytes;
    }

    internal static class TransportTelemetry
    {
        internal const double SampleIntervalSeconds = 1.0;
        internal const double SampleLifetimeSeconds = 3.0;

        private sealed class SocketSample
        {
            internal uint Connection;
            internal bool Attempted;
            internal double LastAttempt;
            internal bool HasValue;
            internal bool UseGameServer;
            internal string FailureReason = "fallback-telemetry-unavailable";
            internal TransportObservation Value;
        }

        // Assigned by the cached expression built from the original Steamworks metadata below.
#pragma warning disable CS0649
        private struct RawStatus
        {
            internal bool Success;
            internal bool Connected;
            internal int Ping;
            internal float OutBytes;
            internal float LocalQuality;
            internal float RemoteQuality;
            internal int PendingReliable;
            internal int PendingUnreliable;
            internal int Unacked;
        }
#pragma warning restore CS0649

        private static readonly object Gate = new object();
        private static ConditionalWeakTable<object, SocketSample> Samples = new ConditionalWeakTable<object, SocketSample>();
        private static Type _socketType;
        private static Func<object, uint> _connection;
        private static Func<object, RawStatus> _clientStatus;
        private static Func<object, RawStatus> _gameServerStatus;

        internal static bool TryGet(object socket, double nowSeconds, out TransportObservation observation)
            => TryGet(socket, nowSeconds, out observation, out _);

        // The reason is a bounded literal, not a per-attempt log or allocated status string.
        // A retained successful value keeps its original timestamp after a failed refresh.
        internal static bool TryGet(object socket, double nowSeconds, out TransportObservation observation, out string reason)
        {
            observation = default;
            reason = socket == null ? "fallback-no-socket" : "fallback-invalid-clock";
            if (socket == null || double.IsNaN(nowSeconds) || double.IsInfinity(nowSeconds) || nowSeconds < 0)
                return false;

            lock (Gate)
            {
                ResolveReaders();
                // Unknown wrappers and PlayFab retain the established common window. Their queue,
                // RTT and quality semantics are not interchangeable with Steam's status structure.
                if (_connection == null || socket.GetType() != _socketType)
                {
                    reason = "fallback-unsupported-transport";
                    return false;
                }
                SocketSample sample = Samples.GetValue(socket, NewSample);
                uint connection;
                try { connection = _connection(socket); }
                catch { Samples.Remove(socket); reason = "fallback-connection-access"; return false; }
                if (connection == 0)
                {
                    Samples.Remove(socket);
                    reason = "fallback-no-connection";
                    return false;
                }
                if (sample.Connection != connection || (sample.Attempted && nowSeconds < sample.LastAttempt))
                {
                    sample.Connection = connection;
                    sample.Attempted = false;
                    sample.HasValue = false;
                    sample.UseGameServer = false;
                    sample.FailureReason = "fallback-telemetry-unavailable";
                }

                if (!sample.Attempted || nowSeconds - sample.LastAttempt >= SampleIntervalSeconds)
                {
                    sample.Attempted = true;
                    sample.LastAttempt = nowSeconds;
                    if (TryRead(socket, sample, out RawStatus status))
                    {
                        if (!status.Connected)
                        {
                            sample.HasValue = false;
                            sample.FailureReason = "fallback-disconnected";
                        }
                        else if (TryConvert(status, nowSeconds, out TransportObservation next))
                        {
                            next.ConnectionId = connection;
                            sample.Value = next;
                            sample.HasValue = true;
                            sample.FailureReason = null;
                        }
                        else sample.FailureReason = "fallback-invalid-telemetry";
                    }
                    else sample.FailureReason = "fallback-telemetry-unavailable";
                }

                if (!sample.HasValue || nowSeconds - sample.Value.TimestampSeconds > SampleLifetimeSeconds)
                {
                    reason = sample.HasValue ? "fallback-stale-telemetry" : sample.FailureReason;
                    return false;
                }
                observation = sample.Value;
                reason = sample.FailureReason != null ? "cached-refresh-failed" :
                    sample.Value.TimestampSeconds == nowSeconds ? "sampled" : "cached";
                return true;
            }
        }

        internal static void Forget(object socket)
        {
            if (socket == null) return;
            lock (Gate) Samples.Remove(socket);
        }

        internal static void Reset()
        {
            lock (Gate) Samples = new ConditionalWeakTable<object, SocketSample>();
        }

        private static SocketSample NewSample(object socket) => new SocketSample();

        private static bool TryRead(object socket, SocketSample sample, out RawStatus status)
        {
            status = default;
            Func<object, RawStatus> primary = sample.UseGameServer ? _gameServerStatus : _clientStatus;
            Func<object, RawStatus> secondary = sample.UseGameServer ? _clientStatus : _gameServerStatus;
            try
            {
                if (primary != null)
                {
                    status = primary(socket);
                    // A valid API reporting an invalid connection is not a reason to query another
                    // interface: an unrelated connection there could have the same numeric handle.
                    return status.Success;
                }
            }
            catch { }

            // Both inspected original client/server builds use the client interface. Some hosts
            // expose only the game-server interface; try it only if the primary is unavailable.
            try
            {
                if (secondary == null) return false;
                status = secondary(socket);
                if (status.Success) sample.UseGameServer = !sample.UseGameServer;
                return status.Success;
            }
            catch { return false; }
        }

        private static bool TryConvert(RawStatus raw, double now, out TransportObservation value)
        {
            value = default;
            if (!raw.Success || !raw.Connected || raw.Ping < 0 || raw.Ping > 60000 ||
                !FiniteNonnegative(raw.OutBytes) || !ValidQuality(raw.LocalQuality) || !ValidQuality(raw.RemoteQuality) ||
                raw.PendingReliable < 0 || raw.PendingUnreliable < 0 || raw.Unacked < 0)
                return false;
            // A real successful status may round sub-millisecond RTT down to zero. Require a
            // positive quality observation to distinguish it from an uninitialised measurement.
            if (raw.Ping == 0 && raw.LocalQuality <= 0 && raw.RemoteQuality <= 0) return false;
            value = new TransportObservation
            {
                TimestampSeconds = now,
                RttMs = Math.Max(1, raw.Ping),
                OutBytesPerSecond = raw.OutBytes,
                LocalQuality = raw.LocalQuality,
                RemoteQuality = raw.RemoteQuality,
                PendingBytes = (int)Math.Min(int.MaxValue, (long)raw.PendingReliable + raw.PendingUnreliable),
                UnackedBytes = raw.Unacked
            };
            return true;
        }

        private static bool FiniteNonnegative(float value) => !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0;
        private static bool ValidQuality(float value) => value == -1f || (FiniteNonnegative(value) && value <= 1f);

        private static void ResolveReaders()
        {
            Type socketType = ReflectionCache.ZSteamSocketType;
            if (socketType == null || socketType == _socketType) return;
            _socketType = socketType;
            _connection = null;
            _clientStatus = null;
            _gameServerStatus = null;
            try
            {
                FieldInfo connection = socketType.GetField("m_con", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (connection == null || connection.IsStatic || connection.FieldType.FullName != "Steamworks.HSteamNetConnection") return;
                FieldInfo handle = RequiredField(connection.FieldType, "m_HSteamNetConnection", typeof(uint));
                ParameterExpression socket = Expression.Parameter(typeof(object), "socket");
                Expression target = Expression.Field(Expression.Convert(socket, socketType), connection);
                _connection = Expression.Lambda<Func<object, uint>>(Expression.Field(target, handle), socket).Compile();
                Assembly steam = connection.FieldType.Assembly;
                _clientStatus = CreateStatusReader(socketType, connection, steam.GetType("Steamworks.SteamNetworkingSockets"));
                _gameServerStatus = CreateStatusReader(socketType, connection, steam.GetType("Steamworks.SteamGameServerNetworkingSockets"));
                if (_clientStatus == null && _gameServerStatus == null) _connection = null;
            }
            catch { _connection = null; }
        }

        private static Func<object, RawStatus> CreateStatusReader(Type socketType, FieldInfo connection, Type api)
        {
            try
            {
                if (api == null) return null;
                Assembly steam = connection.FieldType.Assembly;
                Type statusType = steam.GetType("Steamworks.SteamNetConnectionRealTimeStatus_t");
                Type laneType = steam.GetType("Steamworks.SteamNetConnectionRealTimeLaneStatus_t");
                Type resultType = steam.GetType("Steamworks.EResult");
                Type stateType = steam.GetType("Steamworks.ESteamNetworkingConnectionState");
                if (statusType == null || laneType == null || resultType == null || stateType == null ||
                    !statusType.IsValueType || !laneType.IsValueType || !resultType.IsEnum || !stateType.IsEnum) return null;
                MethodInfo method = api.GetMethod("GetConnectionRealTimeStatus", BindingFlags.Static | BindingFlags.Public,
                    null, new[] { connection.FieldType, statusType.MakeByRefType(), typeof(int), laneType.MakeByRefType() }, null);
                if (method == null || method.ReturnType != resultType || method.ContainsGenericParameters) return null;

                ParameterExpression socket = Expression.Parameter(typeof(object), "socket");
                ParameterExpression status = Expression.Variable(statusType, "status");
                ParameterExpression lanes = Expression.Variable(laneType, "lanes");
                ParameterExpression result = Expression.Variable(resultType, "result");
                MemberInitExpression output = Expression.MemberInit(Expression.New(typeof(RawStatus)),
                    BindRaw(nameof(RawStatus.Success), Expression.Equal(result, Expression.Constant(Enum.Parse(resultType, "k_EResultOK"), resultType))),
                    BindRaw(nameof(RawStatus.Connected), Expression.Equal(Expression.Field(status, RequiredField(statusType, "m_eState", stateType)),
                        Expression.Constant(Enum.Parse(stateType, "k_ESteamNetworkingConnectionState_Connected"), stateType))),
                    BindRaw(nameof(RawStatus.Ping), Expression.Field(status, RequiredField(statusType, "m_nPing", typeof(int)))),
                    BindRaw(nameof(RawStatus.OutBytes), Expression.Field(status, RequiredField(statusType, "m_flOutBytesPerSec", typeof(float)))),
                    BindRaw(nameof(RawStatus.LocalQuality), Expression.Field(status, RequiredField(statusType, "m_flConnectionQualityLocal", typeof(float)))),
                    BindRaw(nameof(RawStatus.RemoteQuality), Expression.Field(status, RequiredField(statusType, "m_flConnectionQualityRemote", typeof(float)))),
                    BindRaw(nameof(RawStatus.PendingReliable), Expression.Field(status, RequiredField(statusType, "m_cbPendingReliable", typeof(int)))),
                    BindRaw(nameof(RawStatus.PendingUnreliable), Expression.Field(status, RequiredField(statusType, "m_cbPendingUnreliable", typeof(int)))),
                    BindRaw(nameof(RawStatus.Unacked), Expression.Field(status, RequiredField(statusType, "m_cbSentUnackedReliable", typeof(int)))));
                Expression call = Expression.Assign(result, Expression.Call(method,
                    Expression.Field(Expression.Convert(socket, socketType), connection), status, Expression.Constant(0), lanes));
                return Expression.Lambda<Func<object, RawStatus>>(
                    Expression.Block(new[] { status, lanes, result }, call, output), socket).Compile();
            }
            catch { return null; }
        }

        private static MemberAssignment BindRaw(string name, Expression expression) => Expression.Bind(
            typeof(RawStatus).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic), expression);

        private static FieldInfo RequiredField(Type type, string name, Type fieldType)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field == null || field.FieldType != fieldType || field.IsStatic) throw new MissingFieldException(type.FullName, name);
            return field;
        }
    }
}

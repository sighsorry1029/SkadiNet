using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    internal sealed class PeerQualityState
    {
        public readonly Queue<float> Samples = new Queue<float>();
        public float LastPingMs;
        public float PingEmaMs;
        public float PingMeanMs;
        public float PingStdDevMs;
        public float PingJitterMs;
        public float ConnectionQualityMs;
        public double LastUpdateTime;
        public bool HasAnySample;
    }

    internal static class PeerQualityMeter
    {
        private static readonly Dictionary<object, PeerQualityState> ByRpc = new Dictionary<object, PeerQualityState>();
        private static readonly Dictionary<Type, Func<object, int>> SocketPingReaders = new Dictionary<Type, Func<object, int>>();
        private static readonly object Lock = new object();
        private static Func<object, float> _zrpcPingGetter;

        internal static void Initialize()
        {
            lock (Lock)
            {
                ByRpc.Clear();
                SocketPingReaders.Clear();
            }

            if (ReflectionCache.ZRpcType != null)
                _zrpcPingGetter = ReflectionDelegateFactory.SingleFieldGetter(
                    ReflectionCache.SilentField(ReflectionCache.ZRpcType, "m_ping"));
        }

        internal static PeerQualityState GetOrCreateByRpc(object rpc)
        {
            if (rpc == null) return null;
            lock (Lock)
            {
                if (!ByRpc.TryGetValue(rpc, out PeerQualityState state))
                {
                    state = new PeerQualityState { PingEmaMs = 999f, ConnectionQualityMs = 999f };
                    ByRpc[rpc] = state;
                }
                return state;
            }
        }

        internal static void ClearPeer(object peerOrRpc)
        {
            object rpc = NetReflection.GetPeerRpc(peerOrRpc);
            if (rpc == null && peerOrRpc != null && ReflectionCache.ZRpcType != null && ReflectionCache.ZRpcType.IsInstanceOfType(peerOrRpc))
                rpc = peerOrRpc;
            if (rpc == null) return;

            lock (Lock)
            {
                ByRpc.Remove(rpc);
            }
        }

        internal static PeerQualityState GetByPeer(object zdoPeer)
        {
            object rpc = NetReflection.GetPeerRpc(zdoPeer);
            return GetOrCreateByRpc(rpc);
        }

        internal static void UpdateFromRpc(object rpc)
        {
            UpdateFromRpcCore(rpc);
        }

        private static PeerQualityState UpdateFromRpcCore(object rpc)
        {
            if (!EffectiveConfig.PeerQualityEnabled || rpc == null) return null;

            float pingMs = TryReadPingMs(rpc);
            if (pingMs <= 0f || float.IsNaN(pingMs) || float.IsInfinity(pingMs)) return GetOrCreateByRpc(rpc);

            PeerQualityState state = GetOrCreateByRpc(rpc);
            if (state == null) return null;

            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            lock (Lock)
            {
                double dt = state.LastUpdateTime > 0 ? Math.Max(0.001, now - state.LastUpdateTime) : 0.05;
                state.LastUpdateTime = now;

                float previousLast = state.LastPingMs;
                state.LastPingMs = pingMs;

                float halfLife = Math.Max(0.1f, EffectiveConfig.PeerPingEmaHalfLifeSeconds);
                double tau = halfLife / Math.Log(2.0);
                float alpha = (float)(1.0 - Math.Exp(-dt / tau));
                state.PingEmaMs = state.HasAnySample ? alpha * pingMs + (1f - alpha) * state.PingEmaMs : pingMs;
                state.HasAnySample = true;

                state.Samples.Enqueue(pingMs);
                while (state.Samples.Count > Math.Max(4, EffectiveConfig.PeerPingSampleWindow))
                    state.Samples.Dequeue();

                RecalculateWindowStats(state, previousLast);

                state.ConnectionQualityMs =
                    state.PingMeanMs * EffectiveConfig.PeerQualityMeanWeight +
                    state.PingStdDevMs * EffectiveConfig.PeerQualityStdDevWeight +
                    state.PingJitterMs * EffectiveConfig.PeerQualityJitterWeight +
                    state.PingEmaMs * EffectiveConfig.PeerQualityEmaWeight;
            }

            return state;
        }

        private static float TryReadPingMs(object rpc)
        {
            if (TryReadSocketPingMs(NetReflection.GetSocketFromRpc(rpc), out float socketPing))
                return socketPing;

            try
            {
                if (_zrpcPingGetter == null) return -1f;
                float ping = _zrpcPingGetter(rpc);
                // Valheim stores many time values in seconds. Treat small values as seconds.
                return ping < 10f ? ping * 1000f : ping;
            }
            catch { }
            return -1f;
        }

        private static bool TryReadSocketPingMs(object socket, out float pingMs)
        {
            pingMs = 0f;
            if (socket == null) return false;

            try
            {
                Func<object, int> readPing = GetSocketPingReader(socket.GetType());
                if (readPing == null) return false;

                int ping = readPing(socket);

                if (ping > 0)
                {
                    pingMs = ping;
                    return true;
                }

            }
            catch { }

            return false;
        }

        private static Func<object, int> GetSocketPingReader(Type socketType)
        {
            if (socketType == null) return null;

            lock (Lock)
            {
                if (SocketPingReaders.TryGetValue(socketType, out Func<object, int> cached))
                    return cached;

                Func<object, int> found = null;
                foreach (MethodInfo method in socketType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (method.Name != "GetConnectionQuality") continue;
                    found = CreateSocketPingReader(method);
                    if (found != null) break;
                }

                SocketPingReaders[socketType] = found;
                return found;
            }
        }

        private static Func<object, int> CreateSocketPingReader(MethodInfo method)
        {
            try
            {
                if (method == null || method.IsStatic || method.ContainsGenericParameters || method.ReturnType != typeof(void))
                    return null;

                ParameterInfo[] parameters = method.GetParameters();
                Type singleByRef = typeof(float).MakeByRefType();
                Type int32ByRef = typeof(int).MakeByRefType();
                if (parameters.Length != 5 ||
                    parameters[0].ParameterType != singleByRef ||
                    parameters[1].ParameterType != singleByRef ||
                    parameters[2].ParameterType != int32ByRef ||
                    parameters[3].ParameterType != singleByRef ||
                    parameters[4].ParameterType != singleByRef)
                    return null;

                ParameterExpression socket = Expression.Parameter(typeof(object), "socket");
                ParameterExpression localQuality = Expression.Variable(typeof(float), "localQuality");
                ParameterExpression remoteQuality = Expression.Variable(typeof(float), "remoteQuality");
                ParameterExpression ping = Expression.Variable(typeof(int), "ping");
                ParameterExpression outByteSec = Expression.Variable(typeof(float), "outByteSec");
                ParameterExpression inByteSec = Expression.Variable(typeof(float), "inByteSec");

                MethodCallExpression call = Expression.Call(
                    Expression.Convert(socket, method.DeclaringType),
                    method,
                    localQuality,
                    remoteQuality,
                    ping,
                    outByteSec,
                    inByteSec);

                BlockExpression body = Expression.Block(
                    new[] { localQuality, remoteQuality, ping, outByteSec, inByteSec },
                    call,
                    ping);
                return Expression.Lambda<Func<object, int>>(body, socket).Compile();
            }
            catch { return null; }
        }

        private static void RecalculateWindowStats(PeerQualityState state, float previousLast)
        {
            int n = state.Samples.Count;
            if (n == 0) return;

            float sum = 0f;
            foreach (float v in state.Samples) sum += v;
            float mean = sum / n;
            float variance = 0f;
            foreach (float v in state.Samples)
            {
                float d = v - mean;
                variance += d * d;
            }
            state.PingMeanMs = mean;
            state.PingStdDevMs = (float)Math.Sqrt(variance / Math.Max(1, n));
            state.PingJitterMs = previousLast > 0 ? Math.Abs(state.LastPingMs - previousLast) : 0f;
        }
    }

    [HarmonyPatch]
    internal static class ZRpcReceivePingPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static System.Reflection.MethodBase TargetMethod()
        {
            Type rpc = ReflectionCache.ZRpcType ?? AccessTools.TypeByName("ZRpc");
            return rpc == null ? null : AccessTools.Method(rpc, "ReceivePing");
        }

        private static void Postfix(object __instance)
        {
            PeerQualityMeter.UpdateFromRpc(__instance);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    [Flags]
    internal enum PeerFeatureFlags
    {
        None = 0,
        Compression = 1,
        DungeonLayers = 1 << 1
    }

    internal sealed class PeerFeatureState
    {
        public object Rpc;
        public object Socket;
        public bool RegisteredRpc;
        public bool SendingHandshake;
        public bool HandshakeSent;
        public bool HandshakeReceived;
        public PeerFeatureFlags RemoteCapabilities;
        public int CompressionFailures;
    }

    internal static class FeatureNegotiation
    {
        internal const int ProtocolVersion = 2;
        internal const int FeatureMagic = 0x464E4B53; // "SKNF" little-endian-ish
        internal const string RpcName = "SkadiNet_Features";

        private static readonly object Lock = new object();
        private static readonly Dictionary<object, PeerFeatureState> ByRpc = new Dictionary<object, PeerFeatureState>();
        private static readonly Dictionary<object, PeerFeatureState> BySocket = new Dictionary<object, PeerFeatureState>();

        internal static bool Ready =>
            ZPackageTools.Ready &&
            ReflectionCache.ZRpcRegisterGenericPackageMethod != null &&
            ReflectionCache.ZRpcInvokeMethod != null;

        internal static void Initialize()
        {
            lock (Lock)
            {
                ByRpc.Clear();
                BySocket.Clear();
            }
        }

        private static PeerFeatureFlags GetLocalCapabilities(object rpc)
        {
            object socket = NetReflection.GetSocketFromRpc(rpc);
            PeerFeatureFlags capabilities = SupportsCompressionTransport(socket)
                ? PeerFeatureFlags.Compression
                : PeerFeatureFlags.None;
            if (DungeonLayerFilter.CanNegotiate)
                capabilities |= PeerFeatureFlags.DungeonLayers;
            return capabilities;
        }

        private static bool SupportsCompressionTransport(object socket)
        {
            return ZPackageTools.Ready &&
                   socket != null &&
                   ReflectionCache.ZSteamSocketType != null &&
                   ReflectionCache.ZSteamSocketType.IsInstanceOfType(socket) &&
                   ReflectionCache.ZSteamSocketSendMethod != null &&
                   ReflectionCache.ZSteamSocketRecvMethod != null;
        }

        internal static PeerFeatureState GetOrCreateByRpc(object rpc)
        {
            if (rpc == null) return null;

            lock (Lock)
            {
                if (!ByRpc.TryGetValue(rpc, out PeerFeatureState state))
                {
                    state = new PeerFeatureState { Rpc = rpc };
                    ByRpc[rpc] = state;
                }

                object socket = NetReflection.GetSocketFromRpc(rpc);
                if (socket != null)
                {
                    state.Socket = socket;
                    BySocket[socket] = state;
                }

                return state;
            }
        }

        internal static void ClearPeer(object peerOrRpc)
        {
            object rpc = NetReflection.GetPeerRpc(peerOrRpc);
            if (rpc == null && peerOrRpc != null && ReflectionCache.ZRpcType != null && ReflectionCache.ZRpcType.IsInstanceOfType(peerOrRpc))
                rpc = peerOrRpc;

            object socket = NetReflection.GetSocketFromRpc(rpc);

            lock (Lock)
            {
                PeerFeatureState state = null;
                if (rpc != null) ByRpc.TryGetValue(rpc, out state);
                if (state == null && socket != null) BySocket.TryGetValue(socket, out state);

                if (rpc != null) ByRpc.Remove(rpc);
                if (socket != null) BySocket.Remove(socket);

                if (state == null) return;

                if (state.Rpc != null) ByRpc.Remove(state.Rpc);
                if (state.Socket != null) BySocket.Remove(state.Socket);

                RemoveState(ByRpc, state);
                RemoveState(BySocket, state);
            }
        }

        private static void RemoveState<TKey>(Dictionary<TKey, PeerFeatureState> map, PeerFeatureState state)
        {
            if (state == null || map.Count == 0) return;

            var remove = new List<TKey>();
            foreach (KeyValuePair<TKey, PeerFeatureState> pair in map)
            {
                if (ReferenceEquals(pair.Value, state))
                    remove.Add(pair.Key);
            }

            foreach (TKey key in remove)
                map.Remove(key);
        }

        internal static bool IsCompressionActiveForSocket(object socket)
        {
            if (!EffectiveConfig.CompressionEnabled || !SupportsCompressionTransport(socket)) return false;

            lock (Lock)
            {
                if (!BySocket.TryGetValue(socket, out PeerFeatureState state)) return false;
                if (state.CompressionFailures >= EffectiveConfig.CompressionFailureLimitPerPeer) return false;
                return !state.SendingHandshake &&
                       state.HandshakeSent &&
                       state.HandshakeReceived &&
                       Supports(state, PeerFeatureFlags.Compression);
            }
        }

        internal static bool CanDecodeCompressionFromSocket(object socket)
        {
            if (!SupportsCompressionTransport(socket)) return false;

            lock (Lock)
            {
                if (!BySocket.TryGetValue(socket, out PeerFeatureState state)) return false;
                return state.HandshakeSent &&
                       state.HandshakeReceived &&
                       Supports(state, PeerFeatureFlags.Compression);
            }
        }

        internal static bool IsDungeonLayerNegotiatedForPeer(object peer)
        {
            object rpc = NetReflection.GetPeerRpc(peer);
            if (rpc == null) return false;

            lock (Lock)
            {
                if (!ByRpc.TryGetValue(rpc, out PeerFeatureState state)) return false;
                return state.HandshakeSent &&
                       state.HandshakeReceived &&
                       Supports(state, PeerFeatureFlags.DungeonLayers);
            }
        }

        internal static bool HasNegotiatedDungeonLayerPeer()
        {
            lock (Lock)
            {
                foreach (PeerFeatureState state in ByRpc.Values)
                {
                    if (state.HandshakeSent &&
                        state.HandshakeReceived &&
                        Supports(state, PeerFeatureFlags.DungeonLayers))
                        return true;
                }
            }
            return false;
        }

        internal static void RecordCompressionFailure(object socket)
        {
            if (socket == null) return;
            lock (Lock)
            {
                if (BySocket.TryGetValue(socket, out PeerFeatureState state))
                    state.CompressionFailures++;
            }
        }

        internal static void OnNewConnection(object znetPeer)
        {
            if (!Ready) return;

            object rpc = NetReflection.GetPeerRpc(znetPeer);
            if (rpc == null) return;

            PeerFeatureState state = GetOrCreateByRpc(rpc);
            if (!RegisterRpc(rpc, state)) return;
            SendHello(rpc, state);
        }

        private static bool RegisterRpc(object rpc, PeerFeatureState state)
        {
            if (rpc == null || state == null ||
                !ZPackageTools.Ready ||
                ReflectionCache.ZRpcRegisterGenericPackageMethod == null ||
                ReflectionCache.ZRpcInvokeMethod == null ||
                ReflectionCache.ZRpcType == null ||
                ReflectionCache.ZPackageType == null)
                return false;

            lock (Lock)
            {
                if (state.RegisteredRpc) return true;
            }

            try
            {
                MethodInfo handler = typeof(FeatureNegotiation)
                    .GetMethod(nameof(RPC_Features_Generic), BindingFlags.Static | BindingFlags.NonPublic)
                    .MakeGenericMethod(ReflectionCache.ZRpcType, ReflectionCache.ZPackageType);
                Type delegateType = typeof(Action<,>).MakeGenericType(ReflectionCache.ZRpcType, ReflectionCache.ZPackageType);
                Delegate del = Delegate.CreateDelegate(delegateType, handler);
                ReflectionCache.ZRpcRegisterGenericPackageMethod.Invoke(rpc, new object[] { RpcName, del });
                lock (Lock)
                {
                    state.RegisteredRpc = true;
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void SendHello(object rpc, PeerFeatureState state, bool refresh = false)
        {
            if (rpc == null || state == null || !Ready) return;

            lock (Lock)
            {
                if ((!refresh && state.HandshakeSent) || state.SendingHandshake || !state.RegisteredRpc) return;
                state.SendingHandshake = true;
            }

            try
            {
                object pkg = ZPackageTools.NewPackage();
                ZPackageTools.WriteInt(pkg, FeatureMagic);
                ZPackageTools.WriteInt(pkg, ProtocolVersion);
                ZPackageTools.WriteInt(pkg, (int)GetLocalCapabilities(rpc));
                ZPackageTools.WriteString(pkg, Plugin.ModVersion);

                ReflectionCache.ZRpcInvokeMethod.Invoke(rpc, new object[] { RpcName, new object[] { pkg } });
                lock (Lock)
                {
                    state.HandshakeSent = true;
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                lock (Lock)
                {
                    state.SendingHandshake = false;
                }
            }
        }

        internal static void RefreshLocalCapabilities()
        {
            if (!Ready) return;

            List<PeerFeatureState> states;
            lock (Lock)
            {
                states = new List<PeerFeatureState>(ByRpc.Values);
            }

            foreach (PeerFeatureState state in states)
            {
                if (state?.Rpc != null)
                    SendHello(state.Rpc, state, true);
            }
        }

        private static void RPC_Features_Generic<TRpc, TPkg>(TRpc rpc, TPkg pkg)
        {
            RPC_Features(rpc, pkg);
        }

        private static void RPC_Features(object rpc, object pkg)
        {
            try
            {
                if (!ZPackageTools.Ready) return;

                PeerFeatureState state = GetOrCreateByRpc(rpc);
                if (state == null || pkg == null) return;

                int oldPos = ZPackageTools.GetPos(pkg);
                ZPackageTools.SetPos(pkg, 0);
                int magic = ZPackageTools.ReadInt(pkg);
                if (magic != FeatureMagic)
                {
                    ZPackageTools.SetPos(pkg, oldPos);
                    return;
                }

                int protocol = ZPackageTools.ReadInt(pkg);
                if (protocol != ProtocolVersion)
                    return;

                int flagsRaw = ZPackageTools.ReadInt(pkg);
                ZPackageTools.ReadString(pkg);

                bool shouldReply;
                lock (Lock)
                {
                    state.RemoteCapabilities = (PeerFeatureFlags)flagsRaw;
                    state.HandshakeReceived = true;
                    shouldReply = !state.HandshakeSent;
                }

                // If the remote initiated first, answer once.
                if (shouldReply)
                    SendHello(rpc, state);
            }
            catch (Exception)
            {
            }
        }

        private static bool Supports(PeerFeatureState state, PeerFeatureFlags flag)
        {
            return state != null && (state.RemoteCapabilities & flag) != 0;
        }

    }

    [HarmonyPatch]
    internal static class ZNetOnNewConnectionFeatureHandshakePatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type znet = ReflectionCache.ZNetType ?? AccessTools.TypeByName("ZNet");
            Type peer = ReflectionCache.ZNetPeerType ?? AccessTools.TypeByName("ZNetPeer");
            return znet == null || peer == null
                ? null
                : AccessTools.Method(znet, "OnNewConnection", new[] { peer });
        }

        private static void Postfix(object __0)
        {
            FeatureNegotiation.OnNewConnection(__0);
        }
    }
}

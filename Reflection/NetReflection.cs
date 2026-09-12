using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SkadiNet
{
    internal static class NetReflection
    {
        private static Func<object, object> _peerRpcGetter;
        private static Func<object, object> _peerUidGetter;
        private static Func<object, Vector3> _peerRefPosGetter;
        private static Func<object, object> _peerCharacterIdGetter;
        private static Func<object, Vector3> _znetReferencePositionGetter;
        private static Func<object, object> _rpcSocketGetter;
        private static Func<object, bool> _znetIsServer;
        private static Func<object, bool> _znetIsDedicated;

        internal static void Initialize()
        {
            _peerRpcGetter = ReflectionDelegateFactory.BoxedFieldGetter(ReflectionCache.PeerRpcField);
            _peerUidGetter = ReflectionDelegateFactory.BoxedFieldGetter(ReflectionCache.PeerUidField);
            _peerRefPosGetter = ReflectionDelegateFactory.Vector3FieldGetter(ReflectionCache.PeerRefPosField);
            _peerCharacterIdGetter = ReflectionDelegateFactory.BoxedFieldGetter(ReflectionCache.PeerCharacterIdField);
            _znetReferencePositionGetter = ReflectionDelegateFactory.Vector3InstanceMethod(ReflectionCache.ZNetGetReferencePositionMethod);
            _rpcSocketGetter = ReflectionDelegateFactory.BoxedInstanceMethod(ReflectionCache.ZRpcGetSocketMethod);
            _znetIsServer = ReflectionDelegateFactory.BooleanInstanceMethod(ReflectionCache.ZNetIsServerMethod);
            _znetIsDedicated = ReflectionDelegateFactory.BooleanInstanceMethod(ReflectionCache.ZNetIsDedicatedMethod);
        }

        internal static object ZNetInstance => ReflectionCache.ZNetInstanceField?.GetValue(null);

        internal static bool IsServer()
        {
            try
            {
                object znet = ZNetInstance;
                if (znet == null || ReflectionCache.ZNetIsServerMethod == null) return false;
                if (_znetIsServer != null)
                {
                    try { return _znetIsServer(znet); }
                    catch { }
                }
                return (bool)ReflectionCache.ZNetIsServerMethod.Invoke(znet, null);
            }
            catch { return false; }
        }

        internal static bool IsDedicatedServer()
        {
            try
            {
                object znet = ZNetInstance;
                if (znet == null || ReflectionCache.ZNetIsDedicatedMethod == null) return false;
                if (_znetIsDedicated != null)
                {
                    try { return _znetIsDedicated(znet); }
                    catch { }
                }
                return (bool)ReflectionCache.ZNetIsDedicatedMethod.Invoke(znet, null);
            }
            catch { return false; }
        }

        internal static bool TryGetPeerUid(object peerOrRpc, out long uid)
        {
            uid = 0;
            if (peerOrRpc == null) return false;

            try
            {
                object netPeer = GetNetPeer(peerOrRpc);
                object value = TryGet(_peerUidGetter, netPeer);
                if (ReflectionCache.TryConvertToLong(value, out uid)) return true;

                FieldInfo directUid = netPeer == null ? null : ReflectionCache.CachedField(netPeer.GetType(), "m_uid");
                value = directUid?.GetValue(netPeer);
                if (ReflectionCache.TryConvertToLong(value, out uid)) return true;

                return TryGetUidFromPeerObject(peerOrRpc, out uid);
            }
            catch { return false; }
        }

        private static bool TryGetUidFromPeerObject(object peerOrRpc, out long uid)
        {
            uid = 0;
            if (peerOrRpc == null) return false;
            try
            {
                FieldInfo field = ReflectionCache.CachedField(peerOrRpc.GetType(), "m_uid");
                object value = field?.GetValue(peerOrRpc);
                return ReflectionCache.TryConvertToLong(value, out uid);
            }
            catch { return false; }
        }

        internal static object GetPeerRpc(object peer)
        {
            if (peer == null) return null;
            try
            {
                if (ReflectionCache.ZRpcType != null && ReflectionCache.ZRpcType.IsInstanceOfType(peer))
                    return peer;

                object netPeer = GetNetPeer(peer);
                object rpc = TryGet(_peerRpcGetter, netPeer);
                if (rpc != null) return rpc;

                FieldInfo rpcField = netPeer == null ? null : ReflectionCache.CachedField(netPeer.GetType(), "m_rpc");
                return rpcField?.GetValue(netPeer);
            }
            catch { return null; }
        }

        internal static object GetSocketFromRpc(object rpc)
        {
            if (rpc == null) return null;
            try { return TryGet(_rpcSocketGetter, rpc) ?? ReflectionCache.ZRpcGetSocketMethod?.Invoke(rpc, null); }
            catch { return null; }
        }

        internal static bool TryGetPeerCharacterId(object peer, out object characterId)
        {
            characterId = null;
            if (peer == null) return false;

            try
            {
                object netPeer = GetNetPeer(peer);
                characterId = TryGet(_peerCharacterIdGetter, netPeer);
                return characterId != null;
            }
            catch { return false; }
        }

        internal static bool TryGetPeerRefPos(object peer, out Vector3 position)
        {
            position = Vector3.zero;
            if (peer == null) return false;
            try
            {
                object netPeer = GetNetPeer(peer);
                if (TryGetVector3(_peerRefPosGetter, netPeer, out position)) return true;

                FieldInfo direct = netPeer == null ? null : ReflectionCache.CachedField(netPeer.GetType(), "m_refPos");
                if (direct?.GetValue(netPeer) is Vector3 reflected)
                {
                    position = reflected;
                    return true;
                }
            }
            catch { }
            return false;
        }

        internal static bool TryGetReferencePosition(out Vector3 position)
        {
            position = Vector3.zero;
            try
            {
                object znet = ZNetInstance;
                if (TryGetVector3(_znetReferencePositionGetter, znet, out position)) return true;

                if (znet != null && ReflectionCache.ZNetGetReferencePositionMethod?.Invoke(znet, null) is Vector3 reflected)
                {
                    position = reflected;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static object GetNetPeer(object candidate)
        {
            if (candidate == null) return null;

            try
            {
                if (ReflectionCache.ZNetPeerType != null && ReflectionCache.ZNetPeerType.IsInstanceOfType(candidate))
                    return candidate;

                FieldInfo nestedPeer = ReflectionCache.CachedField(candidate.GetType(), "m_peer");
                object nested = nestedPeer?.GetValue(candidate);
                if (nested != null && !ReferenceEquals(nested, candidate))
                    return nested;

                if (ReflectionCache.CachedField(candidate.GetType(), "m_rpc") != null)
                    return candidate;
            }
            catch { }

            return null;
        }

        private static object TryGet(Func<object, object> getter, object instance)
        {
            try { return getter != null && instance != null ? getter(instance) : null; }
            catch { return null; }
        }

        private static bool TryGetVector3(Func<object, Vector3> getter, object instance, out Vector3 value)
        {
            value = Vector3.zero;
            try
            {
                if (getter == null || instance == null) return false;
                value = getter(instance);
                return true;
            }
            catch { return false; }
        }
    }
}

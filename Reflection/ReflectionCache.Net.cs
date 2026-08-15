using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    internal static partial class ReflectionCache
    {
        internal static Type ZNetType;
        internal static Type ZNetPeerType;
        internal static Type ZRpcType;
        internal static Type ZPackageType;
        internal static Type ZSteamSocketType;

        internal static FieldInfo ZNetInstanceField;
        internal static FieldInfo PeerRpcField;
        internal static FieldInfo PeerSocketField;
        internal static FieldInfo PeerUidField;
        internal static FieldInfo PeerRefPosField;
        internal static FieldInfo PeerCharacterIdField;
        internal static FieldInfo ZSteamSocketConnectionField;
        internal static FieldInfo ZSteamSocketSendQueueField;

        internal static MethodInfo ZNetIsServerMethod;
        internal static MethodInfo ZNetIsDedicatedMethod;
        internal static MethodInfo ZNetGetReferencePositionMethod;
        internal static MethodInfo ZRpcGetSocketMethod;
        internal static MethodInfo ZRpcInvokeMethod;
        internal static MethodInfo ZRpcRegisterGenericPackageMethod;
        internal static MethodInfo ZSteamSocketSendMethod;
        internal static MethodInfo ZSteamSocketRecvMethod;
        internal static MethodInfo ZSteamSocketGetSendQueueSizeMethod;

        private static void InitializeNetReflection()
        {
            ZNetType = AccessTools.TypeByName("ZNet");
            ZNetPeerType = AccessTools.TypeByName("ZNetPeer");
            ZRpcType = AccessTools.TypeByName("ZRpc");
            ZPackageType = AccessTools.TypeByName("ZPackage");
            ZSteamSocketType = AccessTools.TypeByName("ZSteamSocket");

            ZNetInstanceField = SilentField(ZNetType, "instance") ?? SilentField(ZNetType, "m_instance") ?? SilentField(ZNetType, "s_instance");

            PeerRpcField = SilentField(ZNetPeerType, "m_rpc");
            PeerSocketField = SilentField(ZNetPeerType, "m_socket");
            PeerUidField = SilentField(ZNetPeerType, "m_uid");
            PeerRefPosField = SilentField(ZNetPeerType, "m_refPos");
            PeerCharacterIdField = SilentField(ZNetPeerType, "m_characterID");
            ZSteamSocketConnectionField = SilentField(ZSteamSocketType, "m_con");
            ZSteamSocketSendQueueField = SilentField(ZSteamSocketType, "m_sendQueue");

            ZNetIsServerMethod = AccessTools.Method(ZNetType, "IsServer", Type.EmptyTypes);
            ZNetIsDedicatedMethod = AccessTools.Method(ZNetType, "IsDedicated", Type.EmptyTypes);
            ZNetGetReferencePositionMethod = AccessTools.Method(ZNetType, "GetReferencePosition", Type.EmptyTypes);
            ZRpcGetSocketMethod = AccessTools.Method(ZRpcType, "GetSocket", Type.EmptyTypes);
            ZRpcInvokeMethod = AccessTools.Method(ZRpcType, "Invoke", new[] { typeof(string), typeof(object[]) });
            ZRpcRegisterGenericPackageMethod = FindZRpcPackageRegisterMethod();
            ZSteamSocketSendMethod = ZPackageType == null ? null : AccessTools.Method(ZSteamSocketType, "Send", new[] { ZPackageType });
            ZSteamSocketRecvMethod = AccessTools.Method(ZSteamSocketType, "Recv", Type.EmptyTypes);
            ZSteamSocketGetSendQueueSizeMethod = AccessTools.Method(ZSteamSocketType, "GetSendQueueSize", Type.EmptyTypes);
        }

        private static MethodInfo FindZRpcPackageRegisterMethod()
        {
            if (ZRpcType == null || ZPackageType == null) return null;

            foreach (MethodInfo m in ZRpcType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (m.Name != "Register" || !m.IsGenericMethodDefinition || m.GetGenericArguments().Length != 1)
                    continue;

                ParameterInfo[] p = m.GetParameters();
                if (p.Length == 2 && p[0].ParameterType == typeof(string))
                    return m.MakeGenericMethod(ZPackageType);
            }

            return null;
        }
    }
}

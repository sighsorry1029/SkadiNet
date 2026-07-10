using System;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    internal static partial class ReflectionCache
    {
        internal static Type ZDOManType;
        internal static Type ZDOType;
        internal static Type ZDOIDType;
        internal static Type ZDOExtraDataType;
        internal static Type ZDOVarsType;

        internal static FieldInfo ZDOManPeersField;
        internal static FieldInfo ZDOManNextSendPeerField;
        internal static FieldInfo ZDOManSendTimerField;
        internal static FieldInfo ZDOManSessionIdField;
        internal static FieldInfo ZDOManInstanceField;
        internal static FieldInfo ZDOUidField;
        internal static FieldInfo ZDOObjectsBySectorField;

        internal static MethodInfo SendZDOsMethod;
        internal static MethodInfo ZDOGetVec3Method;
        internal static MethodInfo ZDOGetQuaternionMethod;
        internal static MethodInfo ZDOGetPositionMethod;
        internal static MethodInfo ZDOGetOwnerMethod;
        internal static MethodInfo ZDOSetOwnerMethod;
        internal static MethodInfo ZDOSetOwnerInternalMethod;
        internal static MethodInfo ZDOPersistentGetter;
        internal static MethodInfo ZDOIDIsNoneMethod;
        internal static MethodInfo ZDOIDUserIDGetter;
        internal static MethodInfo ZDOIDIDGetter;
        internal static MethodInfo ZDOManForceSendZDOMethod;
        internal static MethodInfo ZDOManGetZDOMethod;
        internal static MethodInfo ZDOManGetSessionIdMethod;
        internal static MethodInfo ZDOExtraDataGetFloatsMethod;
        internal static MethodInfo ZDOExtraDataGetVec3sMethod;
        internal static MethodInfo ZDOExtraDataGetQuaternionsMethod;
        internal static MethodInfo ZDOExtraDataGetIntsMethod;
        internal static MethodInfo ZDOExtraDataGetLongsMethod;
        internal static MethodInfo ZDOExtraDataGetStringsMethod;
        internal static MethodInfo ZDOExtraDataGetByteArraysMethod;

        private static void InitializeZdoReflection()
        {
            ZDOManType = AccessTools.TypeByName("ZDOMan");
            ZDOType = AccessTools.TypeByName("ZDO");
            ZDOIDType = AccessTools.TypeByName("ZDOID");
            ZDOExtraDataType = AccessTools.TypeByName("ZDOExtraData");
            ZDOVarsType = AccessTools.TypeByName("ZDOVars");

            ZDOManInstanceField = SilentField(ZDOManType, "instance") ?? SilentField(ZDOManType, "s_instance");
            ZDOManPeersField = SilentField(ZDOManType, "m_peers");
            ZDOManNextSendPeerField = SilentField(ZDOManType, "m_nextSendPeer");
            ZDOManSendTimerField = SilentField(ZDOManType, "m_sendTimer");
            ZDOManSessionIdField = SilentField(ZDOManType, "m_sessionID");
            ZDOObjectsBySectorField = SilentField(ZDOManType, "m_objectsBySector");

            ZDOUidField = SilentField(ZDOType, "m_uid");

            SendZDOsMethod = AccessTools.Method(ZDOManType, "SendZDOs");
            ZDOGetVec3Method = AccessTools.Method(ZDOType, "GetVec3", new[] { typeof(int), typeof(UnityEngine.Vector3) });
            ZDOGetQuaternionMethod = AccessTools.Method(ZDOType, "GetQuaternion", new[] { typeof(int), typeof(UnityEngine.Quaternion) });
            ZDOGetPositionMethod = AccessTools.Method(ZDOType, "GetPosition");
            ZDOGetOwnerMethod = AccessTools.Method(ZDOType, "GetOwner");
            ZDOSetOwnerMethod = AccessTools.Method(ZDOType, "SetOwner", new[] { typeof(long) });
            ZDOSetOwnerInternalMethod = AccessTools.Method(ZDOType, "SetOwnerInternal", new[] { typeof(long) });
            ZDOPersistentGetter = AccessTools.PropertyGetter(ZDOType, "Persistent") ?? AccessTools.Method(ZDOType, "get_Persistent");
            ZDOIDIsNoneMethod = AccessTools.Method(ZDOIDType, "IsNone");
            ZDOIDUserIDGetter = AccessTools.PropertyGetter(ZDOIDType, "UserID") ?? AccessTools.Method(ZDOIDType, "get_UserID");
            ZDOIDIDGetter = AccessTools.PropertyGetter(ZDOIDType, "ID") ?? AccessTools.Method(ZDOIDType, "get_ID");
            ZDOManForceSendZDOMethod = AccessTools.Method(ZDOManType, "ForceSendZDO", new[] { ZDOIDType }) ?? AccessTools.Method(ZDOManType, "ForceSendZDO");
            ZDOManGetZDOMethod = AccessTools.Method(ZDOManType, "GetZDO", new[] { ZDOIDType }) ?? AccessTools.Method(ZDOManType, "GetZDO");
            ZDOManGetSessionIdMethod = AccessTools.Method(ZDOManType, "GetSessionID");

            InitializeZdoExtraDataReflection();
        }

        private static void InitializeZdoExtraDataReflection()
        {
            if (ZDOExtraDataType == null || ZDOIDType == null) return;

            ZDOExtraDataGetFloatsMethod = AccessTools.Method(ZDOExtraDataType, "GetFloats", new[] { ZDOIDType });
            ZDOExtraDataGetVec3sMethod = AccessTools.Method(ZDOExtraDataType, "GetVec3s", new[] { ZDOIDType });
            ZDOExtraDataGetQuaternionsMethod = AccessTools.Method(ZDOExtraDataType, "GetQuaternions", new[] { ZDOIDType });
            ZDOExtraDataGetIntsMethod = AccessTools.Method(ZDOExtraDataType, "GetInts", new[] { ZDOIDType });
            ZDOExtraDataGetLongsMethod = AccessTools.Method(ZDOExtraDataType, "GetLongs", new[] { ZDOIDType });
            ZDOExtraDataGetStringsMethod = AccessTools.Method(ZDOExtraDataType, "GetStrings", new[] { ZDOIDType });
            ZDOExtraDataGetByteArraysMethod = AccessTools.Method(ZDOExtraDataType, "GetByteArrays", new[] { ZDOIDType });
        }
    }
}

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
        internal static Type ZNetSceneType;
        internal static Type ZoneSystemType;
        internal static Type TeleportType;
        internal static Type DungeonGeneratorType;

        internal static FieldInfo ZDOManPeersField;
        internal static FieldInfo ZDOManNextSendPeerField;
        internal static FieldInfo ZDOManSendTimerField;
        internal static FieldInfo ZDOManSessionIdField;
        internal static FieldInfo ZDOManInstanceField;
        internal static FieldInfo ZDOUidField;
        internal static FieldInfo ZDOObjectsBySectorField;
        internal static FieldInfo ZDOManTempSectorObjectsField;
        internal static FieldInfo ZDOManTempToSyncDistantField;
        internal static FieldInfo ZNetSceneInstanceField;
        internal static FieldInfo ZNetSceneNamedPrefabsField;
        internal static FieldInfo ZNetSceneTempCurrentObjectsField;
        internal static FieldInfo ZNetSceneTempCurrentDistantObjectsField;

        internal static MethodInfo SendZDOsMethod;
        internal static MethodInfo ZDOGetVec3Method;
        internal static MethodInfo ZDOGetQuaternionMethod;
        internal static MethodInfo ZDOGetPositionMethod;
        internal static MethodInfo ZDOGetPrefabMethod;
        internal static MethodInfo ZDOGetOwnerMethod;
        internal static MethodInfo ZDOSetOwnerMethod;
        internal static MethodInfo ZDOPersistentGetter;
        internal static MethodInfo ZDOIDUserIDGetter;
        internal static MethodInfo ZDOIDIDGetter;
        internal static MethodInfo ZDOIDIsNoneMethod;
        internal static MethodInfo ZDOManForceSendZDOMethod;
        internal static MethodInfo ZDOManGetSessionIdMethod;
        internal static MethodInfo ZDOManGetZDOMethod;
        internal static MethodInfo ZDOManFindSectorObjectsMethod;
        internal static MethodInfo ZDOManCreateSyncListMethod;
        internal static MethodInfo ZDOManReleaseNearbyZdosMethod;
        internal static MethodInfo ZNetSceneCreateDestroyObjectsMethod;
        internal static MethodInfo ZNetSceneIsAreaReadyMethod;
        internal static MethodInfo ZNetSceneInActiveAreaMethod;
        internal static MethodInfo ZoneSystemStartMethod;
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
            ZNetSceneType = AccessTools.TypeByName("ZNetScene");
            ZoneSystemType = AccessTools.TypeByName("ZoneSystem");
            TeleportType = AccessTools.TypeByName("Teleport");
            DungeonGeneratorType = AccessTools.TypeByName("DungeonGenerator");

            ZDOManInstanceField = SilentField(ZDOManType, "instance") ?? SilentField(ZDOManType, "s_instance");
            ZDOManPeersField = SilentField(ZDOManType, "m_peers");
            ZDOManNextSendPeerField = SilentField(ZDOManType, "m_nextSendPeer");
            ZDOManSendTimerField = SilentField(ZDOManType, "m_sendTimer");
            ZDOManSessionIdField = SilentField(ZDOManType, "m_sessionID");
            ZDOObjectsBySectorField = SilentField(ZDOManType, "m_objectsBySector");
            ZDOManTempSectorObjectsField = SilentField(ZDOManType, "m_tempSectorObjects");
            ZDOManTempToSyncDistantField = SilentField(ZDOManType, "m_tempToSyncDistant");

            ZDOUidField = SilentField(ZDOType, "m_uid");

            ZNetSceneInstanceField = SilentField(ZNetSceneType, "s_instance");
            ZNetSceneNamedPrefabsField = SilentField(ZNetSceneType, "m_namedPrefabs");
            ZNetSceneTempCurrentObjectsField = SilentField(ZNetSceneType, "m_tempCurrentObjects");
            ZNetSceneTempCurrentDistantObjectsField = SilentField(ZNetSceneType, "m_tempCurrentDistantObjects");

            SendZDOsMethod = FindSendZdosMethod();
            ZDOGetVec3Method = AccessTools.Method(ZDOType, "GetVec3", new[] { typeof(int), typeof(UnityEngine.Vector3) });
            ZDOGetQuaternionMethod = AccessTools.Method(ZDOType, "GetQuaternion", new[] { typeof(int), typeof(UnityEngine.Quaternion) });
            ZDOGetPositionMethod = AccessTools.Method(ZDOType, "GetPosition", Type.EmptyTypes);
            ZDOGetPrefabMethod = AccessTools.Method(ZDOType, "GetPrefab", Type.EmptyTypes);
            ZDOGetOwnerMethod = AccessTools.Method(ZDOType, "GetOwner", Type.EmptyTypes);
            ZDOSetOwnerMethod = AccessTools.Method(ZDOType, "SetOwner", new[] { typeof(long) });
            ZDOPersistentGetter = AccessTools.PropertyGetter(ZDOType, "Persistent") ?? AccessTools.Method(ZDOType, "get_Persistent");
            ZDOIDUserIDGetter = AccessTools.PropertyGetter(ZDOIDType, "UserID") ?? AccessTools.Method(ZDOIDType, "get_UserID");
            ZDOIDIDGetter = AccessTools.PropertyGetter(ZDOIDType, "ID") ?? AccessTools.Method(ZDOIDType, "get_ID");
            ZDOIDIsNoneMethod = AccessTools.Method(ZDOIDType, "IsNone", Type.EmptyTypes);
            ZDOManForceSendZDOMethod = ZDOManType != null && ZDOIDType != null
                ? AccessTools.Method(ZDOManType, "ForceSendZDO", new[] { ZDOIDType })
                : null;
            ZDOManGetSessionIdMethod = AccessTools.Method(ZDOManType, "GetSessionID", Type.EmptyTypes);
            ZDOManGetZDOMethod = ZDOIDType == null ? null : AccessTools.Method(ZDOManType, "GetZDO", new[] { ZDOIDType });
            ZDOManFindSectorObjectsMethod = FindMethod(ZDOManType, "FindSectorObjects", 5);
            ZDOManCreateSyncListMethod = FindCreateSyncListMethod();
            ZDOManReleaseNearbyZdosMethod = AccessTools.Method(ZDOManType, "ReleaseNearbyZDOS", new[] { typeof(UnityEngine.Vector3), typeof(long) });
            ZNetSceneCreateDestroyObjectsMethod = AccessTools.Method(ZNetSceneType, "CreateDestroyObjects", Type.EmptyTypes);
            ZNetSceneIsAreaReadyMethod = AccessTools.Method(ZNetSceneType, "IsAreaReady", new[] { typeof(UnityEngine.Vector3) });
            ZNetSceneInActiveAreaMethod = FindInActiveAreaMethod();
            ZoneSystemStartMethod = AccessTools.Method(ZoneSystemType, "Start", Type.EmptyTypes);

            InitializeZdoExtraDataReflection();
        }

        private static MethodInfo FindCreateSyncListMethod()
        {
            if (ZDOManType == null || ZDOType == null) return null;
            Type peerType = ZDOManType.GetNestedType("ZDOPeer", BindingFlags.Public | BindingFlags.NonPublic);
            if (peerType == null) return null;
            Type listType = typeof(System.Collections.Generic.List<>).MakeGenericType(ZDOType);
            return AccessTools.Method(ZDOManType, "CreateSyncList", new[] { peerType, listType });
        }

        private static MethodInfo FindInActiveAreaMethod()
        {
            if (ZNetSceneType == null) return null;
            foreach (MethodInfo method in ZNetSceneType.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                ParameterInfo[] parameters = method.GetParameters();
                if (method.Name == "InActiveArea" && method.ReturnType == typeof(bool) &&
                    parameters.Length == 3 && parameters[0].ParameterType == parameters[1].ParameterType &&
                    parameters[2].ParameterType == typeof(int))
                    return method;
            }
            return null;
        }

        private static MethodInfo FindMethod(Type type, string name, int parameterCount)
        {
            if (type == null) return null;
            MethodInfo result = null;
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (method.Name != name || method.GetParameters().Length != parameterCount) continue;
                if (result != null) return null;
                result = method;
            }
            return result;
        }

        private static MethodInfo FindSendZdosMethod()
        {
            if (ZDOManType == null) return null;
            Type peerType = ZDOManType.GetNestedType("ZDOPeer", BindingFlags.Public | BindingFlags.NonPublic);
            if (peerType == null) return null;

            foreach (MethodInfo method in ZDOManType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                ParameterInfo[] parameters = method.GetParameters();
                if (method.Name == "SendZDOs" &&
                    method.ReturnType == typeof(bool) &&
                    parameters.Length == 2 &&
                    parameters[0].ParameterType == peerType &&
                    parameters[1].ParameterType == typeof(bool))
                    return method;
            }

            return null;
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

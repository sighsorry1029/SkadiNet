using System;
using System.Collections.Generic;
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
        internal static MethodInfo ZDOManForceSendZDOMethod;
        internal static MethodInfo ZDOManGetSessionIdMethod;
        internal static MethodInfo ZDOManGetZDOMethod;
        internal static MethodInfo ZDOManFindSectorObjectsMethod;
        internal static MethodInfo ZDOManCreateSyncListMethod;
        internal static MethodInfo ZDOManServerSortSendZdosMethod;
        internal static MethodInfo ZDOManAddForceSendZdosMethod;
        internal static MethodInfo ZDOManReleaseNearbyZdosMethod;
        internal static MethodInfo ZNetSceneCreateDestroyObjectsMethod;
        internal static MethodInfo ZNetSceneCreateObjectsMethod;
        internal static MethodInfo ZNetSceneRemoveObjectsMethod;
        internal static MethodInfo ZNetSceneIsAreaReadyMethod;
        internal static MethodInfo ZNetSceneInActiveAreaMethod;
        internal static MethodInfo ZdoListGetEnumeratorMethod;
        internal static MethodInfo ZoneSystemStartMethod;
        internal static MethodInfo ZDOExtraDataGetDataMethod;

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
            ZDOManForceSendZDOMethod = ZDOManType != null && ZDOIDType != null
                ? AccessTools.Method(ZDOManType, "ForceSendZDO", new[] { ZDOIDType })
                : null;
            ZDOManGetSessionIdMethod = AccessTools.Method(ZDOManType, "GetSessionID", Type.EmptyTypes);
            ZDOManGetZDOMethod = ZDOIDType == null ? null : AccessTools.Method(ZDOManType, "GetZDO", new[] { ZDOIDType });
            Type sectorType = AccessTools.TypeByName("Vector2s");
            Type simulationDistanceType = AccessTools.TypeByName("SimulationDistance");
            Type zdoListType = ZDOType == null ? null : typeof(List<>).MakeGenericType(ZDOType);
            ZDOManFindSectorObjectsMethod = sectorType == null || simulationDistanceType == null || zdoListType == null
                ? null
                : AccessTools.Method(ZDOManType, "FindSectorObjects", new[] { sectorType, simulationDistanceType, zdoListType, zdoListType });
            ZDOManCreateSyncListMethod = FindCreateSyncListMethod();
            Type peerType = ZDOManType?.GetNestedType("ZDOPeer", BindingFlags.Public | BindingFlags.NonPublic);
            ZDOManServerSortSendZdosMethod = peerType == null || zdoListType == null
                ? null
                : AccessTools.Method(ZDOManType, "ServerSortSendZDOS", new[] { zdoListType, typeof(UnityEngine.Vector3), peerType });
            ZDOManAddForceSendZdosMethod = peerType == null || zdoListType == null
                ? null
                : AccessTools.Method(ZDOManType, "AddForceSendZdos", new[] { peerType, zdoListType });
            ZDOManReleaseNearbyZdosMethod = AccessTools.Method(ZDOManType, "ReleaseNearbyZDOS", new[] { typeof(UnityEngine.Vector3), typeof(long) });
            ZNetSceneCreateDestroyObjectsMethod = AccessTools.Method(ZNetSceneType, "CreateDestroyObjects", Type.EmptyTypes);
            ZNetSceneCreateObjectsMethod = zdoListType == null
                ? null
                : AccessTools.Method(ZNetSceneType, "CreateObjects", new[] { zdoListType, zdoListType });
            ZNetSceneRemoveObjectsMethod = zdoListType == null
                ? null
                : AccessTools.Method(ZNetSceneType, "RemoveObjects", new[] { zdoListType, zdoListType });
            ZNetSceneIsAreaReadyMethod = AccessTools.Method(ZNetSceneType, "IsAreaReady", new[] { typeof(UnityEngine.Vector3) });
            ZNetSceneInActiveAreaMethod = sectorType == null ? null
                : AccessTools.Method(ZNetSceneType, "InActiveArea", new[] { typeof(UnityEngine.Vector3), sectorType });
            ZdoListGetEnumeratorMethod = zdoListType == null
                ? null
                : AccessTools.Method(zdoListType, "GetEnumerator", Type.EmptyTypes);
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
            ZDOExtraDataGetDataMethod = null;
            Type connectionType = AccessTools.TypeByName("ZDOConnection");
            if (ZDOExtraDataType == null || ZDOIDType == null || connectionType == null) return;

            MethodInfo method = ZDOExtraDataType.GetMethod("GetData", BindingFlags.Public | BindingFlags.Static,
                null, new[]
                {
                    ZDOIDType,
                    typeof(List<KeyValuePair<int, float>>).MakeByRefType(),
                    typeof(List<KeyValuePair<int, UnityEngine.Vector3>>).MakeByRefType(),
                    typeof(List<KeyValuePair<int, UnityEngine.Quaternion>>).MakeByRefType(),
                    typeof(List<KeyValuePair<int, int>>).MakeByRefType(),
                    typeof(List<KeyValuePair<int, long>>).MakeByRefType(),
                    typeof(List<KeyValuePair<int, string>>).MakeByRefType(),
                    typeof(List<KeyValuePair<int, byte[]>>).MakeByRefType(),
                    connectionType.MakeByRefType()
                }, null);
            if (method == null || method.ReturnType != typeof(void)) return;
            ParameterInfo[] parameters = method.GetParameters();
            for (int i = 1; i < parameters.Length; i++)
                if (!parameters[i].IsOut) return;
            ZDOExtraDataGetDataMethod = method;
        }
    }
}

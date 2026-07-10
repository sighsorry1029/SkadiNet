using System;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    internal static partial class ReflectionCache
    {
        internal static Type ZRoutedRpcType;
        internal static Type RoutedRPCDataType;

        internal static FieldInfo RoutedRpcDataTargetPeerIdField;
        internal static FieldInfo RoutedRpcDataTargetZdoField;
        internal static FieldInfo RoutedRpcDataMethodHashField;

        internal static MethodInfo RoutedRpcDataDeserializeMethod;
        internal static MethodInfo ZRoutedRpcRouteRPCMethod;

        private static void InitializeRpcReflection()
        {
            ZRoutedRpcType = AccessTools.TypeByName("ZRoutedRpc");
            RoutedRPCDataType = AccessTools.TypeByName("ZRoutedRpc+RoutedRPCData") ?? AccessTools.TypeByName("RoutedRPCData");

            RoutedRpcDataTargetPeerIdField = SilentField(RoutedRPCDataType, "m_targetPeerID");
            RoutedRpcDataTargetZdoField = SilentField(RoutedRPCDataType, "m_targetZDO");
            RoutedRpcDataMethodHashField = SilentField(RoutedRPCDataType, "m_methodHash");

            RoutedRpcDataDeserializeMethod = AccessTools.Method(RoutedRPCDataType, "Deserialize");
            ZRoutedRpcRouteRPCMethod = AccessTools.Method(ZRoutedRpcType, "RouteRPC", new[] { RoutedRPCDataType }) ?? AccessTools.Method(ZRoutedRpcType, "RouteRPC");
        }
    }
}

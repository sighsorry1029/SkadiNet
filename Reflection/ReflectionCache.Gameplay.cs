using System;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    internal static partial class ReflectionCache
    {
        internal static Type ZNetViewType;
        internal static Type PlayerType;

        internal static FieldInfo ZNetViewZdoField;
        internal static FieldInfo PlayerLocalPlayerField;

        internal static MethodInfo ZNetViewGetZDOMethod;

        private static void InitializeGameplayReflection()
        {
            ZNetViewType = AccessTools.TypeByName("ZNetView");
            PlayerType = AccessTools.TypeByName("Player");

            ZNetViewZdoField = SilentField(ZNetViewType, "m_zdo");
            PlayerLocalPlayerField = SilentField(PlayerType, "m_localPlayer");
            ZNetViewGetZDOMethod = AccessTools.Method(ZNetViewType, "GetZDO");
        }
    }
}

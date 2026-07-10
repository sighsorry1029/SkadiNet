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
        internal static FieldInfo CharacterNViewField;
        internal static FieldInfo MonsterAINViewField;

        internal static MethodInfo PlayerGetPlayerIDMethod;
        internal static MethodInfo ZNetViewGetZDOMethod;

        private static void InitializeGameplayReflection()
        {
            ZNetViewType = AccessTools.TypeByName("ZNetView");
            PlayerType = AccessTools.TypeByName("Player");

            CharacterNViewField = FieldByQualifiedName("Character:m_nview");
            MonsterAINViewField = FieldByQualifiedName("MonsterAI:m_nview");
            ZNetViewZdoField = SilentField(ZNetViewType, "m_zdo");
            PlayerGetPlayerIDMethod = AccessTools.Method(PlayerType, "GetPlayerID");
            ZNetViewGetZDOMethod = AccessTools.Method(ZNetViewType, "GetZDO");
        }
    }
}

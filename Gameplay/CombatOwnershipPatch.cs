using System;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    [HarmonyPatch]
    internal static class MonsterAISetTargetOwnershipPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            var monsterAI = AccessTools.TypeByName("MonsterAI");
            var character = AccessTools.TypeByName("Character");
            return monsterAI == null || character == null
                ? null
                : AccessTools.Method(monsterAI, "SetTarget", new[] { character });
        }

        private static void Postfix(object __instance, object[] __args)
        {
            if (__args == null || __args.Length == 0) return;
            ClientStutterGuard.MarkCombatWindow();
            OwnershipManager.TryTransferCombatOwnership(__instance, __args[0]);
        }
    }
}

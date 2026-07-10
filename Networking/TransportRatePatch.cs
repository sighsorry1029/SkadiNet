using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace SkadiNet
{
    [HarmonyPatch]
    internal static class ZSteamSocketRegisterGlobalCallbacksRatePatch
    {
        private const int VanillaSteamSendRateBytes = 153600;

        private static MethodBase TargetMethod()
        {
            return AccessTools.Method("ZSteamSocket:RegisterGlobalCallbacks");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            int matches = 0;
            foreach (CodeInstruction code in codes)
            {
                if (code.opcode == OpCodes.Ldc_I4 && code.operand is int i && i == VanillaSteamSendRateBytes)
                    matches++;
            }

            if (matches != 1)
            {
                Plugin.Log?.LogWarning($"Skipped Steam send-rate transpiler: expected one {VanillaSteamSendRateBytes} constant, found {matches}.");
                return codes;
            }

            for (int index = 0; index < codes.Count; index++)
            {
                CodeInstruction code = codes[index];
                if (code.opcode == OpCodes.Ldc_I4 && code.operand is int i && i == VanillaSteamSendRateBytes)
                    codes[index] = Replacement(code);
            }

            return codes;
        }

        private static CodeInstruction Replacement(CodeInstruction original)
        {
            // Intentional SkadiNet default: keep the Steam socket ceiling open while the mod is enabled.
            var replacement = new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(ZSteamSocketRegisterGlobalCallbacksRatePatch), nameof(SteamSendRateBytes)));
            replacement.labels.AddRange(original.labels);
            replacement.blocks.AddRange(original.blocks);
            return replacement;
        }

        public static int SteamSendRateBytes
        {
            get
            {
                if (!ModConfig.Enabled.Value)
                    return VanillaSteamSendRateBytes;
                // This is not a tuning slider. SkadiNet treats the higher ceiling as part of its baseline network profile.
                return EffectiveConfig.SteamSendRateBytes;
            }
        }
    }
}

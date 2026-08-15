using System;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    [HarmonyPatch]
    internal static class ZSteamSocketSendCompressionPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return ReflectionCache.ZSteamSocketSendMethod != null;
        }

        private static MethodBase TargetMethod()
        {
            return ReflectionCache.ZSteamSocketSendMethod;
        }

        private static void Prefix(object __instance, ref object __0)
        {
            if (!EffectiveConfig.CompressionEnabled)
                return;
            if (__instance == null || __0 == null)
                return;
            if (!FeatureNegotiation.IsCompressionActiveForSocket(__instance))
                return;

            try
            {
                if (ZPackageTools.TryBuildCompressedPackage(__0, out object compressed))
                    __0 = compressed;
            }
            catch (Exception)
            {
                FeatureNegotiation.RecordCompressionFailure(__instance);
            }
        }
    }

    [HarmonyPatch]
    internal static class ZSteamSocketRecvCompressionPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return ReflectionCache.ZSteamSocketRecvMethod != null;
        }

        private static MethodBase TargetMethod()
        {
            return ReflectionCache.ZSteamSocketRecvMethod;
        }

        private static void Postfix(object __instance, ref object __result)
        {
            if (__result == null)
                return;
            if (!FeatureNegotiation.CanDecodeCompressionFromSocket(__instance))
                return;

            try
            {
                if (ZPackageTools.TryDecompressPackage(__result, out object raw))
                    __result = raw;
            }
            catch (Exception)
            {
                FeatureNegotiation.RecordCompressionFailure(__instance);
                __result = null;
            }
        }
    }
}

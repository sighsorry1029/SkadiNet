using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace SkadiNet
{
    [HarmonyPatch]
    internal static class ZDOManSendSchedulerPatch
    {
        private static bool _schedulerFailureLogged;

        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type zdoMan = ReflectionCache.ZDOManType ?? AccessTools.TypeByName("ZDOMan");
            return zdoMan == null ? null : AccessTools.Method(zdoMan, "SendZDOToPeers2", new[] { typeof(float) });
        }

        private static bool Prefix(object __instance, float __0)
        {
            if (!EffectiveConfig.SchedulerEnabled) return true;
            if (!NetReflection.IsServer()) return true;

            MethodInfo sendZdos = ReflectionCache.SendZDOsMethod;
            FieldInfo peersField = ReflectionCache.ZDOManPeersField;
            FieldInfo timerField = ReflectionCache.ZDOManSendTimerField;
            FieldInfo cursorField = ReflectionCache.ZDOManNextSendPeerField;
            if (__instance == null ||
                sendZdos == null ||
                peersField == null ||
                timerField?.FieldType != typeof(float) ||
                cursorField?.FieldType != typeof(int))
                return true;

            try
            {
                IList peers = peersField.GetValue(__instance) as IList;
                if (peers == null || peers.Count == 0) return true;

                float timer = (float)timerField.GetValue(__instance);
                int next = (int)cursorField.GetValue(__instance);

                timer += __0;
                float interval = EffectiveConfig.SendInterval;
                if (timer < interval)
                {
                    timerField.SetValue(__instance, timer);
                    return false;
                }

                timerField.SetValue(__instance, 0f);
                int nextCursor = SendToPeerBatch(__instance, sendZdos, peers, next);
                cursorField.SetValue(__instance, nextCursor);
                return false;
            }
            catch (Exception ex)
            {
                if (!_schedulerFailureLogged)
                {
                    _schedulerFailureLogged = true;
                    Plugin.Log.LogWarning($"Adaptive scheduler failed; falling back to vanilla for this tick: {ex.Message}");
                }
                return true;
            }
        }

        private static int SendToPeerBatch(object zdoMan, MethodInfo sendZdos, IList peers, int next)
        {
            if (next < 0 || next >= peers.Count) next = 0;

            int batch = ComputePeerBatchSize(peers.Count);
            int attempted = 0;

            while (attempted < batch && attempted < peers.Count)
            {
                if (next >= peers.Count) next = 0;
                object peer = peers[next];
                next++;
                attempted++;

                sendZdos.Invoke(zdoMan, new[] { peer, (object)false });
            }

            return peers.Count == 0 ? 0 : next % peers.Count;
        }

        private static int ComputePeerBatchSize(int peerCount)
        {
            int baseBatch = Math.Max(1, EffectiveConfig.BasePeersPerTick);
            int maxBatch = Math.Max(baseBatch, EffectiveConfig.MaxPeersPerTick);
            if (peerCount <= baseBatch) return peerCount;
            int scaled = baseBatch + Math.Max(0, peerCount - 4) / 4;
            return Math.Max(1, Math.Min(peerCount, Math.Min(maxBatch, scaled)));
        }

    }

    [HarmonyPatch]
    internal static class ZDOManSendZDOsQueueLimitTranspiler
    {
        internal static int ZdoQueueLimit => !EffectiveConfig.SchedulerEnabled
            ? 10240
            : Math.Max(4096, EffectiveConfig.ZdoQueueLimitBytes);

        internal static int ZdoQueueMinPackage => !EffectiveConfig.SchedulerEnabled
            ? 2048
            : Math.Max(512, EffectiveConfig.ZdoQueueMinPackageBytes);

        [HarmonyPrepare]
        private static bool Prepare()
        {
            return ReflectionCache.SendZDOsMethod != null;
        }

        private static MethodBase TargetMethod()
        {
            return ReflectionCache.SendZDOsMethod;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            int limitMatches = CountIntConstant(codes, 10240);
            int minPackageMatches = CountIntConstant(codes, 2048);

            if (limitMatches != 2 || minPackageMatches != 1)
            {
                Plugin.Log?.LogWarning($"Skipped SendZDOs queue-limit transpiler: expected two 10240 and one 2048 constant, found {limitMatches} and {minPackageMatches}.");
                return codes;
            }

            for (int index = 0; index < codes.Count; index++)
            {
                CodeInstruction code = codes[index];
                if (code.opcode == OpCodes.Ldc_I4 && code.operand is int i && i == 10240)
                {
                    codes[index] = Replacement(code, nameof(ZdoQueueLimit));
                }
                else if (code.opcode == OpCodes.Ldc_I4 && code.operand is int minPackage && minPackage == 2048)
                {
                    codes[index] = Replacement(code, nameof(ZdoQueueMinPackage));
                }
            }

            return codes;
        }

        private static int CountIntConstant(IEnumerable<CodeInstruction> codes, int value)
        {
            int count = 0;
            foreach (CodeInstruction code in codes)
            {
                if (code.opcode == OpCodes.Ldc_I4 && code.operand is int i && i == value)
                    count++;
            }
            return count;
        }

        private static CodeInstruction Replacement(CodeInstruction original, string propertyName)
        {
            var replacement = new CodeInstruction(
                OpCodes.Call,
                AccessTools.PropertyGetter(typeof(ZDOManSendZDOsQueueLimitTranspiler), propertyName));
            replacement.labels.AddRange(original.labels);
            replacement.blocks.AddRange(original.blocks);
            return replacement;
        }

    }
}

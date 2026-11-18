using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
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
            if (!EffectiveConfig.SchedulerEnabled)
            {
                SchedulerDiagnostics.Reset();
                return true;
            }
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

            bool batchStarted = false;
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
                batchStarted = true;
                SendToPeerBatch(__instance, sendZdos, peers, next, cursorField);
                return false;
            }
            catch (Exception ex)
            {
                if (!_schedulerFailureLogged)
                {
                    _schedulerFailureLogged = true;
                    Plugin.Log.LogWarning($"Scheduler failed; completed attempts keep their cursor and remaining peers resume on a later tick: {ex.Message}");
                }
                // Running vanilla after a partially completed batch could repeat sends.
                return !batchStarted;
            }
        }

        private static void SendToPeerBatch(object zdoMan, MethodInfo sendZdos, IList peers, int next, FieldInfo cursorField)
        {
            if (next < 0 || next >= peers.Count) next = 0;

            int batch = ComputePeerBatchSize(peers.Count);
            int attempted = 0;
            double budgetMs = EffectiveConfig.SchedulerFrameBudgetMs;
            long started = Stopwatch.GetTimestamp();
            bool diagnostics = ModConfig.SchedulerDiagnostics?.Value == true;
            SchedulerDiagnostics.BeginBatch(peers, started);
            bool budgetStopped = false;
            RawCandidateCache.BeginBatch(zdoMan, peers, next, Math.Min(batch, peers.Count));
            try
            {
                while (attempted < batch && attempted < peers.Count)
                {
                    if (attempted > 0 && budgetMs > 0 && SchedulerDiagnostics.ElapsedMs(started, Stopwatch.GetTimestamp()) >= budgetMs)
                    {
                        budgetStopped = true;
                        break;
                    }
                    if (next >= peers.Count) next = 0;
                    object peer = peers[next];
                    next++;
                    attempted++;
                    cursorField.SetValue(zdoMan, next % peers.Count);
                    // Include diagnostic/common-observation work in the reported attempt cost.
                    long sendStarted = diagnostics ? Stopwatch.GetTimestamp() : 0;
                    if (diagnostics) SchedulerDiagnostics.BeforeSend(peer);
                    bool sent = false;
                    bool completed = false;
                    try
                    {
                        sent = sendZdos.Invoke(zdoMan, new[] { peer, (object)false }) is bool result && result;
                        completed = true;
                    }
                    finally
                    {
                        if (diagnostics)
                            SchedulerDiagnostics.AfterSend(peer, sendStarted, Stopwatch.GetTimestamp(), sent, completed);
                    }
                }
            }
            finally
            {
                RawCandidateCache.EndBatch();
                if (diagnostics) SchedulerDiagnostics.EndBatch(peers.Count, attempted, batch, budgetStopped, started, Stopwatch.GetTimestamp());
            }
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
            MethodInfo method = ReflectionCache.SendZDOsMethod;
            ParameterInfo[] args = method?.GetParameters();
            return method != null && !method.IsStatic && method.ReturnType == typeof(bool) &&
                   method.DeclaringType == ReflectionCache.ZDOManType && args.Length == 2 &&
                   args[0].ParameterType == method.DeclaringType.GetNestedType("ZDOPeer", BindingFlags.Public | BindingFlags.NonPublic) &&
                   args[1].ParameterType == typeof(bool);
        }

        private static MethodBase TargetMethod()
        {
            return ReflectionCache.SendZDOsMethod;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var codes = new List<CodeInstruction>(instructions);
            SchedulerDiagnostics.QueueHooksAvailable = false;
            int limitMatches = CountIntConstant(codes, 10240);
            int minPackageMatches = CountIntConstant(codes, 2048);

            if (generator == null || !Prepare() || limitMatches != 2 || minPackageMatches != 1 || !HasQueueGuard(codes))
            {
                Plugin.Log?.LogWarning("Skipped SendZDOs queue limit: the queue/flush/package-budget contract did not match. Original queue handling remains active.");
                return codes;
            }

            // Select the bounded window once per invocation so both guards use the same
            // value. Current queue subtraction and flush/early-return behavior remain original.
            LocalBuilder window = generator.DeclareLocal(typeof(int));
            for (int index = 0; index < codes.Count; index++) codes[index] = new CodeInstruction(codes[index]);
            var original = codes.FindAll(code => code.opcode != OpCodes.Nop);
            CodeInstruction queueRead = original[3], queueReturn = original[11], minimumReturn = original[20];
            for (int index = 0; index < codes.Count; index++)
            {
                CodeInstruction code = codes[index];
                if (code.opcode == OpCodes.Ldc_I4 && code.operand is int i && i == 10240)
                {
                    var replacement = new CodeInstruction(OpCodes.Ldloc, window);
                    replacement.labels.AddRange(code.labels);
                    replacement.blocks.AddRange(code.blocks);
                    codes[index] = replacement;
                }
                else if (code.opcode == OpCodes.Ldc_I4 && code.operand is int minPackage && minPackage == 2048)
                {
                    codes[index] = Replacement(code, nameof(ZdoQueueMinPackage));
                }
            }

            // Observe the exact admission value without polling the socket a second time.
            codes.InsertRange(codes.IndexOf(queueRead) + 1, new[]
            {
                new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SchedulerDiagnostics), nameof(SchedulerDiagnostics.ObserveQueue)))
            });
            AddOutcome(codes, queueReturn, "queue-full");
            AddOutcome(codes, minimumReturn, "min-budget");
            var first = new CodeInstruction(OpCodes.Ldarg_1);
            first.labels.AddRange(codes[0].labels);
            first.blocks.AddRange(codes[0].blocks);
            codes[0].labels.Clear();
            codes[0].blocks.Clear();
            codes.InsertRange(0, new[]
            {
                first, new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(AdaptiveSendWindow), nameof(AdaptiveSendWindow.ForPeer))),
                new CodeInstruction(OpCodes.Stloc, window)
            });
            SchedulerDiagnostics.QueueHooksAvailable = true;
            return codes;
        }

        private static void AddOutcome(List<CodeInstruction> codes, CodeInstruction before, string reason)
        {
            var first = new CodeInstruction(OpCodes.Ldstr, reason);
            first.labels.AddRange(before.labels);
            first.blocks.AddRange(before.blocks);
            before.labels.Clear(); before.blocks.Clear();
            codes.InsertRange(codes.IndexOf(before), new[]
            {
                first, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SchedulerDiagnostics), nameof(SchedulerDiagnostics.RecordOutcome)))
            });
        }

        private static bool HasQueueGuard(List<CodeInstruction> instructions)
        {
            var c = instructions.FindAll(code => code.opcode != OpCodes.Nop);
            if (c.Count < 22) return false;
            Type peerType = ReflectionCache.SendZDOsMethod.GetParameters()[0].ParameterType;
            FieldInfo peer = AccessTools.Field(peerType, "m_peer");
            FieldInfo socket = peer == null ? null : AccessTools.Field(peer.FieldType, "m_socket");
            MethodInfo queue = socket == null ? null : AccessTools.Method(socket.FieldType, "GetSendQueueSize", Type.EmptyTypes);
            if (peer == null || socket == null || queue?.ReturnType != typeof(int)) return false;
            int queueLocal = LocalIndex(c[4], false), budgetLocal = LocalIndex(c[15], false);
            return c[0].opcode == OpCodes.Ldarg_1 && c[1].opcode == OpCodes.Ldfld && Equals(c[1].operand, peer) &&
                   c[2].opcode == OpCodes.Ldfld && Equals(c[2].operand, socket) &&
                   c[3].opcode == OpCodes.Callvirt && Equals(c[3].operand, queue) && queueLocal >= 0 &&
                   c[5].opcode == OpCodes.Ldarg_2 && BranchesTo(c[6], c[12], OpCodes.Brtrue, OpCodes.Brtrue_S) &&
                   LocalIndex(c[7], true) == queueLocal && c[8].LoadsConstant(10240) &&
                   BranchesTo(c[9], c[12], OpCodes.Ble, OpCodes.Ble_S) && c[10].LoadsConstant(0) && c[11].opcode == OpCodes.Ret &&
                   c[12].LoadsConstant(10240) && LocalIndex(c[13], true) == queueLocal && c[14].opcode == OpCodes.Sub &&
                   budgetLocal >= 0 && budgetLocal != queueLocal && LocalIndex(c[16], true) == budgetLocal && c[17].LoadsConstant(2048) &&
                   BranchesTo(c[18], c[21], OpCodes.Bge, OpCodes.Bge_S) && c[19].LoadsConstant(0) && c[20].opcode == OpCodes.Ret;
        }

        private static bool BranchesTo(CodeInstruction branch, CodeInstruction target, OpCode longForm, OpCode shortForm)
        {
            return (branch.opcode == longForm || branch.opcode == shortForm) && branch.operand is Label label && target.labels.Contains(label);
        }

        private static int LocalIndex(CodeInstruction code, bool load)
        {
            OpCode op = code.opcode;
            if (op == (load ? OpCodes.Ldloc_0 : OpCodes.Stloc_0)) return 0;
            if (op == (load ? OpCodes.Ldloc_1 : OpCodes.Stloc_1)) return 1;
            if (op == (load ? OpCodes.Ldloc_2 : OpCodes.Stloc_2)) return 2;
            if (op == (load ? OpCodes.Ldloc_3 : OpCodes.Stloc_3)) return 3;
            if (op != (load ? OpCodes.Ldloc : OpCodes.Stloc) && op != (load ? OpCodes.Ldloc_S : OpCodes.Stloc_S)) return -1;
            if (code.operand is LocalBuilder local) return local.LocalIndex;
            if (code.operand is int i) return i;
            if (code.operand is byte b) return b;
            if (code.operand is short s) return s;
            return -1;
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

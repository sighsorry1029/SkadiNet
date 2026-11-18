using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace SkadiNet
{
    // These hooks observe the existing sender. They never replace candidate selection,
    // queue admission, ownership/revision changes, package contents, or RPC routing.
    [HarmonyPatch]
    internal static class SchedulerSendDiagnosticsPatch
    {
        [ThreadStatic] private static int _candidateCount;
        [ThreadStatic] private static int _sentBefore;
        private static Func<object, int> _packageSize;

        private static MethodBase TargetMethod() => ReflectionCache.SendZDOsMethod;

        private static bool Prepare()
        {
            MethodInfo target = ReflectionCache.SendZDOsMethod;
            ParameterInfo[] args = target?.GetParameters();
            return target != null && !target.IsStatic && target.ReturnType == typeof(bool) &&
                   target.DeclaringType == ReflectionCache.ZDOManType && args.Length == 2 &&
                   args[1].ParameterType == typeof(bool) && ReflectionCache.ZDOManCreateSyncListMethod != null;
        }

        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            SchedulerDiagnostics.SendDetailHooksAvailable = false;
            try
            {
                if (!Prepare()) return Skip(original, "target signature changed");
                var nonNops = original.FindAll(c => c.opcode != OpCodes.Nop);
                Type manager = ReflectionCache.ZDOManType;
                Type package = ReflectionCache.ZPackageType;
                FieldInfo candidates = AccessTools.Field(manager, "m_tempToSync");
                FieldInfo sent = AccessTools.Field(manager, "m_zdosSent");
                FieldInfo invalid = AccessTools.Field(ReflectionCache.SendZDOsMethod.GetParameters()[0].ParameterType, "m_invalidSector");
                MethodInfo count = candidates == null ? null : AccessTools.PropertyGetter(candidates.FieldType, "Count");
                MethodInfo invalidCount = invalid == null ? null : AccessTools.PropertyGetter(invalid.FieldType, "Count");
                MethodInfo size = package == null ? null : AccessTools.Method(package, "Size", Type.EmptyTypes);
                ConstructorInfo ctor = package?.GetConstructor(Type.EmptyTypes);
                MethodInfo rpc = ReflectionCache.ZRpcInvokeMethod;
                int create = SchedulerDiagnosticIl.UniqueCall(nonNops, ReflectionCache.ZDOManCreateSyncListMethod);
                int rpcCall = SchedulerDiagnosticIl.UniqueCall(nonNops, rpc);
                if (candidates == null || !typeof(IList).IsAssignableFrom(candidates.FieldType) || sent?.FieldType != typeof(int) ||
                    invalid == null || count?.ReturnType != typeof(int) || invalidCount?.ReturnType != typeof(int) ||
                    size?.ReturnType != typeof(int) || size.IsStatic || ctor == null || create < 0 || create + 12 >= nonNops.Count || rpcCall < 8)
                    return Skip(original, "candidate/package members changed");

                // The third early return must still mean no candidates AND no invalid sectors.
                int packageStart = create + 11;
                int packageLocal = SchedulerDiagnosticIl.LocalIndex(nonNops[create + 12], false);
                if (nonNops[create + 1].opcode != OpCodes.Ldarg_0 || !nonNops[create + 2].LoadsField(candidates) ||
                    !nonNops[create + 3].Calls(count) || !SchedulerDiagnosticIl.BranchesTo(nonNops[create + 4], nonNops[packageStart], OpCodes.Brtrue, OpCodes.Brtrue_S) ||
                    nonNops[create + 5].opcode != OpCodes.Ldarg_1 || !nonNops[create + 6].LoadsField(invalid) ||
                    !nonNops[create + 7].Calls(invalidCount) || !SchedulerDiagnosticIl.BranchesTo(nonNops[create + 8], nonNops[packageStart], OpCodes.Brtrue, OpCodes.Brtrue_S) ||
                    !nonNops[create + 9].LoadsConstant(0) || nonNops[create + 10].opcode != OpCodes.Ret ||
                    nonNops[packageStart].opcode != OpCodes.Newobj || !Equals(nonNops[packageStart].operand, ctor) || packageLocal < 0)
                    return Skip(original, "no-change guard changed");

                // Count completed serialization using the game's existing counter delta.
                // No diagnostic method or timestamp is added inside the per-ZDO loop.
                int sentStore = -1;
                for (int i = 0; i < nonNops.Count; i++)
                {
                    if (nonNops[i].opcode != OpCodes.Stfld || !Equals(nonNops[i].operand, sent)) continue;
                    if (sentStore >= 0) return Skip(original, "ambiguous sent counter");
                    sentStore = i;
                }
                if (sentStore < packageStart + 6 || nonNops[sentStore - 5].opcode != OpCodes.Ldarg_0 ||
                    nonNops[sentStore - 4].opcode != OpCodes.Ldarg_0 || !nonNops[sentStore - 3].LoadsField(sent) ||
                    !nonNops[sentStore - 2].LoadsConstant(1) || nonNops[sentStore - 1].opcode != OpCodes.Add)
                    return Skip(original, "serialized counter update changed");

                Type zdo = candidates.FieldType.IsGenericType ? candidates.FieldType.GetGenericArguments()[0] : null;
                MethodInfo serialize = zdo == null ? null : AccessTools.Method(zdo, "Serialize", new[] { package });
                MethodInfo nestedWrite = AccessTools.Method(package, "Write", new[] { package });
                int serialized = SchedulerDiagnosticIl.UniqueCall(nonNops, serialize);
                int written = SchedulerDiagnosticIl.UniqueCall(nonNops, nestedWrite);
                if (serialize?.ReturnType != typeof(void) || serialized <= packageStart || serialized >= sentStore ||
                    written != serialized + 3 || written >= sentStore ||
                    SchedulerDiagnosticIl.LocalIndex(nonNops[serialized + 1], true) != packageLocal ||
                    SchedulerDiagnosticIl.LocalIndex(nonNops[serialized - 1], true) < 0 ||
                    SchedulerDiagnosticIl.LocalIndex(nonNops[serialized - 1], true) != SchedulerDiagnosticIl.LocalIndex(nonNops[serialized + 2], true))
                    return Skip(original, "serialization/package/counter sequence changed");

                int sentinel = -1;
                for (int i = sentStore + 1; i + 2 < rpcCall; i++)
                {
                    if (!(nonNops[i + 1].operand is FieldInfo field) || nonNops[i + 1].opcode != OpCodes.Ldsfld ||
                        field.Name != "None" || field.DeclaringType?.Name != "ZDOID") continue;
                    MethodInfo write = AccessTools.Method(package, "Write", new[] { field.FieldType });
                    if (SchedulerDiagnosticIl.LocalIndex(nonNops[i], true) != packageLocal || write == null || !nonNops[i + 2].Calls(write) || sentinel >= 0)
                        return Skip(original, "package sentinel changed");
                    sentinel = i + 2;
                }
                if (sentinel < 0 || rpcCall <= sentinel || nonNops[rpcCall - 7].opcode != OpCodes.Ldstr ||
                    !Equals(nonNops[rpcCall - 7].operand, "ZDOData") || !nonNops[rpcCall - 6].LoadsConstant(1) ||
                    nonNops[rpcCall - 5].opcode != OpCodes.Newarr || !Equals(nonNops[rpcCall - 5].operand, typeof(object)) ||
                    nonNops[rpcCall - 4].opcode != OpCodes.Dup || !nonNops[rpcCall - 3].LoadsConstant(0) ||
                    SchedulerDiagnosticIl.LocalIndex(nonNops[rpcCall - 2], true) != packageLocal || nonNops[rpcCall - 1].opcode != OpCodes.Stelem_Ref)
                    return Skip(original, "final package/RPC handoff changed");

                var reader = ReflectionDelegateFactory.Int32InstanceMethod(size);
                if (reader == null) return Skip(original, "package size accessor unavailable");

                var before = new Dictionary<CodeInstruction, CodeInstruction[]>();
                var after = new Dictionary<CodeInstruction, CodeInstruction[]>();
                before.Add(nonNops[create], SchedulerDiagnosticIl.Phase(true, 0));
                after.Add(nonNops[create], new[]
                {
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, candidates),
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, sent),
                    new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SchedulerSendDiagnosticsPatch), nameof(CandidatesBuilt)))
                });
                before.Add(nonNops[create + 9], new[]
                {
                    new CodeInstruction(OpCodes.Ldstr, "no-changes"),
                    new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SchedulerDiagnostics), nameof(SchedulerDiagnostics.RecordOutcome)))
                });
                before.Add(nonNops[packageStart], SchedulerDiagnosticIl.Phase(true, 3));
                after.Add(nonNops[sentinel], new[]
                {
                    new CodeInstruction(OpCodes.Ldloc, packageLocal),
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, sent),
                    new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SchedulerSendDiagnosticsPatch), nameof(PackageComplete)))
                });
                before.Add(nonNops[rpcCall], SchedulerDiagnosticIl.Phase(true, 4));
                after.Add(nonNops[rpcCall], SchedulerDiagnosticIl.Phase(false, 4));
                List<CodeInstruction> result = SchedulerDiagnosticIl.Insert(original, before, after);
                _packageSize = reader;
                SchedulerDiagnostics.SendDetailHooksAvailable = true;
                return result;
            }
            catch (Exception ex) { return Skip(original, ex.Message); }
        }

        private static void CandidatesBuilt(IList candidates, int sent)
        {
            if (!SchedulerDiagnostics.Active) return;
            try
            {
                SchedulerDiagnostics.EndPhase(0);
                _candidateCount = candidates?.Count ?? 0;
                _sentBefore = sent;
                SchedulerDiagnostics.CandidateListBuilt(_candidateCount);
            }
            catch { /* A diagnostic failure must not stop world synchronization. */ }
        }

        private static void PackageComplete(object package, int sent)
        {
            if (!SchedulerDiagnostics.Active) return;
            try
            {
                SchedulerDiagnostics.EndPhase(3);
                int count = unchecked(sent - _sentBefore);
                if (count < 0 || count > _candidateCount || _packageSize == null) return;
                SchedulerDiagnostics.PackageBuilt(_packageSize(package), count, _candidateCount - count);
            }
            catch { /* No exception from instrumentation may escape into SendZDOs. */ }
        }

        private static IEnumerable<CodeInstruction> Skip(List<CodeInstruction> original, string reason)
        {
            Plugin.Log?.LogWarning($"Skipped detailed SendZDOs instrumentation: {reason}. Original sender remains active.");
            return original;
        }
    }

    [HarmonyPatch]
    internal static class SchedulerCandidateDiagnosticsPatch
    {
        private static MethodBase TargetMethod() => ReflectionCache.ZDOManCreateSyncListMethod;
        private static bool Prepare() => TargetMethod() != null;

        // The normal-priority dungeon patch inserts its filter after FindSectorObjects.
        // Running last puts the end marker immediately after the original call, so the
        // filter/priority work remains in candidateTotal - gather - sort, not raw gathering.
        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            SchedulerDiagnostics.CandidateHooksAvailable = false;
            try
            {
                MethodInfo gatherMethod = ReflectionCache.ZDOManFindSectorObjectsMethod;
                MethodInfo sortMethod = ReflectionCache.ZDOManServerSortSendZdosMethod;
                int gather = SchedulerDiagnosticIl.UniqueCall(original, gatherMethod);
                int sort = SchedulerDiagnosticIl.UniqueCall(original, sortMethod);
                if (gather < 0 || sort <= gather || gatherMethod.ReturnType != typeof(void) || sortMethod.ReturnType != typeof(void) ||
                    gatherMethod.DeclaringType != ReflectionCache.ZDOManType || sortMethod.DeclaringType != ReflectionCache.ZDOManType ||
                    gatherMethod.IsStatic || sortMethod.IsStatic)
                    return Skip(original, "gather/sort anchors changed");
                var before = new Dictionary<CodeInstruction, CodeInstruction[]>
                {
                    { original[gather], SchedulerDiagnosticIl.Phase(true, 1) },
                    { original[sort], SchedulerDiagnosticIl.Phase(true, 2) }
                };
                var after = new Dictionary<CodeInstruction, CodeInstruction[]>
                {
                    { original[gather], SchedulerDiagnosticIl.Phase(false, 1) },
                    { original[sort], SchedulerDiagnosticIl.Phase(false, 2) }
                };
                List<CodeInstruction> result = SchedulerDiagnosticIl.Insert(original, before, after);
                SchedulerDiagnostics.CandidateHooksAvailable = true;
                return result;
            }
            catch (Exception ex) { return Skip(original, ex.Message); }
        }

        private static IEnumerable<CodeInstruction> Skip(List<CodeInstruction> original, string reason)
        {
            Plugin.Log?.LogWarning($"Skipped detailed candidate instrumentation: {reason}. Original candidate selection remains active.");
            return original;
        }
    }

    internal static class SchedulerDiagnosticIl
    {
        internal static int UniqueCall(List<CodeInstruction> codes, MethodInfo method)
        {
            if (method == null) return -1;
            int result = -1;
            for (int i = 0; i < codes.Count; i++)
                if (codes[i].Calls(method))
                {
                    if (result >= 0) return -1;
                    result = i;
                }
            return result;
        }

        internal static CodeInstruction[] Phase(bool begin, int phase) => new[]
        {
            new CodeInstruction(OpCodes.Ldc_I4, phase),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SchedulerDiagnostics), begin ? nameof(SchedulerDiagnostics.BeginPhase) : nameof(SchedulerDiagnostics.EndPhase)))
        };

        internal static bool BranchesTo(CodeInstruction branch, CodeInstruction target, OpCode longForm, OpCode shortForm) =>
            (branch.opcode == longForm || branch.opcode == shortForm) && branch.operand is Label label && target.labels.Contains(label);

        internal static int LocalIndex(CodeInstruction code, bool load)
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

        internal static List<CodeInstruction> Insert(List<CodeInstruction> original,
            Dictionary<CodeInstruction, CodeInstruction[]> before, Dictionary<CodeInstruction, CodeInstruction[]> after)
        {
            var result = new List<CodeInstruction>();
            foreach (CodeInstruction item in original)
            {
                var copy = new CodeInstruction(item);
                if (before.TryGetValue(item, out CodeInstruction[] prefix))
                {
                    prefix[0].labels.AddRange(copy.labels);
                    prefix[0].blocks.AddRange(copy.blocks);
                    copy.labels.Clear();
                    copy.blocks.Clear();
                    result.AddRange(prefix);
                }
                result.Add(copy);
                if (after.TryGetValue(item, out CodeInstruction[] suffix)) result.AddRange(suffix);
            }
            return result;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace SkadiNet
{
    internal static class CreatureSyncTranspiler
    {
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase method)
        {
            var source = instructions.ToList();
            if (!CreatureSyncReduction.Ready) return source;
            var replacements = new Dictionary<int, MethodInfo>();
            bool matched;
            if (method == CreatureSyncReduction.OwnerSyncMethod)
            {
                matched = Find(source, CreatureSyncReduction.SetPositionMethod, null, 1, "WritePosition", replacements) &&
                          Find(source, CreatureSyncReduction.SetVectorMethod, CreatureSyncReduction.VelocityHashField, 2, "WriteTransformVelocity", replacements) &&
                          FindCache(source, CreatureSyncReduction.PositionCacheField, 1, "CachePosition", replacements) &&
                          FindCache(source, CreatureSyncReduction.TransformVelocityCacheField, 1, "CacheTransformVelocity", replacements);
            }
            else if (method == CreatureSyncReduction.SyncVelocityMethod)
                matched = Find(source, CreatureSyncReduction.SetVectorMethod, CreatureSyncReduction.BodyVelocityHashField, 1, "WriteBodyVelocity", replacements) &&
                          FindCache(source, CreatureSyncReduction.BodyVelocityCacheField, 1, "CacheBodyVelocity", replacements);
            else if (method == CreatureSyncReduction.GroundTiltMethod)
                matched = Find(source, CreatureSyncReduction.SetQuaternionMethod, CreatureSyncReduction.TiltHashField, 2, "WriteTilt", replacements) &&
                          FindCache(source, CreatureSyncReduction.TiltCacheField, 2, "CacheTilt", replacements);
            else matched = false;

            // All-or-nothing per caller. Unknown call shape/exception regions or an earlier
            // competing transpiler leave this caller's original/current instructions intact.
            if (!matched || source.Any(c => c.blocks.Count != 0))
            {
                Plugin.Log?.LogWarning($"Creature sync call-site contract changed in {method?.DeclaringType?.Name}.{method?.Name}; this caller is unchanged.");
                return source;
            }

            var output = new List<CodeInstruction>(source.Count + replacements.Count);
            for (int i = 0; i < source.Count; i++)
            {
                CodeInstruction instruction = new CodeInstruction(source[i]);
                if (replacements.TryGetValue(i, out MethodInfo helper))
                {
                    // Caller is the final helper argument. A branch targeting the old call
                    // must also load it; move the label onto the inserted instruction.
                    if (instruction.opcode != OpCodes.Stfld)
                    {
                        var caller = new CodeInstruction(OpCodes.Ldarg_0);
                        caller.labels.AddRange(instruction.labels);
                        instruction.labels.Clear();
                        output.Add(caller);
                    }
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = helper;
                }
                output.Add(instruction);
            }
            return output;
        }

        private static bool FindCache(List<CodeInstruction> code, FieldInfo field, int expected, string helper, Dictionary<int, MethodInfo> replacements)
        {
            var found = new List<int>();
            for (int i = 0; i < code.Count; i++)
                if (code[i].opcode == OpCodes.Stfld && Equals(code[i].operand, field)) found.Add(i);
            if (found.Count != expected) return false;
            string write = "Write" + helper.Substring("Cache".Length);
            int writer = replacements.FirstOrDefault(pair => pair.Value.Name == write).Key;
            if (writer <= 0 || found[0] <= writer || !IsLocalLoad(code[found[0] - 1].opcode) || code[found[0] - 2].opcode != OpCodes.Ldarg_0) return false;
            replacements.Add(found[0], AccessTools.Method(typeof(CreatureSyncReduction), helper));
            return true;
        }

        private static bool Find(List<CodeInstruction> code, MethodInfo setter, FieldInfo key, int expected, string helper, Dictionary<int, MethodInfo> replacements)
        {
            // All references to these selected keys belong to the reviewed writes, plus
            // one remote read in GroundTilt. Extra uses are an unknown shared-state contract.
            if (key != null && code.Count(c => c.opcode == OpCodes.Ldsfld && Equals(c.operand, key)) !=
                expected + (helper == "WriteTilt" ? 1 : 0)) return false;
            var found = new List<int>();
            for (int i = 0; i < code.Count; i++)
            {
                if (!code[i].Calls(setter)) continue;
                if (key == null) { found.Add(i); continue; }
                // The known argument expressions are ldloc or ldarg.0 + ldfld.
                // Reject longer/custom expressions instead of guessing which key is used.
                int keyIndex = i - 2;
                if (keyIndex >= 0 && code[i - 1].opcode == OpCodes.Ldfld && code[keyIndex].opcode == OpCodes.Ldarg_0) keyIndex--;
                if (keyIndex >= 0 && code[keyIndex].opcode == OpCodes.Ldsfld && Equals(code[keyIndex].operand, key) &&
                    (IsLocalLoad(code[i - 1].opcode) || (code[i - 1].opcode == OpCodes.Ldfld && code[keyIndex + 1].opcode == OpCodes.Ldarg_0)))
                    found.Add(i);
            }
            if (found.Count != expected) return false;
            if (helper == "WriteTransformVelocity" &&
                (!(code[found[1] - 1].operand is FieldInfo relative) || relative.DeclaringType != CreatureSyncReduction.OwnerSyncMethod.DeclaringType ||
                 relative.Name != "m_tempRelativeVel" || relative.FieldType != typeof(UnityEngine.Vector3) || !IsLocalLoad(code[found[0] - 1].opcode))) return false;
            // OwnerSync's second velocity write is parent-relative; GroundTilt's second
            // write is the wall-running branch. Both deliberately retain vanilla behavior.
            replacements.Add(found[0], AccessTools.Method(typeof(CreatureSyncReduction), helper));
            return true;
        }

        private static bool IsLocalLoad(OpCode opcode) => opcode == OpCodes.Ldloc || opcode == OpCodes.Ldloc_S ||
            opcode == OpCodes.Ldloc_0 || opcode == OpCodes.Ldloc_1 || opcode == OpCodes.Ldloc_2 || opcode == OpCodes.Ldloc_3;
    }

    [HarmonyPatch]
    internal static class CreatureOwnerSyncPatch
    {
        private static bool Prepare() => CreatureSyncReduction.Ready;
        private static MethodBase TargetMethod() => CreatureSyncReduction.OwnerSyncMethod;
        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            => CreatureSyncTranspiler.Rewrite(instructions, __originalMethod);
    }

    [HarmonyPatch]
    internal static class CreatureBodyVelocityPatch
    {
        private static bool Prepare() => CreatureSyncReduction.Ready;
        private static MethodBase TargetMethod() => CreatureSyncReduction.SyncVelocityMethod;
        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            => CreatureSyncTranspiler.Rewrite(instructions, __originalMethod);
    }

    [HarmonyPatch]
    internal static class CreatureGroundTiltPatch
    {
        private static bool Prepare() => CreatureSyncReduction.Ready;
        private static MethodBase TargetMethod() => CreatureSyncReduction.GroundTiltMethod;
        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            => CreatureSyncTranspiler.Rewrite(instructions, __originalMethod);
    }
}

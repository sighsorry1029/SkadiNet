using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using HarmonyLib.Public.Patching;

namespace SkadiNet
{
    // HarmonyX replaces these arrays when hooks are registered/removed. Keep reflection
    // and normalized IL checks off the per-object receive path.
    internal sealed class ReviewedZdoHooks
    {
        private readonly Func<Patch[], Patch[], Patch[], List<MethodBase>, bool> _review;
        private volatile Snapshot _last;

        private sealed class Snapshot
        {
            internal readonly Patch[] Prefixes, Postfixes, Finalizers;
            private readonly PatchInfo[] _dependencies;

            internal Snapshot(Patch[] prefixes, Patch[] postfixes, Patch[] finalizers, PatchInfo[] dependencies)
            {
                Prefixes = prefixes;
                Postfixes = postfixes;
                Finalizers = finalizers;
                _dependencies = dependencies;
            }

            internal bool Allows()
            {
                if (_dependencies == null) return false;
                foreach (PatchInfo info in _dependencies)
                    if (info.prefixes.Length != 0 || info.postfixes.Length != 0 || info.transpilers.Length != 0 ||
                        info.finalizers.Length != 0 || info.ilmanipulators.Length != 0) return false;
                return true;
            }
        }

        internal ReviewedZdoHooks(Func<Patch[], Patch[], Patch[], List<MethodBase>, bool> review) => _review = review;

        internal bool Allows(PatchInfo state)
        {
            if (state.ilmanipulators.Length != 0) return false;
            Patch[] prefixes = state.prefixes, postfixes = state.postfixes, finalizers = state.finalizers;
            Snapshot last = _last;
            if (last != null && prefixes == last.Prefixes && postfixes == last.Postfixes && finalizers == last.Finalizers)
                return last.Allows();

            PatchInfo[] dependencies = null;
            try
            {
                var inspected = new List<MethodBase>();
                if (_review(prefixes, postfixes, finalizers, inspected))
                    dependencies = inspected.Concat(prefixes.Concat(finalizers).Select(p => p.PatchMethod))
                        .Distinct().Select(PatchManager.ToPatchInfo).ToArray();
            }
            catch (Exception) { /* Missing optional dependency, ambiguous or uninspectable hook. */ }
            var snapshot = new Snapshot(prefixes, postfixes, finalizers, dependencies);
            _last = snapshot;
            return snapshot.Allows();
        }

        internal static bool Matches(Patch patch, string name, string fingerprint, params string[] arguments)
        {
            MethodInfo method = patch?.PatchMethod;
            return method != null && method.Name == name && patch.owner == "sighsorry." + method.DeclaringType.Assembly.GetName().Name &&
                HasBinding(patch, arguments) && CandidateCacheContract.Fingerprint(method) == fingerprint;
        }

        private static bool HasBinding(Patch patch, params string[] arguments)
        {
            MethodInfo method = patch?.PatchMethod;
            if (method == null || !method.IsStatic || patch.priority != Priority.Normal || patch.before.Length != 0 ||
                patch.after.Length != 0) return false;
            ParameterInfo[] parameters = method.GetParameters();
            return parameters.Select(p => p.Name).SequenceEqual(arguments) &&
                !method.IsDefined(typeof(HarmonyArgument), false) && !method.DeclaringType.IsDefined(typeof(HarmonyArgument), false) &&
                !parameters.Any(p => p.IsDefined(typeof(HarmonyArgument), false));
        }

        // A complete depth scope can only increment its own private thread-local int,
        // undo that increment and return the incoming exception. No game/packet access
        // or helper calls are admitted. The owner's name and assembly version are immaterial.
        internal static bool IsReceiveDepthScope(Patch prefix, Patch finalizer)
        {
            if (!HasBinding(prefix, "__state") || !HasBinding(finalizer, "__exception", "__state")) return false;
            MethodInfo enter = prefix.PatchMethod, leave = finalizer.PatchMethod;
            ParameterInfo state = enter.GetParameters()[0];
            ParameterInfo[] leaveParams = leave.GetParameters();
            if (enter.DeclaringType != leave.DeclaringType || enter.ReturnType != typeof(void) ||
                !state.IsOut || state.ParameterType != typeof(bool).MakeByRefType() || leave.ReturnType != typeof(Exception) ||
                leaveParams[0].ParameterType != typeof(Exception) || leaveParams[1].ParameterType != typeof(bool) ||
                enter.GetMethodBody().ExceptionHandlingClauses.Count != 0 || leave.GetMethodBody().ExceptionHandlingClauses.Count != 0)
                return false;

            var begin = PatchProcessor.GetOriginalInstructions(enter).Where(i => i.opcode != OpCodes.Nop).ToArray();
            var end = PatchProcessor.GetOriginalInstructions(leave).Where(i => i.opcode != OpCodes.Nop).ToArray();
            if (begin.Length != 8 || end.Length != 8 || !(begin[3].operand is FieldInfo depth) ||
                depth.DeclaringType != enter.DeclaringType || depth.FieldType != typeof(int) || !depth.IsStatic || !depth.IsPrivate ||
                !depth.IsDefined(typeof(ThreadStaticAttribute), false)) return false;

            return begin[0].IsLdarg(0) && begin[1].LoadsConstant(1) && begin[2].opcode == OpCodes.Stind_I1 &&
                begin[3].LoadsField(depth) && begin[4].LoadsConstant(1) && begin[5].opcode == OpCodes.Add &&
                begin[6].StoresField(depth) && begin[7].opcode == OpCodes.Ret &&
                end[0].IsLdarg(1) && (end[1].opcode == OpCodes.Brfalse || end[1].opcode == OpCodes.Brfalse_S) &&
                end[1].operand is Label skip && end[6].labels.Contains(skip) &&
                end[2].LoadsField(depth) && end[3].LoadsConstant(1) && end[4].opcode == OpCodes.Sub &&
                end[5].StoresField(depth) && end[6].IsLdarg(0) && end[7].opcode == OpCodes.Ret;
        }

        internal static bool Helper(List<MethodBase> inspected, Type type, string name, string fingerprint, params Type[] arguments)
        {
            MethodInfo method = type?.GetMethod(name, BindingFlags.DeclaredOnly | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.Static, null, arguments, null);
            if (method == null || CandidateCacheContract.Fingerprint(method) != fingerprint) return false;
            inspected.Add(method);
            return true;
        }

        internal static bool ThreadLocal(Type type, string name) =>
            type?.GetField(name, BindingFlags.DeclaredOnly | BindingFlags.NonPublic | BindingFlags.Static)
                ?.IsDefined(typeof(ThreadStaticAttribute), false) == true;
    }
}

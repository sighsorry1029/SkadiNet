using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using HarmonyLib.Public.Patching;

namespace SkadiNet
{
    // HarmonyX replaces these arrays when hooks are registered/removed. Keep reflection
    // and normalized IL checks off the per-object receive path.
    internal sealed class ReviewedZdoHooks
    {
        private readonly Func<Patch[], Patch[], Patch[], bool> _review;
        private volatile Snapshot _last;

        private sealed class Snapshot
        {
            internal readonly Patch[] Prefixes, Postfixes, Finalizers;
            internal readonly bool Accepted;

            internal Snapshot(Patch[] prefixes, Patch[] postfixes, Patch[] finalizers, bool accepted)
            {
                Prefixes = prefixes;
                Postfixes = postfixes;
                Finalizers = finalizers;
                Accepted = accepted;
            }
        }

        internal ReviewedZdoHooks(Func<Patch[], Patch[], Patch[], bool> review) => _review = review;

        internal bool Allows(PatchInfo state)
        {
            if (state.ilmanipulators.Length != 0) return false;
            Patch[] prefixes = state.prefixes, postfixes = state.postfixes, finalizers = state.finalizers;
            Snapshot last = _last;
            if (last != null && prefixes == last.Prefixes && postfixes == last.Postfixes && finalizers == last.Finalizers)
                return last.Accepted;

            bool accepted;
            try { accepted = _review(prefixes, postfixes, finalizers); }
            catch (Exception) { accepted = false; } // Missing optional dependency, ambiguous or uninspectable hook.
            _last = new Snapshot(prefixes, postfixes, finalizers, accepted);
            return accepted;
        }

        internal static bool Matches(Patch patch, string name, string fingerprint, params string[] arguments)
        {
            MethodInfo method = patch?.PatchMethod;
            if (method == null || !method.IsStatic || method.Name != name || patch.priority != Priority.Normal ||
                patch.before.Length != 0 || patch.after.Length != 0 ||
                patch.owner != "sighsorry." + method.DeclaringType.Assembly.GetName().Name)
                return false;

            ParameterInfo[] parameters = method.GetParameters();
            return parameters.Select(p => p.Name).SequenceEqual(arguments) &&
                !method.IsDefined(typeof(HarmonyArgument), false) && !method.DeclaringType.IsDefined(typeof(HarmonyArgument), false) &&
                !parameters.Any(p => p.IsDefined(typeof(HarmonyArgument), false)) &&
                CandidateCacheContract.Fingerprint(method) == fingerprint;
        }

        internal static bool Helper(Type type, string name, string fingerprint, params Type[] arguments)
        {
            MethodInfo method = type?.GetMethod(name, BindingFlags.DeclaredOnly | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.Static, null, arguments, null);
            return method != null && CandidateCacheContract.Fingerprint(method) == fingerprint;
        }

        internal static bool ThreadLocal(Type type, string name) =>
            type?.GetField(name, BindingFlags.DeclaredOnly | BindingFlags.NonPublic | BindingFlags.Static)
                ?.IsDefined(typeof(ThreadStaticAttribute), false) == true;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using HarmonyLib.Public.Patching;

namespace SkadiNet
{
    // One watch per optimizer. HarmonyX retains PatchInfo records across unpatches,
    // but a mod can introduce a previously unseen closed ReadData/WriteData method.
    internal sealed class SerializationPatchWatch
    {
        private readonly MethodInfo _helperDefinition;
        private readonly Dictionary<MethodBase, PatchInfo> _registry;
        private readonly PatchInfo _target;
        private readonly bool _allowTargetPrefixPostfix;
        private readonly PatchInfo[] _dependencies;
        private PatchInfo[] _closedHelpers;
        private int _registryCount;
        private Patch _ownTranspiler;
        private bool _refreshFailed;

        internal SerializationPatchWatch(MethodInfo target, MethodInfo helperDefinition,
            MethodInfo[] closedHelpers, MethodBase[] otherDependencies = null, bool allowTargetPrefixPostfix = false)
        {
            _helperDefinition = helperDefinition;
            _allowTargetPrefixPostfix = allowTargetPrefixPostfix;
            FieldInfo registry = AccessTools.DeclaredField(typeof(PatchManager), "PatchInfos");
            if (registry == null || !registry.IsStatic || registry.FieldType != typeof(Dictionary<MethodBase, PatchInfo>))
                throw new InvalidOperationException("Harmony patch-record registry unavailable.");

            var dependencies = new List<MethodBase>(otherDependencies ?? Array.Empty<MethodBase>())
            {
                helperDefinition,
                RegistryMethod("ToPatchInfo", "32D9B3EC206625D852211C32ADFB5FCEFCA4B984E981D11AD0A71E788BD18D73"),
                RegistryMethod("GetPatchInfo", "1ADBF6B5D169CCF2191B8E20EBA25F5E99AB83A901958D384E66214D50010C72"),
                RegistryMethod("GetPatchedMethods", "41ED9AAC390F9E0472F70A1A29546B4C42778FABBA6D58053C2D1E3F117785DF")
            };
            _registry = (Dictionary<MethodBase, PatchInfo>)registry.GetValue(null);
            foreach (MethodInfo helper in closedHelpers) PatchManager.ToPatchInfo(helper);
            _target = PatchManager.ToPatchInfo(target);
            _dependencies = dependencies.Select(PatchManager.ToPatchInfo).ToArray();
            RefreshClosedHelpers();
            if (_target.transpilers.Length != 0 || !AllowsTargetWrappers(_target) ||
                _dependencies.Any(s => !Empty(s)) || _closedHelpers.Any(s => !Empty(s)))
                throw new InvalidOperationException("Related serialization hooks are already installed.");
        }

        // Harmony executes target pre/post hooks outside either reader body. ReadData
        // helpers are bypassed by the typed loop, so their hooks must still see the original.
        internal bool AllowsTargetWrappers(PatchInfo target) => target.finalizers.Length == 0 &&
            target.ilmanipulators.Length == 0 &&
            (_allowTargetPrefixPostfix || (target.prefixes.Length == 0 && target.postfixes.Length == 0));

        private static MethodInfo RegistryMethod(string name, string fingerprint)
        {
            MethodInfo method = AccessTools.DeclaredMethod(typeof(PatchManager), name);
            if (CandidateCacheContract.Fingerprint(method) != fingerprint)
                throw new InvalidOperationException("Harmony patch-record behavior changed: " + name);
            return method;
        }

        internal void RecordTranspiler(string owner, MethodInfo rewrite)
        {
            _ownTranspiler = _target.transpilers.Single(p => p.owner == owner && p.PatchMethod == rewrite);
        }

        internal bool AllowsOptimization()
        {
            if (_refreshFailed) return false;
            if (_registry.Count != _registryCount)
            {
                try { RefreshClosedHelpers(); }
                catch { _refreshFailed = true; return false; }
            }

            if (!AllowsTargetWrappers(_target) || _target.transpilers.Length != 1 ||
                !ReferenceEquals(_target.transpilers[0], _ownTranspiler)) return false;
            foreach (PatchInfo dependency in _dependencies) if (!Empty(dependency)) return false;
            foreach (PatchInfo helper in _closedHelpers) if (!Empty(helper)) return false;
            return true;
        }

        private void RefreshClosedHelpers()
        {
            int count = _registry.Count;
            _closedHelpers = PatchManager.GetPatchedMethods().OfType<MethodInfo>()
                .Where(m => m.IsGenericMethod && !m.IsGenericMethodDefinition && m.GetGenericMethodDefinition() == _helperDefinition)
                .Select(PatchManager.ToPatchInfo).ToArray();
            _registryCount = count;
        }

        private static bool HasWrappingHooks(PatchInfo state) => state.prefixes.Length != 0 ||
            state.postfixes.Length != 0 || state.finalizers.Length != 0 || state.ilmanipulators.Length != 0;

        private static bool Empty(PatchInfo state) => state.transpilers.Length == 0 && !HasWrappingHooks(state);
    }
}

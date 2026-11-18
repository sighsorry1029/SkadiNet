using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using HarmonyLib.Public.Patching;

namespace SkadiNet
{
    /// <summary>Reuses only the unfiltered sector gather during one synchronous server send batch.</summary>
    internal static class RawCandidateCache
    {
        private const string Owner = Plugin.PluginGuid + ".raw-candidates";
        private static Harmony _harmony;
        private static ICache _cache;
        private static PatchInfo[] _patchStates = Array.Empty<PatchInfo>();
        private static Patch[][] _expected = Array.Empty<Patch[]>();
        private static volatile bool _active;
        private static int _generation, _mutations;
        private static bool _installed, _warned;

        internal static void Install()
        {
            if (_installed) return;
            try
            {
                if (!CandidateCacheContract.Validate())
                    throw new InvalidOperationException(CandidateCacheContract.FailureReason);
                Type cacheType = typeof(Cache<,,,>).MakeGenericType(CandidateCacheContract.ZoneType,
                    CandidateCacheContract.SimulationType, CandidateCacheContract.ZdoType, CandidateCacheContract.SectorIndexType);
                _cache = (ICache)Activator.CreateInstance(cacheType, true);
                _harmony = new Harmony(Owner);
                MethodInfo gather = ReflectionCache.ZDOManFindSectorObjectsMethod;
                MethodInfo prefix = AccessTools.DeclaredMethod(cacheType, "Prefix");
                MethodInfo postfix = AccessTools.DeclaredMethod(cacheType, "Postfix");
                MethodInfo finalizer = AccessTools.DeclaredMethod(cacheType, "Finalizer");
                MethodInfo entering = AccessTools.DeclaredMethod(typeof(RawCandidateCache), nameof(MutationEntering));
                MethodInfo leaving = AccessTools.DeclaredMethod(typeof(RawCandidateCache), nameof(MutationLeaving));
                MethodBase[] targets = CandidateCacheContract.ReadDependencies.Cast<MethodBase>()
                    .Concat(CandidateCacheContract.ReadConstructors).Concat(CandidateCacheContract.MutationMethods).Distinct().ToArray();
                _patchStates = targets.Select(PatchManager.ToPatchInfo).ToArray();
                // Never bypass an existing hook, even one with our owner name.
                if (_patchStates.Any(s => AllPatches(s).Any()))
                    throw new InvalidOperationException("Related sector-query/mutation Harmony hooks are already installed.");
                _harmony.Patch(gather, prefix: new HarmonyMethod(prefix) { priority = Priority.Last },
                    postfix: new HarmonyMethod(postfix) { priority = Priority.First }, finalizer: new HarmonyMethod(finalizer));
                foreach (MethodInfo method in CandidateCacheContract.MutationMethods)
                    _harmony.Patch(method, prefix: new HarmonyMethod(entering) { priority = Priority.First },
                        finalizer: new HarmonyMethod(leaving) { priority = Priority.Last });
                _expected = _patchStates.Select(s => AllPatches(s).ToArray()).ToArray();
                _installed = true;
                Plugin.Log?.LogInfo("Installed batch-local raw ZDO candidate reuse; per-peer filtering, sorting and sending remain live.");
            }
            catch (Exception ex)
            {
                Shutdown();
                Plugin.Log?.LogWarning("Skipped raw candidate reuse; original sector gathering remains active: " + ex.Message);
            }
        }

        internal static void BeginBatch(object manager, IList peers, int start, int count)
        {
            if (!_installed) return;
            try { _cache.Begin(manager, peers, start, count); }
            catch (Exception ex)
            {
                Shutdown();
                Plugin.Log?.LogWarning("Raw candidate admission failed; original gathering remains active: " + ex.Message);
            }
        }

        internal static void EndBatch() => _cache?.End();

        internal static void Shutdown()
        {
            _active = false;
            _installed = false;
            _cache?.Stop();
            _cache = null;
            try { _harmony?.UnpatchSelf(); _harmony = null; }
            catch (Exception ex)
            {
                // Inactive helpers retain original behavior even if detour removal fails.
                // Keep the owner available for a later cleanup attempt; other modules
                // must still get their own shutdown callbacks.
                Plugin.Log?.LogWarning("Raw candidate cache is inactive; its patch cleanup failed: " + ex.Message);
            }
            _patchStates = Array.Empty<PatchInfo>();
            _expected = Array.Empty<Patch[]>();
            _warned = false;
        }

        private static IEnumerable<Patch> AllPatches(PatchInfo info) => info.prefixes.Concat(info.postfixes)
            .Concat(info.transpilers).Concat(info.finalizers).Concat(info.ilmanipulators);

        private static bool ContractUnchanged()
        {
            // HarmonyX retains these public PatchInfo records and replaces their arrays.
            // No reflection/IL scans, GetPatchInfo allocations or polling window on a hit.
            for (int i = 0; i < _patchStates.Length; i++)
            {
                PatchInfo state = _patchStates[i];
                Patch[] expected = _expected[i];
                if (state.transpilers.Length != 0 || state.ilmanipulators.Length != 0 ||
                    state.prefixes.Length + state.postfixes.Length + state.finalizers.Length != expected.Length ||
                    !Matches(state.prefixes, expected) || !Matches(state.postfixes, expected) || !Matches(state.finalizers, expected))
                {
                    if (!_warned)
                    {
                        _warned = true;
                        Plugin.Log?.LogInfo("Raw candidate reuse falls back to original gathering while related Harmony hooks are present.");
                    }
                    return false;
                }
            }
            return true;
        }

        private static bool Matches(Patch[] actual, Patch[] expected)
        {
            for (int i = 0; i < actual.Length; i++)
            {
                bool found = false;
                for (int j = 0; j < expected.Length; j++)
                    if (ReferenceEquals(actual[i], expected[j])) { found = true; break; }
                if (!found) return false;
            }
            return true;
        }

        private static void MutationEntering(out bool __state)
        {
            __state = _active;
            if (!__state) return;
            Interlocked.Increment(ref _mutations);
            Interlocked.Increment(ref _generation);
        }

        private static Exception MutationLeaving(Exception __exception, bool __state)
        {
            if (__state)
            {
                Interlocked.Increment(ref _generation);
                Interlocked.Decrement(ref _mutations);
            }
            return __exception;
        }

        private interface ICache
        {
            void Begin(object manager, IList peers, int start, int count);
            void End();
            void Stop();
        }

        // Closed over the actual original-game types at startup. No boxed zone/distance
        // keys or per-object reflection/delegate calls in the copy path.
        private sealed class Cache<TZone, TSimulation, TZdo, TIndex> : ICache
        {
            private const int MaxEntries = 4, MaxCandidates = 8192, MaxVisited = 2048;
            private static Cache<TZone, TSimulation, TZdo, TIndex> _current;
            private readonly Entry[] _entries = new Entry[MaxEntries];
            private readonly Func<object, List<TZdo>> _near, _distant;
            private readonly Func<object, HashSet<TIndex>> _visited;
            private readonly Func<object> _zoneSystem;
            private readonly Func<object, float> _zoneSize;
            private readonly Func<object, object> _netPeer;
            private readonly Func<object, UnityEngine.Vector3> _position;
            private readonly Func<object, TSimulation> _simulation;
            private readonly Func<UnityEngine.Vector3, TZone> _getZone;
            private readonly PlannedKey[] _planned = new PlannedKey[32];
            private readonly int _thread = Thread.CurrentThread.ManagedThreadId;
            private object _manager;
            private int _batchDepth, _queryDepth, _used, _plannedCount;

            private struct PlannedKey
            {
                internal TZone Zone;
                internal TSimulation Simulation;
                internal int Count;
                internal bool Matches(TZone zone, TSimulation simulation) =>
                    EqualityComparer<TZone>.Default.Equals(Zone, zone) && EqualityComparer<TSimulation>.Default.Equals(Simulation, simulation);
            }

            private sealed class Entry
            {
                internal TZone Zone;
                internal TSimulation Simulation;
                internal object ZoneSystem;
                internal float ZoneSize;
                internal int Generation;
                internal readonly List<TZdo> Near = new List<TZdo>();
                internal readonly List<TZdo> Distant = new List<TZdo>();
                internal readonly List<TIndex> Visited = new List<TIndex>();
                internal void Clear()
                {
                    Zone = default; Simulation = default; ZoneSystem = null;
                    Near.Clear(); Distant.Clear(); Visited.Clear();
                }
            }

            internal struct QueryState
            {
                internal bool Entered, Capture;
                internal int Generation;
                internal object ZoneSystem;
                internal float ZoneSize;
            }

            private Cache()
            {
                _near = Getter<List<TZdo>>(CandidateCacheContract.NearScratchField);
                _distant = Getter<List<TZdo>>(CandidateCacheContract.DistantScratchField);
                _visited = Getter<HashSet<TIndex>>(CandidateCacheContract.VisitedField);
                MethodInfo instance = AccessTools.PropertyGetter(ReflectionCache.ZoneSystemType, "instance");
                _zoneSystem = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Call(instance), typeof(object))).Compile();
                _zoneSize = Getter<float>(CandidateCacheContract.ZoneSizeField);
                _netPeer = Getter<object>(CandidateCacheContract.PeerNetField);
                _position = Getter<UnityEngine.Vector3>(CandidateCacheContract.PeerPositionField);
                _simulation = Getter<TSimulation>(CandidateCacheContract.PeerSimulationField);
                ParameterExpression position = Expression.Parameter(typeof(UnityEngine.Vector3));
                _getZone = Expression.Lambda<Func<UnityEngine.Vector3, TZone>>(
                    Expression.Call(CandidateCacheContract.ZoneGetZone, position), position).Compile();
                for (int i = 0; i < _entries.Length; i++) _entries[i] = new Entry();
                _current = this;
            }

            private static Func<object, T> Getter<T>(FieldInfo field)
            {
                ParameterExpression obj = Expression.Parameter(typeof(object));
                return Expression.Lambda<Func<object, T>>(Expression.Convert(
                    Expression.Field(Expression.Convert(obj, field.DeclaringType), field), typeof(T)), obj).Compile();
            }

            public void Begin(object manager, IList peers, int start, int count)
            {
                if (Thread.CurrentThread.ManagedThreadId != _thread) return;
                _batchDepth++;
                Clear(); _manager = null; _active = false; _plannedCount = 0;
                if (_batchDepth != 1 || count < 2 || peers == null || peers.Count < 2 ||
                    !EffectiveConfig.SchedulerEnabled || !ContractUnchanged()) return;
                count = Math.Min(count, peers.Count);
                if (count > _planned.Length) return;
                if (start < 0 || start >= peers.Count) start = 0;
                // Admit only repeated planned keys. Distributed peers do not pay for
                // full raw-list snapshots. This reads no transport queue and performs
                // no per-ZDO work; actual sends still use their current position/state.
                int keys = 0;
                for (int i = 0; i < count; i++)
                {
                    object peer = peers[(start + i) % peers.Count];
                    if (peer == null) continue;
                    object netPeer = _netPeer(peer);
                    if (netPeer == null) continue;
                    TZone zone = _getZone(_position(netPeer));
                    TSimulation simulation = _simulation(netPeer);
                    int j = 0;
                    while (j < keys && !_planned[j].Matches(zone, simulation)) j++;
                    if (j == keys) { _planned[keys++] = new PlannedKey { Zone = zone, Simulation = simulation }; }
                    _planned[j].Count++;
                }
                for (int i = 0; i < keys && _plannedCount < MaxEntries; i++)
                    if (_planned[i].Count > 1) _planned[_plannedCount++] = _planned[i];
                if (_plannedCount == 0) return;
                _manager = manager;
                _active = manager != null;
            }

            public void End()
            {
                if (Thread.CurrentThread.ManagedThreadId != _thread) return;
                _active = false; _manager = null; Clear();
                if (_batchDepth > 0) _batchDepth--;
            }

            public void Stop()
            {
                _manager = null; Clear(); _batchDepth = 0;
                _current = null;
            }

            private void Clear()
            {
                for (int i = 0; i < _used; i++) _entries[i].Clear();
                _used = 0;
            }

            private static bool Prefix(object __instance, TZone __0, TSimulation __1, List<TZdo> __2, List<TZdo> __3, out QueryState __state)
            {
                __state = default;
                var c = _current;
                if (c == null || !_active || Thread.CurrentThread.ManagedThreadId != c._thread) return true;
                if (!EffectiveConfig.SchedulerEnabled) { c.Clear(); c._manager = null; _active = false; return true; }
                c._queryDepth++;
                __state.Entered = true;
                if (c._queryDepth != 1)
                {
                    c.Clear(); c._manager = null; _active = false;
                    return true;
                }
                if (!ReferenceEquals(c._manager, __instance) || Volatile.Read(ref _mutations) != 0 ||
                    !ReferenceEquals(__2, c._near(__instance)) || !ReferenceEquals(__3, c._distant(__instance)) ||
                    __2 == null || __3 == null || __2.Count != 0 || __3.Count != 0) return true;
                int planned = 0;
                while (planned < c._plannedCount && !c._planned[planned].Matches(__0, __1)) planned++;
                if (planned == c._plannedCount) return true;
                if (!ContractUnchanged()) { c.Clear(); c._manager = null; _active = false; return true; }
                object zones = c._zoneSystem();
                if (zones == null) return true;
                float size = c._zoneSize(zones);
                int generation = Volatile.Read(ref _generation);
                for (int i = 0; i < c._used; i++)
                {
                    Entry e = c._entries[i];
                    if (e.Generation != generation) { c.Clear(); break; }
                    if (!ReferenceEquals(e.ZoneSystem, zones) || !e.ZoneSize.Equals(size) ||
                        !EqualityComparer<TZone>.Default.Equals(e.Zone, __0) || !EqualityComparer<TSimulation>.Default.Equals(e.Simulation, __1)) continue;
                    // Original scratch contents are observable through reflection; preserve
                    // them as well as the raw ordering and duplicates in both output lists.
                    HashSet<TIndex> visited = c._visited(__instance);
                    visited.Clear(); visited.UnionWith(e.Visited);
                    __2.AddRange(e.Near); __3.AddRange(e.Distant);
                    return false;
                }
                __state.Generation = generation; __state.ZoneSystem = zones; __state.ZoneSize = size;
                __state.Capture = c._used < MaxEntries;
                return true;
            }

            private static void Postfix(object __instance, TZone __0, TSimulation __1, List<TZdo> __2, List<TZdo> __3, QueryState __state)
            {
                var c = _current;
                if (c == null || !__state.Capture || !_active || c._queryDepth != 1 ||
                    __state.Generation != Volatile.Read(ref _generation) || Volatile.Read(ref _mutations) != 0 ||
                    !ReferenceEquals(c._manager, __instance) || !ContractUnchanged()) return;
                HashSet<TIndex> visited = c._visited(__instance);
                if (__2.Count + __3.Count > MaxCandidates || visited.Count > MaxVisited) return;
                Entry e = c._entries[c._used++];
                e.Zone = __0; e.Simulation = __1; e.ZoneSystem = __state.ZoneSystem;
                e.ZoneSize = __state.ZoneSize; e.Generation = __state.Generation;
                e.Near.AddRange(__2); e.Distant.AddRange(__3); e.Visited.AddRange(visited);
            }

            private static Exception Finalizer(Exception __exception, QueryState __state)
            {
                var c = _current;
                if (c != null && __state.Entered)
                {
                    c._queryDepth--;
                    if (__exception != null) { c.Clear(); c._manager = null; _active = false; }
                }
                return __exception;
            }
        }
    }
}

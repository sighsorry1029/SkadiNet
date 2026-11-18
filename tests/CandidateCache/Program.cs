using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Serialization;

internal static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static string managed, core;
    private static Assembly mod, game, harmony, utils;
    private static Type managerType, zoneSystemType, zdoType, zoneType, simulationType, indexType, cacheType;
    private static Type zdoListType;
    private static FieldInfo sectorsField, nearField, distantField, visitedField, zoneInstanceField, zoneSizeField;
    private static MethodInfo gather, sectorIndex;
    private static object engineEnvironment;
    private static int checks;
    private static uint nextId;

    private static int Main(string[] args)
    {
        if (args.Length != 3) { Console.Error.WriteLine("CandidateCache <SkadiNet.dll> <original Managed> <BepInEx core>"); return 2; }
        managed = Path.GetFullPath(args[1]); core = Path.GetFullPath(args[2]);
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        try
        {
            Assembly bep = Load(Path.Combine(core, "BepInEx.dll"));
            string sandbox = Path.Combine(Path.GetTempPath(), "SkadiNet-candidate-cache-" + Guid.NewGuid());
            bep.GetType("BepInEx.Paths").GetMethod("SetExecutablePath", All).Invoke(null,
                new object[] { Path.Combine(sandbox, "valheim.exe"), Path.Combine(sandbox, "BepInEx"), managed, new[] { core, managed } });
            harmony = Load(Path.Combine(core, "0Harmony.dll"));
            Load(Path.Combine(managed, "UnityEngine.CoreModule.dll"));
            utils = Load(Path.Combine(managed, "assembly_utils.dll"));
            game = Load(Path.Combine(managed, "assembly_valheim.dll"));
            mod = Load(Path.GetFullPath(args[0]));
            object config = Activator.CreateInstance(bep.GetType("BepInEx.Configuration.ConfigFile"), new object[] { Path.Combine(sandbox, "SkadiNet.cfg"), false });
            config.GetType().GetProperty("SaveOnConfigSet").SetValue(config, false);
            Call(Mod("ModConfig"), "Bind", config);
            Call(Mod("ReflectionCache"), "Initialize");
            Bind();
            StubEngineEnvironment();
            Check((bool)Call(Mod("CandidateCacheContract"), "Validate"), "original read and invalidation contracts accepted");
            Call(cacheType, "Install");
            RawResultsAndIsolation();
            MutationInvalidation();
            MutationCallbackAndFailure();
            QueryKeysAndFallback();
            ForeignPatches();
            LifecycleAndLimits();
            ForeignBeforeInstall();
            Timings();
            Call(cacheType, "Shutdown");
            engineEnvironment.GetType().GetMethod("UnpatchSelf", Type.EmptyTypes).Invoke(engineEnvironment, null);
            Console.WriteLine("PASS: " + checks + " assertions; original MVID=" + game.ManifestModule.ModuleVersionId);
            Console.WriteLine("Original FindSectorObjects detours, raw order/duplicates, invalidation, foreign hooks, batch lifetime and bounds. No Unity world or live transport execution.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void StubEngineEnvironment()
    {
        engineEnvironment = Activator.CreateInstance(harmony.GetType("HarmonyLib.Harmony"), "candidate-cache-tests.environment");
        Type application = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnityEngine.Application")).First(t => t != null);
        object hook = Activator.CreateInstance(harmony.GetType("HarmonyLib.HarmonyMethod"), typeof(Program).GetMethod(nameof(PersistentDataPath), All));
        engineEnvironment.GetType().GetMethods().Single(m => m.Name == "Patch" && m.GetParameters().Length == 6)
            .Invoke(engineEnvironment, new[] { application.GetProperty("persistentDataPath").GetGetMethod(), hook, null, null, null, null });
    }

    private static bool PersistentDataPath(ref string __result) { __result = Path.GetTempPath(); return false; }

    private static void Bind()
    {
        managerType = game.GetType("ZDOMan", true); zoneSystemType = game.GetType("ZoneSystem", true);
        zdoType = game.GetType("ZDO", true); zoneType = utils.GetType("Vector2s") ?? game.GetType("Vector2s", true);
        simulationType = game.GetType("SimulationDistance", true); indexType = zoneSystemType.GetNestedType("SectorIndex", All);
        cacheType = Mod("RawCandidateCache"); zdoListType = typeof(List<>).MakeGenericType(zdoType);
        sectorsField = managerType.GetField("m_objectsBySector", All); nearField = managerType.GetField("m_tempSectorObjects", All);
        distantField = managerType.GetField("m_tempToSyncDistant", All); visitedField = managerType.GetField("m_visitedSectorIndices", All);
        zoneInstanceField = zoneSystemType.GetField("s_instance", All); zoneSizeField = zoneSystemType.GetField("m_zoneSize", All);
        gather = managerType.GetMethod("FindSectorObjects", All, null, new[] { zoneType, simulationType, zdoListType, zdoListType }, null);
        sectorIndex = zoneSystemType.GetMethod("SectorToIndex", All, null, new[] { zoneType }, null);
        Check(gather != null && visitedField.IsPrivate && sectorsField.IsPrivate, "original private fields accessed explicitly via reflection");
    }

    private static void RawResultsAndIsolation()
    {
        Fixture f = Fixture.Sample();
        object sim = Sim(1, 1, true), zone = Zone(0, 0);
        Result expected = f.Query(zone, sim);
        Check(expected.Near.Length == 5 && expected.Far.Length == 1, "fixture covers duplicates, portals, near and distant selection");
        Begin(f);
        try
        {
            Same(f.Query(zone, sim), expected, "first original gather");
            // Deliberately poison only this isolated fixture's source field to prove
            // that a cache hit bypasses the original ring traversal. Restore before
            // every behavioral mutation test; this is not a supported game mutation.
            Same(f.ProbeHit(zone, sim), expected, "repeat query hits and retains raw duplicate order");
            f.Near.Clear(); f.Far.Clear();
            f.Visited.GetType().GetMethod("Clear").Invoke(f.Visited, null);
            f.Visited.GetType().GetMethod("Add").Invoke(f.Visited, new[] { Index(99, 99) });
            Same(f.ProbeHit(zone, sim), expected, "downstream list filtering and visited scratch edits do not alter cached raw result");
            Check(f.Snapshot().Visited.SequenceEqual(expected.Visited), "cache hit restores original visited-sector scratch contents");
            object changed = f.Near[0];
            zdoType.GetProperty("DataRevision").SetValue(changed, (uint)31);
            zdoType.GetProperty("OwnerRevision").SetValue(changed, (ushort)9);
            Same(f.ProbeHit(zone, sim), expected, "raw references remain live after revision changes");
            Check((uint)zdoType.GetProperty("DataRevision").GetValue(f.Near[0]) == 31, "raw cache does not freeze live revisions");
            PeerShouldSend(changed);
        }
        finally { End(); }
        Same(f.Query(zone, sim), expected, "normal gather still works after batch end");
        Check(f.WouldUseOriginal(zone, sim), "cache cannot hit outside its batch");
    }

    private static void MutationInvalidation()
    {
        Fixture f = Fixture.Sample(); object zone = Zone(0, 0), sim = Sim(1, 1, true);
        Begin(f);
        try
        {
            f.Query(zone, sim);
            object extra = NewZdo(false);
            managerType.GetMethod("AddToSector", All).Invoke(f.Manager, new[] { extra, Index(0, 0) });
            Check(f.Query(zone, sim).Near.Any(item => ReferenceEquals(item, extra)), "AddToSector invalidates cached membership");
            managerType.GetMethod("RemoveFromSector", All).Invoke(f.Manager, new[] { extra, Index(0, 0) });
            Check(!f.Query(zone, sim).Near.Any(item => ReferenceEquals(item, extra)), "RemoveFromSector invalidates cached membership");
            object far = f.Far[0];
            zdoType.GetProperty("Distant").SetValue(far, false);
            Check(f.Query(zone, sim).Far.Length == 0, "Distant setter invalidates even without list mutation");
            zdoType.GetProperty("Distant").SetValue(far, true);
            Check(f.Query(zone, sim).Far.Length == 1, "Distant becoming true is visible immediately");
            zdoType.GetMethod("Init", All).Invoke(far, null);
            Check(f.Query(zone, sim).Far.Length == 0, "Init direct flag reset invalidates distant selection");
            object portal = NewZdo(false);
            IDictionary portals = (IDictionary)managerType.GetMethod("GetPortals", All).Invoke(f.Manager, null);
            ((IList)portals[Index(0, 0)]).Add(portal);
            Check(f.Query(zone, sim).Near.Any(item => ReferenceEquals(item, portal)), "GetPortals invalidates before caller edits an exposed bucket");
            managerType.GetMethod("ResetSectorArray", All).Invoke(f.Manager, null);
            Check(f.Query(zone, sim).Near.Length == 3 && f.Far.Count == 0, "sector-array reset removes sector candidates and keeps portals");
        }
        finally { End(); }
    }

    private static void QueryKeysAndFallback()
    {
        Fixture f = Fixture.Sample(); object zone = Zone(0, 0), sim = Sim(1, 1, true);
        var requests = new[] { new[] { Zone(0, 0), Sim(1, 1, true) }, new[] { Zone(1, 0), Sim(1, 1, true) },
            new[] { Zone(0, 0), Sim(0, 1, true) }, new[] { Zone(0, 0), Sim(1, 2, false) } };
        Result[] baselines = requests.Select(q => f.Query(q[0], q[1])).ToArray();
        Begin(f, requests.Concat(requests).ToArray());
        try
        {
            for (int i = 0; i < requests.Length; i++) Same(f.Query(requests[i][0], requests[i][1]), baselines[i], "exact zone/simulation key " + i);
            for (int i = 0; i < requests.Length; i++) Same(f.ProbeHit(requests[i][0], requests[i][1]), baselines[i], "independent cached key " + i);
        }
        finally { End(); }
        Begin(f);
        try
        {
            f.Query(zone, sim);
            zoneSizeField.SetValue(f.ZoneSystem, 20f);
            Check(f.WouldUseOriginal(zone, sim), "zone-size changes cannot reuse old entries");
        }
        finally { zoneSizeField.SetValue(f.ZoneSystem, 64f); End(); }
        Begin(f);
        try
        {
            zoneSizeField.SetValue(f.ZoneSystem, 64f);
            f.Query(zone, sim);
            object replacement = FormatterServices.GetUninitializedObject(zoneSystemType);
            zoneSizeField.SetValue(replacement, 64f); zoneInstanceField.SetValue(null, replacement);
            Check(f.WouldUseOriginal(zone, sim), "ZoneSystem replacement cannot reuse previous instance entries");
            zoneInstanceField.SetValue(null, f.ZoneSystem);
        }
        finally { zoneInstanceField.SetValue(null, f.ZoneSystem); End(); }

        Begin(f);
        try
        {
            f.Query(zone, sim);
            IList arbitraryNear = (IList)Activator.CreateInstance(zdoListType), arbitraryFar = (IList)Activator.CreateInstance(zdoListType);
            object marker = NewZdo(false); arbitraryNear.Add(marker);
            gather.Invoke(f.Manager, new[] { zone, sim, arbitraryNear, arbitraryFar });
            Check(ReferenceEquals(arbitraryNear[0], marker) && arbitraryNear.Count == 6, "non-scheduler output lists retain original append behavior");
            f.Near.Clear(); f.Far.Clear(); f.Near.Add(marker);
            gather.Invoke(f.Manager, new[] { zone, sim, f.Near, f.Far });
            Check(ReferenceEquals(f.Near[0], marker) && f.Near.Count == 6, "nonempty scratch lists use original append behavior");
        }
        finally { End(); }
    }

    private static void MutationCallbackAndFailure()
    {
        Fixture f = Fixture.Sample(); object zone = Zone(0, 0), sim = Sim(1, 1, true);
        Result baseline = f.Query(zone, sim); object victim = baseline.Near[0];
        FieldInfo byId = managerType.GetField("m_objectsByID", All);
        IDictionary objects = (IDictionary)Activator.CreateInstance(byId.FieldType);
        object uid = zdoType.GetField("m_uid", All).GetValue(victim);
        objects.Add(uid, victim); byId.SetValue(f.Manager, objects);
        Action<object> callback = ignored =>
        {
            Check((int)cacheType.GetField("_mutations", All).GetValue(null) > 0, "destroy callback runs inside invalidation scope");
            Same(f.Query(zone, sim), baseline, "reentrant gather during destruction uses live original collection");
            // No cache entry may be captured while mutation callbacks are running.
            // Existing old entries can remain allocated, but their generation is stale.
            Check(f.WouldUseOriginal(zone, sim), "destroy callback cannot hit or refill cache");
            throw new InvalidOperationException("fixture stops before Unity destruction side effects");
        };
        ParameterExpression item = Expression.Parameter(zdoType);
        Delegate callbackDelegate = Expression.Lambda(typeof(Action<>).MakeGenericType(zdoType),
            Expression.Invoke(Expression.Constant(callback), Expression.Convert(item, typeof(object))), item).Compile();
        managerType.GetField("m_onZDODestroyed", All).SetValue(f.Manager, callbackDelegate);
        Begin(f);
        try
        {
            f.Query(zone, sim);
            bool failed = false;
            try { managerType.GetMethod("HandleDestroyedZDO", All).Invoke(f.Manager, new[] { uid }); }
            catch (TargetInvocationException ex) { failed = ex.InnerException is InvalidOperationException; }
            Check(failed, "original mutation exception is preserved");
            Check((int)cacheType.GetField("_mutations", All).GetValue(null) == 0, "mutation finalizer releases depth after callback exception");
            Same(f.Query(zone, sim), baseline, "normal original query survives mutation callback exception");
        }
        finally { End(); }
        Begin(f);
        try { f.Query(zone, sim); Same(f.ProbeHit(zone, sim), baseline, "new batch recovers after interrupted mutation"); }
        finally { End(); }
    }

    private static void ForeignPatches()
    {
        Fixture f = Fixture.Sample(); object zone = Zone(0, 0), sim = Sim(1, 1, true);
        Result expected = f.Query(zone, sim);
        object foreign = Activator.CreateInstance(harmony.GetType("HarmonyLib.Harmony"), "candidate-cache-tests.foreign");
        Type harmonyMethod = harmony.GetType("HarmonyLib.HarmonyMethod");
        object hook = Activator.CreateInstance(harmonyMethod, typeof(Program).GetMethod(nameof(ForeignPrefix), All));
        MethodInfo patch = foreign.GetType().GetMethods().Single(m => m.Name == "Patch" && m.GetParameters().Length == 6);
        MethodInfo unpatch = foreign.GetType().GetMethod("UnpatchSelf", Type.EmptyTypes);
        foreach (MethodBase target in new MethodBase[] { gather, zdoType.GetProperty("Distant").GetSetMethod(true), game.GetType("ZNetPeer").GetMethod("GetRefPos") })
        {
            Begin(f);
            try
            {
                f.Query(zone, sim);
                patch.Invoke(foreign, new[] { target, hook, null, null, null, null });
                Check(f.WouldUseOriginal(zone, sim), "late foreign hook forces original collection: " + target.Name);
                Same(f.Query(zone, sim), expected, "foreign hook does not block normal game collection");
            }
            finally { unpatch.Invoke(foreign, null); End(); zoneInstanceField.SetValue(null, f.ZoneSystem); }
        }
        Begin(f);
        try { f.Query(zone, sim); Same(f.ProbeHit(zone, sim), expected, "optimization resumes after foreign hook removal"); }
        finally { End(); zoneInstanceField.SetValue(null, f.ZoneSystem); }
    }

    private static void LifecycleAndLimits()
    {
        Fixture f = Fixture.Sample(); object zone = Zone(0, 0), sim = Sim(1, 1, true);
        Begin(f, new[] { zone, sim });
        try { f.Query(zone, sim); Check(f.WouldUseOriginal(zone, sim), "single-peer batch avoids cache-copy overhead"); }
        finally { End(); }
        Begin(f);
        try
        {
            f.Query(zone, sim);
            Begin(f);
            try { Check(f.WouldUseOriginal(zone, sim), "reentrant batch does not reuse outer cache"); }
            finally { End(); }
            Check(f.WouldUseOriginal(zone, sim), "outer batch remains conservative after reentrancy");
        }
        finally { End(); }
        AssertEmptyCache("batch end releases candidate and ZoneSystem references");
        Begin(f, Enumerable.Range(0, 5).SelectMany(i => new[] { new[] { Zone(i * 20, 0), sim }, new[] { Zone(i * 20, 0), sim } }).ToArray());
        try
        {
            for (int i = 0; i < 5; i++) f.Query(Zone(i * 20, 0), sim);
            Check(CacheUsed() == 4, "unique queries retain at most four entries");
        }
        finally { End(); }
        AssertEmptyCache("bounded-entry batch also clears retained references");
        Begin(f, Enumerable.Range(0, 4).Select(i => new[] { Zone(i * 20, 0), sim }).ToArray());
        try
        {
            for (int i = 0; i < 4; i++) f.Query(Zone(i * 20, 0), sim);
            Check(CacheUsed() == 0 && !(bool)cacheType.GetField("_active", All).GetValue(null), "planned unique-only batch retains no snapshots");
        }
        finally { End(); }
        Fixture huge = new Fixture(); object repeated = NewZdo(false);
        IList bucket = huge.Bucket(0, 0);
        for (int i = 0; i < 8193; i++) bucket.Add(repeated);
        Begin(huge);
        try { Check(huge.Query(zone, sim).Near.Length == 8193, "oversized original result remains intact"); Check(huge.WouldUseOriginal(zone, sim), "oversized result is not retained"); }
        finally { End(); }
    }

    private static void ForeignBeforeInstall()
    {
        Call(cacheType, "Shutdown");
        object foreign = Activator.CreateInstance(harmony.GetType("HarmonyLib.Harmony"), "candidate-cache-tests.preexisting");
        object hook = Activator.CreateInstance(harmony.GetType("HarmonyLib.HarmonyMethod"), typeof(Program).GetMethod(nameof(ForeignPrefix), All));
        foreign.GetType().GetMethods().Single(m => m.Name == "Patch" && m.GetParameters().Length == 6)
            .Invoke(foreign, new[] { gather, hook, null, null, null, null });
        try
        {
            Call(cacheType, "Install");
            Check(!(bool)cacheType.GetField("_installed", All).GetValue(null), "preexisting related hook prevents cache installation");
            Fixture f = Fixture.Sample();
            Check(f.Query(Zone(0, 0), Sim(1, 1, true)).Near.Length == 5, "refused optimization retains normal original query");
            object patchInfo = harmony.GetType("HarmonyLib.Harmony").GetMethod("GetPatchInfo").Invoke(null, new object[] { gather });
            IEnumerable prefixes = (IEnumerable)(patchInfo.GetType().GetField("Prefixes", All)?.GetValue(patchInfo) ?? patchInfo.GetType().GetProperty("Prefixes", All)?.GetValue(patchInfo));
            Check(prefixes.Cast<object>().Any(p => (string)p.GetType().GetField("owner").GetValue(p) == "candidate-cache-tests.preexisting"), "install rollback retains foreign patch ownership");
        }
        finally { foreign.GetType().GetMethod("UnpatchSelf", Type.EmptyTypes).Invoke(foreign, null); }
        Call(cacheType, "Install");
        Check((bool)cacheType.GetField("_installed", All).GetValue(null), "cache can install after foreign contract returns to original");
    }

    private static int CacheUsed()
    {
        object cache = cacheType.GetField("_cache", All).GetValue(null);
        return (int)cache.GetType().GetField("_used", All).GetValue(cache);
    }

    private static void AssertEmptyCache(string message)
    {
        object cache = cacheType.GetField("_cache", All).GetValue(null);
        bool empty = CacheUsed() == 0 && cache.GetType().GetField("_manager", All).GetValue(cache) == null;
        foreach (object entry in (Array)cache.GetType().GetField("_entries", All).GetValue(cache))
        {
            Type t = entry.GetType();
            empty &= t.GetField("ZoneSystem", All).GetValue(entry) == null &&
                ((IList)t.GetField("Near", All).GetValue(entry)).Count == 0 &&
                ((IList)t.GetField("Distant", All).GetValue(entry)).Count == 0 &&
                ((IList)t.GetField("Visited", All).GetValue(entry)).Count == 0;
        }
        Check(empty, message);
    }

    private static void Timings()
    {
        foreach (int candidates in new[] { 512, 4096 })
        {
            Fixture f = new Fixture(); IList near = f.Bucket(0, 0), far = f.Bucket(2, 0);
            for (int i = 0; i < candidates; i++) (i % 2 == 0 ? near : far).Add(NewZdo(true));
            object zone = Zone(0, 0), sim = Sim(1, 1, true);
            foreach (bool repeated in new[] { true, false })
            {
                object[] zones = repeated ? new[] { zone, zone, zone, zone } : Enumerable.Range(0, 4).Select(i => Zone(i, 0)).ToArray();
                IList plannedPeers = PlannedPeers(zones.Select(z => new[] { z, sim }).ToArray());
                Action<bool> run = cached =>
                {
                    for (int iteration = 0; iteration < 1000; iteration++)
                    {
                        if (cached) Call(cacheType, "BeginBatch", f.Manager, plannedPeers, 0, plannedPeers.Count);
                        for (int i = 0; i < zones.Length; i++)
                        {
                            f.Near.Clear(); f.Far.Clear();
                            gather.Invoke(f.Manager, new[] { zones[i], sim, f.Near, f.Far });
                        }
                        if (cached) End();
                    }
                };
                Call(cacheType, "Shutdown");
                double original = Median(() => run(false));
                Call(cacheType, "Install");
                Check((bool)cacheType.GetField("_installed", All).GetValue(null), "benchmark restores installed optimization");
                double inactive = Median(() => run(false));
                double cached = Median(() => run(true));
                Console.WriteLine("ADVISORY: candidates=" + candidates + " repeatedZone=" + repeated + " 1000x4 queries unpatched=" + original.ToString("F2") +
                    "ms inactiveHooks=" + inactive.ToString("F2") + "ms cache=" + cached.ToString("F2") + "ms vsUnpatched=" + (cached / original).ToString("F2"));
            }
        }
    }

    private static double Median(Action run)
    {
        run(); double[] elapsed = new double[5];
        for (int i = 0; i < elapsed.Length; i++) { Stopwatch sw = Stopwatch.StartNew(); run(); sw.Stop(); elapsed[i] = sw.Elapsed.TotalMilliseconds; }
        Array.Sort(elapsed); return elapsed[elapsed.Length / 2];
    }

    private static void PeerShouldSend(object zdo)
    {
        Type peerType = managerType.GetNestedType("ZDOPeer", All);
        object peerA = Activator.CreateInstance(peerType, true), peerB = Activator.CreateInstance(peerType, true);
        IDictionary sent = (IDictionary)peerType.GetField("m_zdos", All).GetValue(peerA);
        Type infoType = peerType.GetNestedType("PeerZDOInfo", All);
        sent.Add(zdoType.GetField("m_uid", All).GetValue(zdo), Activator.CreateInstance(infoType, (uint)31, (ushort)9, 0f));
        MethodInfo shouldSend = peerType.GetMethod("ShouldSend", All);
        Check(!(bool)shouldSend.Invoke(peerA, new[] { zdo }) && (bool)shouldSend.Invoke(peerB, new[] { zdo }), "same raw candidate still produces independent peer revision decisions");
    }

    private static void ForeignPrefix() { }
    private static void Begin(Fixture f, params object[][] requests)
    {
        zoneInstanceField.SetValue(null, f.ZoneSystem);
        if (requests.Length == 0) requests = Enumerable.Range(0, 4).Select(i => new[] { Zone(0, 0), Sim(1, 1, true) }).ToArray();
        IList peers = PlannedPeers(requests);
        Call(cacheType, "BeginBatch", f.Manager, peers, 0, peers.Count);
    }
    private static IList PlannedPeers(object[][] requests)
    {
        Type peerType = managerType.GetNestedType("ZDOPeer", All), netPeerType = game.GetType("ZNetPeer");
        IList peers = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(peerType));
        foreach (object[] request in requests)
        {
            object peer = FormatterServices.GetUninitializedObject(peerType), netPeer = FormatterServices.GetUninitializedObject(netPeerType);
            object position = zoneSystemType.GetMethod("GetZonePos", All).Invoke(null, new[] { request[0] });
            netPeerType.GetField("m_refPos", All).SetValue(netPeer, position);
            netPeerType.GetField("m_simulationDistance", All).SetValue(netPeer, request[1]);
            peerType.GetField("m_peer", All).SetValue(peer, netPeer); peers.Add(peer);
        }
        return peers;
    }
    private static void End() { Call(cacheType, "EndBatch"); }
    private static object Zone(int x, int y) => Activator.CreateInstance(zoneType, x, y);
    private static object Sim(int near, int far, bool classic) => Activator.CreateInstance(simulationType, near, far, classic);
    private static object Index(int x, int y) => sectorIndex.Invoke(null, new[] { Zone(x, y) });
    private static object NewZdo(bool distant)
    {
        object zdo = FormatterServices.GetUninitializedObject(zdoType);
        zdoType.GetField("m_uid", All).SetValue(zdo, Activator.CreateInstance(game.GetType("ZDOID"), 1L, ++nextId));
        zdoType.GetProperty("Distant").SetValue(zdo, distant);
        return zdo;
    }

    private sealed class Fixture
    {
        internal readonly object Manager = FormatterServices.GetUninitializedObject(managerType);
        internal readonly object ZoneSystem = FormatterServices.GetUninitializedObject(zoneSystemType);
        internal readonly Array Sectors = Array.CreateInstance(zdoListType, 512 * 512);
        internal readonly IList Near = (IList)Activator.CreateInstance(zdoListType), Far = (IList)Activator.CreateInstance(zdoListType);
        internal readonly object Visited = Activator.CreateInstance(typeof(HashSet<>).MakeGenericType(indexType));
        internal Fixture()
        {
            sectorsField.SetValue(Manager, Sectors); nearField.SetValue(Manager, Near); distantField.SetValue(Manager, Far); visitedField.SetValue(Manager, Visited);
            managerType.GetField("m_width", All).SetValue(Manager, 512);
            FieldInfo portals = managerType.GetField("m_portalObjects", All); portals.SetValue(Manager, Activator.CreateInstance(portals.FieldType));
            zoneSizeField.SetValue(ZoneSystem, 64f); zoneInstanceField.SetValue(null, ZoneSystem);
        }
        internal IList Bucket(int x, int y)
        {
            int index = (int)(uint)indexType.GetField("Sector", All).GetValue(Index(x, y));
            IList list = (IList)Sectors.GetValue(index);
            if (list == null) { list = (IList)Activator.CreateInstance(zdoListType); Sectors.SetValue(list, index); }
            return list;
        }
        internal static Fixture Sample()
        {
            Fixture f = new Fixture(); object a = NewZdo(false), b = NewZdo(false), portal = NewZdo(false);
            IList center = f.Bucket(0, 0); center.Add(a); center.Add(b); center.Add(a);
            IList portals = (IList)Activator.CreateInstance(zdoListType); portals.Add(a); portals.Add(portal);
            ((IDictionary)managerType.GetField("m_portalObjects", All).GetValue(f.Manager)).Add(Index(0, 0), portals);
            IList distant = f.Bucket(2, 0); distant.Add(NewZdo(true)); distant.Add(NewZdo(false));
            return f;
        }
        internal Result Query(object zone, object simulation)
        {
            Near.Clear(); Far.Clear(); gather.Invoke(Manager, new[] { zone, simulation, Near, Far }); return Snapshot();
        }
        internal Result Snapshot() => new Result(Near.Cast<object>().ToArray(), Far.Cast<object>().ToArray(), ((IEnumerable)Visited).Cast<object>().Select(x => (uint)indexType.GetField("Sector", All).GetValue(x)).OrderBy(x => x).ToArray());
        internal Result ProbeHit(object zone, object simulation)
        {
            object previous = sectorsField.GetValue(Manager); sectorsField.SetValue(Manager, null);
            try { return Query(zone, simulation); }
            finally { sectorsField.SetValue(Manager, previous); }
        }
        internal bool WouldUseOriginal(object zone, object simulation)
        {
            try { ProbeHit(zone, simulation); return false; }
            catch (TargetInvocationException ex) { return ex.InnerException is NullReferenceException; }
        }
    }
    private sealed class Result
    {
        internal readonly object[] Near, Far; internal readonly uint[] Visited;
        internal Result(object[] near, object[] far, uint[] visited) { Near = near; Far = far; Visited = visited; }
    }
    private static void Same(Result actual, Result expected, string message)
    {
        Check(actual.Near.Length == expected.Near.Length && actual.Far.Length == expected.Far.Length &&
              actual.Near.Zip(expected.Near, ReferenceEquals).All(x => x) && actual.Far.Zip(expected.Far, ReferenceEquals).All(x => x) &&
              actual.Visited.SequenceEqual(expected.Visited), message);
    }
    private static void Check(bool condition, string message) { checks++; if (!condition) throw new Exception("FAIL: " + message); }
    private static Type Mod(string name) => mod.GetType("SkadiNet." + name, true);
    private static object Call(Type type, string name, params object[] args) => type.GetMethod(name, All).Invoke(null, args);
    private static Assembly Load(string path) => Assembly.LoadFrom(path);
    private static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name + ".dll";
        foreach (string dir in new[] { core, managed }) { string path = Path.Combine(dir, name); if (File.Exists(path)) return Load(path); }
        return null;
    }
}

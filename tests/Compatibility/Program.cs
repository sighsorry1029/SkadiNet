using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Security.Cryptography;

internal static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static string managed, core;
    private static Assembly mod, game, unity, harmony;
    private static int checks;
    private static uint sequence = 1;
    private static Type Cache => ModType("ReflectionCache");
    private static Type Policy => ModType("ZdoKeyPolicy");
    private static Type Layer => ModType("DungeonLayerFilter");

    private static int Main(string[] args)
    {
        if (args.Length < 3) { Console.Error.WriteLine("Compatibility <SkadiNet.dll> <original Managed> <BepInEx core>"); return 2; }
        managed = Path.GetFullPath(args[1]); core = Path.GetFullPath(args[2]);
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        try
        {
            var bep = Load(Path.Combine(core, "BepInEx.dll"));
            string sandbox = Path.Combine(Path.GetTempPath(), "SkadiNet-compatibility-" + Guid.NewGuid());
            bep.GetType("BepInEx.Paths").GetMethod("SetExecutablePath", All).Invoke(null,
                new object[] { Path.Combine(sandbox, "valheim.exe"), Path.Combine(sandbox, "BepInEx"), managed, new[] { core, managed } });
            harmony = Load(Path.Combine(core, "0Harmony.dll"));
            unity = Load(Path.Combine(managed, "UnityEngine.CoreModule.dll"));
            Load(Path.Combine(managed, "assembly_utils.dll"));
            game = Load(Path.Combine(managed, "assembly_valheim.dll"));
            mod = Load(Path.GetFullPath(args[0]));
            // ConfigSync.Initialize is deliberately not invoked: that installs Harmony patches.
            Directory.CreateDirectory(sandbox);
            string configPath = Path.Combine(sandbox, "SkadiNet.cfg");
            File.WriteAllText(configPath, "[General]\nPackageWriteOptimization = false\nRpcInvokeOptimization = false\nCreatureSyncReduction = false\n");
            object config = Activator.CreateInstance(bep.GetType("BepInEx.Configuration.ConfigFile"),
                new object[] { configPath, false });
            config.GetType().GetProperty("SaveOnConfigSet").SetValue(config, false);
            Call(ModType("ModConfig"), "Bind", config);
            FixedOptimizations(config);
            Call(Cache, "Initialize");
            Call(Policy, "Initialize");
            Check((bool)Policy.GetProperty("OwnershipReady", All).GetValue(null), "ownership ready");
            foreach (string field in new[] { "ZDOExtraDataGetDataMethod", "ZDOManFindSectorObjectsMethod", "ZNetSceneInActiveAreaMethod", "SendZDOsMethod", "ZDOSetOwnerMethod", "ZNetOnNewConnectionMethod" })
                Check(Cache.GetField(field, All).GetValue(null) != null, field);
            foreach (string field in new[] { "_znetIsServer", "_znetIsDedicated" })
                Check(ModType("NetReflection").GetField(field, All).GetValue(null) != null, field);
            Classification();
            Dungeon();
            Codec();
            PackageWrites();
            Scheduler();
            SchedulerTranspiler();
            FixedWindowPolicy(config);
            AdaptiveWindowIntegration();
            Console.WriteLine("PASS: " + checks + " assertions; MVID=" + game.ManifestModule.ModuleVersionId);
            using (var sha = SHA256.Create()) Console.WriteLine("Mod SHA256=" + BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(args[0]))).Replace("-", ""));
            Console.WriteLine("Original Managed=" + managed);
            Console.WriteLine("Managed CLR data/IL tests only. No Unity initialization, Harmony detours or multiplayer execution.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static Assembly Load(string path) => Type.GetType("Mono.Runtime") != null
        ? Assembly.LoadFrom(path) : Assembly.Load(File.ReadAllBytes(path));
    private static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name;
        var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
        if (loaded != null) return loaded;
        foreach (string dir in new[] { core, managed })
        {
            string path = Path.Combine(dir, name + ".dll");
            if (File.Exists(path)) return Load(path);
        }
        return null;
    }
    private static Type ModType(string name) => mod.GetType("SkadiNet." + name, true);
    private static object Call(Type type, string method, params object[] args) => type.GetMethod(method, All).Invoke(null, args);
    private static MethodInfo Binding(string name) => (MethodInfo)Cache.GetField(name, All).GetValue(null);
    private static void Check(bool ok, string label) { if (!ok) throw new Exception("FAIL: " + label); checks++; }
    private static object NewZdo()
    {
        object zdo = FormatterServices.GetUninitializedObject(game.GetType("ZDO"));
        object id = Activator.CreateInstance(game.GetType("ZDOID"), 99L, sequence++);
        zdo.GetType().GetField("m_uid").SetValue(zdo, id);
        return zdo;
    }
    private static void Classify(object zdo, bool player, bool ship, string label)
    {
        object[] args = { zdo, false, false };
        Call(Policy, "ClassifyOwnership", args);
        Check((bool)args[1] == player && (bool)args[2] == ship, label);
    }
    private static void Classification()
    {
        var extra = game.GetType("ZDOExtraData");
        Type[] types = { typeof(float), unity.GetType("UnityEngine.Vector3"), unity.GetType("UnityEngine.Quaternion"), typeof(int), typeof(long), typeof(string), typeof(byte[]) };
        object[] values = { 1f, Activator.CreateInstance(types[1]), Activator.CreateInstance(types[2]), 1, 1L, "value", new byte[] { 1, 2 } };
        string[] storage = { "s_floats", "s_vec3", "s_quats", "s_ints", "s_longs", "s_strings", "s_byteArrays" };
        // Seed original storage without invoking the game's pool in the desktop CLR.
        void Seed(object zdo, int i, string name)
        {
            object id = zdo.GetType().GetField("m_uid").GetValue(zdo);
            object key = game.GetType("ZDOVars").GetField(name).GetValue(null);
            var store = (IDictionary)extra.GetField(storage[i], All).GetValue(null);
            Type dictionaryType = store.GetType().GetGenericArguments()[1];
            object dictionary = Activator.CreateInstance(dictionaryType);
            dictionaryType.GetMethod("Add", new[] { typeof(int), types[i] }).Invoke(dictionary, new[] { key, values[i] });
            store.Add(id, dictionary);
        }
        foreach (string name in new[] { "s_playerID", "s_rudder", "s_health" })
            for (int i = 0; i < types.Length; i++)
            {
                object zdo = NewZdo();
                Seed(zdo, i, name);
                Classify(zdo, name == "s_playerID", name == "s_rudder", name + "/group" + i);
            }
        Classify(NewZdo(), false, false, "empty data");
        Classify(null, true, false, "null ZDO");
        object mixed = NewZdo();
        object mixedId = mixed.GetType().GetField("m_uid").GetValue(mixed);
        Seed(mixed, 0, "s_rudder");
        Seed(mixed, 5, "s_playerID");
        Classify(mixed, true, true, "a later player key protects a ship-like object");
        ((IDictionary)extra.GetField(storage[5], All).GetValue(null)).Remove(mixedId);
        Classify(mixed, false, true, "the next ownership scan sees the current groups");
        var field = Cache.GetField("ZDOExtraDataGetDataMethod", All);
        object reader = field.GetValue(null);
        field.SetValue(null, null);
        Classify(NewZdo(), true, false, "lost reader");
        Call(Policy, "Initialize");
        Check(!(bool)Policy.GetProperty("OwnershipReady", All).GetValue(null), "missing reader disables ownership");
        field.SetValue(null, reader);
        Call(Policy, "Initialize");
        foreach (object invalid in new object[] { null, 123, new object[] { new object() } })
        {
            object[] args = { 0, invalid, false, false };
            Call(Policy, "ClassifyGroup", args);
            Check((bool)args[2], "invalid group fails closed");
        }
        int critical = (int)game.GetType("ZDOVars").GetField("s_health").GetValue(null);
        Check((bool)Call(Policy, "ShouldNeverCull", critical), "critical key protected");
        var known = (HashSet<int>)Policy.GetField("KnownHashes", All).GetValue(null);
        int unknown = int.MinValue;
        while (known.Contains(unknown)) unknown++;
        Check((bool)Call(Policy, "ShouldNeverCull", unknown), "unknown key protected");
    }

    private static void Dungeon()
    {
        Call(Layer, "Initialize");
        Check((bool)Call(Layer, "HasPatchableBody", Binding("ZDOManCreateSyncListMethod"), Cache.GetField("ZDOManType", All).GetValue(null), typeof(void)), "game target body");
        Check(!(bool)Call(Layer, "HasPatchableBody", Policy.GetMethod("ClassifyOwnership", All), Cache.GetField("ZDOManType", All).GetValue(null), typeof(void)), "foreign declaring type rejected");
        var read = harmony.GetType("HarmonyLib.PatchProcessor").GetMethod("GetOriginalInstructions", new[] { typeof(MethodBase), typeof(ILGenerator) });
        var codeType = harmony.GetType("HarmonyLib.CodeInstruction");
        var operand = codeType.GetField("operand");
        var opcode = codeType.GetField("opcode");
        Func<object, string> called = c => (operand.GetValue(c) as MethodInfo)?.Name;
        string[][] cases = {
            new[] { "DungeonLayerCreateSyncListPatch", "ZDOManCreateSyncListMethod", "FilterServerCandidates" },
            new[] { "DungeonLayerCreateDestroyObjectsPatch", "ZNetSceneCreateDestroyObjectsMethod", "FilterClientCandidates" },
            new[] { "DungeonLayerIsAreaReadyPatch", "ZNetSceneIsAreaReadyMethod", "FilterAreaReadyCandidates" },
            new[] { "DungeonLayerReleaseNearbyZdosPatch", "ZDOManReleaseNearbyZdosMethod", "IsSameOwnershipLayer" }
        };
        foreach (var item in cases)
        {
            Type patch = ModType(item[0]);
            MethodInfo target = Binding(item[1]);
            // Desktop CLR cannot load the game's Player class (default interface methods).
            // Those two Prepare paths are explicitly outside this executable harness.
            if (item[0] == "DungeonLayerCreateSyncListPatch" || item[0] == "DungeonLayerReleaseNearbyZdosPatch")
            {
                bool ready = (bool)Call(patch, "Prepare");
                if (!ready)
                    foreach (string field in new[] { "PlayerType", "PlayerLocalPlayerField", "ZNetSceneTempCurrentObjectsField", "ZNetSceneTempCurrentDistantObjectsField" })
                        Console.WriteLine(field + "=" + Cache.GetField(field, All).GetValue(null));
                Check(ready, item[0] + " Prepare");
            }
            else Console.WriteLine("NOT EXECUTED: " + item[0] + " Prepare requires Unity Mono Player type; verify original metadata and in-game installation.");
            object original = read.Invoke(null, new object[] { target, null });
            object[] output = ((IEnumerable)Call(patch, "Transpiler", original)).Cast<object>().ToArray();
            bool ownership = item[2] == "IsSameOwnershipLayer";
            Check(output.Count(c => called(c) == item[2]) == (ownership ? 2 : 1), item[0] + " inserted helpers");
            if (item[0] == "DungeonLayerCreateSyncListPatch")
            {
                int filter = Array.FindIndex(output, c => called(c) == "FilterServerCandidates");
                int sort = Array.FindIndex(output, c => called(c) == "ServerSortSendZDOS");
                int priority = Array.FindIndex(output, c => called(c) == "PrioritizeAlwaysSend");
                int force = Array.FindIndex(output, c => called(c) == "AddForceSendZdos");
                Check(filter < sort && sort < priority && priority < force, "force-send ordering");
            }
            if (ownership)
            {
                Check(target.GetMethodBody().LocalVariables[4].LocalType == game.GetType("ZDO"), "ZDO local type");
                for (int i = 0; i < output.Length; i++) if (called(output[i]) == item[2])
                    Check((OpCode)opcode.GetValue(output[i-3]) == OpCodes.Ldloc_S && Convert.ToInt32(operand.GetValue(output[i-3])) == 4, "ZDO local load");
            }
            var damaged = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(codeType));
            foreach (object c in (IEnumerable)original) if (called(c) != (ownership ? "InActiveArea" : "FindSectorObjects")) damaged.Add(c);
            object[] fallback = ((IEnumerable)Call(patch, "Transpiler", damaged)).Cast<object>().ToArray();
            Check(fallback.Length == damaged.Count && fallback.Select((c, i) => ReferenceEquals(c, damaged[i])).All(v => v), item[0] + " missing-anchor rollback");
            if (!ownership)
            {
                string requiredField = item[0] == "DungeonLayerCreateSyncListPatch" ? "m_tempSectorObjects" : "m_tempCurrentObjects";
                var damagedFields = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(codeType));
                foreach (object c in (IEnumerable)original)
                    if (!((operand.GetValue(c) as FieldInfo)?.Name == requiredField)) damagedFields.Add(c);
                object[] fieldFallback = ((IEnumerable)Call(patch, "Transpiler", damagedFields)).Cast<object>().ToArray();
                Check(fieldFallback.Length == damagedFields.Count && fieldFallback.Select((c, i) => ReferenceEquals(c, damagedFields[i])).All(v => v), item[0] + " missing-field rollback");
            }
        }
        Check((bool)Call(ModType("DungeonLayerPrefabPolicyPatch"), "Prepare"), "prefab policy Prepare");
        Call(Layer, "Shutdown");
        Check(!(bool)Layer.GetField("_active", All).GetValue(null), "shutdown disables filtering");
    }

    private static void SetConfig(string name, object value)
    {
        object entry = ModType("ModConfig").GetField(name, All).GetValue(null);
        entry.GetType().GetProperty("Value").SetValue(entry, value);
    }

    private static void PackageWrites()
    {
        Type patch = ModType("PackageWritePatch"), package = game.GetType("ZPackage");
        bool prepared = (bool)Call(patch, "Prepare");
        MethodInfo write = package.GetMethod("Write", new[] { package });
        MethodInfo bytes = package.GetMethod("GetArray");
        MethodInfo position = package.GetMethod("SetPos");
        var random = new Random(529);
        foreach (int length in new[] { 0, 1, 1023, 65537 })
        {
            byte[] data = new byte[length];
            random.NextBytes(data);
            object source = Activator.CreateInstance(package, new object[] { data });
            position.Invoke(source, new object[] { length / 2 });
            object expected = Activator.CreateInstance(package, new object[] { new byte[] { 10, 20, 30, 40, 50 } });
            object actual = Activator.CreateInstance(package, new object[] { new byte[] { 10, 20, 30, 40, 50 } });
            position.Invoke(expected, new object[] { 2 });
            position.Invoke(actual, new object[] { 2 });
            write.Invoke(expected, new[] { source });
            bool optimized = prepared && (bool)Call(patch, "TryWrite", actual, source);
            if (!optimized) write.Invoke(actual, new[] { source });
            Check(((byte[])bytes.Invoke(expected, null)).SequenceEqual((byte[])bytes.Invoke(actual, null)), "package wire bytes length=" + length);
            Check((int)package.GetMethod("GetPos").Invoke(source, null) == length / 2, "package source position preserved");
            if (prepared && length > 0) Check(optimized, "nonempty snapshot-based package optimized");
        }
        {
            // The direct-buffer game implementation commits the length before GetBuffer
            // rejects an unexposable source. The old snapshot copy accepts this source.
            object source = Activator.CreateInstance(package), destination = Activator.CreateInstance(package);
            var stream = new MemoryStream(new byte[] { 7, 8, 9 }, writable: true);
            package.GetField("m_stream", All).SetValue(source, stream);
            package.GetField("m_writer", All).SetValue(source, new BinaryWriter(stream));
            Exception failure = null;
            try { write.Invoke(destination, new[] { source }); }
            catch (TargetInvocationException ex) { failure = ex.InnerException; }
            if (prepared)
                Check(failure == null && ((byte[])bytes.Invoke(destination, null)).SequenceEqual(new byte[] { 3, 0, 0, 0, 7, 8, 9 }),
                    "fast path only replaces a snapshot-based game writer");
            else
                Check(failure is UnauthorizedAccessException &&
                    ((byte[])bytes.Invoke(destination, null)).SequenceEqual(new byte[] { 3, 0, 0, 0 }),
                    "native direct-buffer writer retains its partial write and exception");
        }
        if (!prepared) return;
        object self = Activator.CreateInstance(package, new object[] { new byte[] { 1, 2, 3 } });
        Check(!(bool)Call(patch, "TryWrite", self, self), "self-write keeps snapshot semantics");
        object custom = Activator.CreateInstance(package);
        package.GetMethod("SetWriter").Invoke(custom, new object[] { new CustomWriter(new MemoryStream()) });
        Check(!(bool)Call(patch, "TryWrite", custom, self), "custom writer kept");
        object hidden = Activator.CreateInstance(package);
        var hiddenStream = new MemoryStream(new byte[] { 4, 5, 6 }, writable: true);
        package.GetField("m_stream", All).SetValue(hidden, hiddenStream);
        package.GetField("m_writer", All).SetValue(hidden, new BinaryWriter(hiddenStream));
        Check(!(bool)Call(patch, "TryWrite", self, hidden), "nonexposable stream kept");
        object alias = Activator.CreateInstance(package);
        package.GetField("m_stream", All).SetValue(alias, package.GetField("m_stream", All).GetValue(self));
        package.GetField("m_writer", All).SetValue(alias, package.GetField("m_writer", All).GetValue(self));
        Check(!(bool)Call(patch, "TryWrite", alias, self), "aliased streams kept");
        object gated = Activator.CreateInstance(package);
        SetConfig("Enabled", false);
        Check((bool)Call(patch, "Prefix", gated, self, true) && ((byte[])bytes.Invoke(gated, null)).Length == 0,
            "master off leaves ordinary nested package write to the original without mutation");
        SetConfig("Enabled", true);
        SetConfig("SchedulerThroughput", 0);
        SetConfig("PayloadReducerStrength", 0);
        SetConfig("CompressionAggression", 0);
        object original = Activator.CreateInstance(package);
        write.Invoke(original, new[] { self });
        Check(!(bool)Call(patch, "Prefix", gated, self, true) &&
            ((byte[])bytes.Invoke(original, null)).SequenceEqual((byte[])bytes.Invoke(gated, null)),
            "nested write remains active with legacy false setting and all networking sliders zero");
        SetConfig("SchedulerThroughput", 35);
        SetConfig("PayloadReducerStrength", 30);
        SetConfig("CompressionAggression", 50);
    }

    private static void FixedOptimizations(object config)
    {
        Type settings = ModType("ModConfig");
        object[] definitions = ((IEnumerable)config.GetType().GetProperty("Keys").GetValue(config)).Cast<object>().ToArray();
        foreach (string name in new[] { "PackageWriteOptimization", "RpcInvokeOptimization", "CreatureSyncReduction" })
        {
            Check(settings.GetField(name, All) == null, name + " individual setting field removed");
            Check(!definitions.Any(d => (string)d.GetType().GetProperty("Key").GetValue(d) == name),
                name + " legacy false entry is not bound or exposed");
        }
        object diagnostics = settings.GetField("SchedulerDiagnostics", All).GetValue(null);
        Check(!(bool)diagnostics.GetType().GetProperty("Value").GetValue(diagnostics), "peer diagnostics remains off by default");
    }

    private sealed class CustomWriter : BinaryWriter
    {
        internal CustomWriter(Stream stream) : base(stream) { }
    }

    private sealed class FakeSender
    {
        public int Cursor;
        public int DelayMs;
        public bool Fail;
        public readonly List<object> Sent = new List<object>();
        public bool Send(object peer, bool flush)
        {
            Sent.Add(peer);
            if (DelayMs > 0) System.Threading.Thread.Sleep(DelayMs);
            if (Fail) throw new InvalidOperationException("test send failure");
            return true;
        }
    }

    private static void Scheduler()
    {
        Type patch = ModType("ZDOManSendSchedulerPatch");
        var peers = new ArrayList(Enumerable.Range(0, 8).Select(i => (object)i).ToArray());
        MethodInfo send = typeof(FakeSender).GetMethod("Send");
        FieldInfo cursor = typeof(FakeSender).GetField("Cursor");
        var sender = new FakeSender();
        Type effective = ModType("EffectiveConfig");
        PropertyInfo budget = effective.GetProperty("SchedulerFrameBudgetMs", All);
        Check(ModType("ModConfig").GetField("SchedulerFrameBudgetMs", All) == null, "frame budget has no separate user setting");
        SetConfig("SchedulerThroughput", 0);
        Check(Convert.ToDouble(budget.GetValue(null)) == 0 && !(bool)effective.GetProperty("SchedulerEnabled", All).GetValue(null), "zero slider disables scheduler and time budget");
        double previousBudget = 0;
        for (int slider = 1; slider <= 100; slider++)
        {
            SetConfig("SchedulerThroughput", slider);
            double currentBudget = Convert.ToDouble(budget.GetValue(null));
            Check(currentBudget > 0 && currentBudget >= previousBudget && currentBudget <= 8.001, "bounded monotonic frame budget at " + slider);
            previousBudget = currentBudget;
        }
        SetConfig("SchedulerThroughput", 35);
        Check(Math.Abs(Convert.ToDouble(budget.GetValue(null)) - 4) < 0.001, "default slider retains four millisecond budget");
        Check((int)Call(patch, "ComputePeerBatchSize", 8) == 4, "default slider retains four-peer count ceiling for eight peers");
        SetConfig("SchedulerThroughput", 100);
        Check(Math.Abs(Convert.ToDouble(budget.GetValue(null)) - 8) < 0.001, "maximum slider retains finite eight millisecond budget");
        Check((int)Call(patch, "ComputePeerBatchSize", 8) == 8, "maximum slider serves all eight peers when budget permits");
        Call(patch, "SendToPeerBatch", sender, send, peers, 0, cursor);
        Check(sender.Sent.Count >= 1 && sender.Sent.Count <= 8 && sender.Sent.SequenceEqual(peers.Cast<object>().Take(sender.Sent.Count)), "fast sends respect count and cursor order within elapsed budget");
        sender.Sent.Clear(); sender.Cursor = 0; sender.DelayMs = 4;
        SetConfig("SchedulerThroughput", 1);
        for (int i = 0; i < peers.Count; i++)
        {
            int before = sender.Sent.Count;
            Call(patch, "SendToPeerBatch", sender, send, peers, sender.Cursor, cursor);
            Check(sender.Sent.Count == before + 1, "budget still services one indivisible send");
        }
        Check(sender.Sent.SequenceEqual(peers.Cast<object>()), "budget round-robin has no skipped or duplicate peers");
        sender.Fail = true;
        bool threw = false;
        try { Call(patch, "SendToPeerBatch", sender, send, peers, 3, cursor); }
        catch (TargetInvocationException) { threw = true; }
        Check(threw && sender.Cursor == 4, "failed send preserves the following peer cursor");
        Type diagnostics = ModType("SchedulerDiagnostics");
        SetConfig("SchedulerDiagnostics", true);
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long second = System.Diagnostics.Stopwatch.Frequency;
        Call(diagnostics, "BeginBatch", peers, now);
        Call(diagnostics, "AfterSend", peers[0], now + second, now + second * 2, false, true);
        var samples = (IDictionary)diagnostics.GetField("Samples", All).GetValue(null);
        object sample = samples[peers[0]];
        Check((int)sample.GetType().GetField("Attempts", All).GetValue(sample) == 1 && (int)sample.GetType().GetField("Sends", All).GetValue(sample) == 0, "empty send attempt is not a packet produced");
        Check((double)sample.GetType().GetField("MaxWaitMs", All).GetValue(sample) == 1000, "first service wait measured from observation");
        Call(diagnostics, "Reset");
        Check(samples.Count == 0, "session reset clears diagnostics");
        Check((bool)Call(ModType("SchedulerSessionResetPatch"), "Prepare"), "original StopAll(bool) reset target");
        sender.Fail = false;
        sender.DelayMs = 0;
        sender.Sent.Clear();
        Call(patch, "SendToPeerBatch", sender, send, peers, 0, cursor);
        int recorded = samples.Values.Cast<object>().Sum(value => (int)value.GetType().GetField("Attempts", All).GetValue(value));
        Check(recorded == sender.Sent.Count && recorded > 0, "enabled diagnostics records actual scheduled attempts");
        sample = samples[sender.Sent[0]];
        Check((long)sample.GetType().GetField("LastAttempt", All).GetValue(sample) > 0 &&
            (long)sample.GetType().GetField("LastSend", All).GetValue(sample) > 0 &&
            (double)sample.GetType().GetField("TotalCostMs", All).GetValue(sample) >= 0,
            "enabled scheduled diagnostics records successful sends and elapsed cost");
        Call(diagnostics, "Reset");
        now = System.Diagnostics.Stopwatch.GetTimestamp();
        Call(diagnostics, "BeginBatch", peers, now);
        Call(diagnostics, "BeforeSend", peers[0]);
        Call(diagnostics, "ObserveQueue", 8123);
        Call(diagnostics, "BeginPhase", 0);
        Call(diagnostics, "EndPhase", 0);
        Call(diagnostics, "CandidateListBuilt", 10);
        Call(diagnostics, "PackageBuilt", 1800, 4, 6);
        Call(diagnostics, "RecordOutcome", "queue-full");
        Call(diagnostics, "RecordAdaptive", peers[0], 48000, 32000, "shrink-pending");
        Call(diagnostics, "AfterSend", peers[0], now, System.Diagnostics.Stopwatch.GetTimestamp(), false, true);
        sample = samples[peers[0]];
        Type sampleType = sample.GetType();
        Check((int)sampleType.GetField("QueueBytes", All).GetValue(sample) == 8123 &&
            (long)sampleType.GetField("Candidates", All).GetValue(sample) == 10 &&
            (long)sampleType.GetField("SentZdos", All).GetValue(sample) == 4 &&
            (long)sampleType.GetField("Remaining", All).GetValue(sample) == 6 &&
            (long)sampleType.GetField("PackageBytes", All).GetValue(sample) == 1800,
            "diagnostic hook observations retain queue, actual package work and deferred candidates separately");
        var outcomes = (IDictionary)sampleType.GetField("Outcomes", All).GetValue(sample);
        var decisions = (IDictionary)sampleType.GetField("Decisions", All).GetValue(sample);
        Check((int)outcomes["queue-full"] == 1 && (int)decisions["shrink-pending"] == 1 &&
            (int)sampleType.GetField("LastCap", All).GetValue(sample) == 48000 &&
            (int)sampleType.GetField("LastWindow", All).GetValue(sample) == 32000,
            "send admission outcomes are separate from adaptive window decisions");
        Call(diagnostics, "EndBatch", 8, 1, 4, true, now, now + second / 100);
        Call(diagnostics, "EndBatch", 8, 4, 4, false, now, now + second / 100);
        Call(diagnostics, "EndBatch", 8, 8, 8, false, now, now + second / 100);
        Check((int)diagnostics.GetField("_budgetStops", All).GetValue(null) == 1 &&
            (int)diagnostics.GetField("_peerLimitStops", All).GetValue(null) == 1 &&
            (int)diagnostics.GetField("_deferred", All).GetValue(null) == 11,
            "time-budget exhaustion differs from peer-count limit and a completed batch");
        long latestAttempt = (long)sampleType.GetField("LastAttempt", All).GetValue(sample);
        Call(diagnostics, "BeginBatch", peers, now + second * 61);
        Check((int)sampleType.GetField("Attempts", All).GetValue(sample) == 0 && outcomes.Count == 0 && decisions.Count == 0 &&
            (long)sampleType.GetField("LastAttempt", All).GetValue(sample) == latestAttempt,
            "60-second reports reset interval counters while preserving service history");
        SetConfig("SchedulerDiagnostics", false);
        Call(patch, "SendToPeerBatch", sender, send, peers, 0, cursor);
        Check(samples.Count == 0, "disabled diagnostics does not accumulate per-send samples");
        SetConfig("SchedulerThroughput", 35);
    }

    private static void SchedulerTranspiler()
    {
        Type patch = ModType("ZDOManSendZDOsQueueLimitTranspiler");
        MethodInfo target = Binding("SendZDOsMethod");
        Check(target.DeclaringType == game.GetType("ZDOMan") && target.IsPrivate && target.ReturnType == typeof(bool), "original private SendZDOs target");
        Check((bool)Call(patch, "Prepare"), "queue window transpiler original target ready");
        Type code = harmony.GetType("HarmonyLib.CodeInstruction");
        Type listType = typeof(List<>).MakeGenericType(code);
        FieldInfo operand = code.GetField("operand"), opcode = code.GetField("opcode");
        MethodInfo read = harmony.GetType("HarmonyLib.PatchProcessor").GetMethod("GetOriginalInstructions", new[] { typeof(MethodBase), typeof(ILGenerator) });
        Func<IList> original = () => (IList)read.Invoke(null, new object[] { target, null });
        Func<IList, object[]> rewrite = input =>
        {
            var method = new DynamicMethod("window_contract", typeof(bool), new[] { target.DeclaringType }.Concat(target.GetParameters().Select(p => p.ParameterType)).ToArray(), typeof(Program), true);
            ILGenerator generator = method.GetILGenerator();
            foreach (LocalVariableInfo local in target.GetMethodBody().LocalVariables) generator.DeclareLocal(local.LocalType, local.IsPinned);
            return ((IEnumerable)Call(patch, "Transpiler", input, generator)).Cast<object>().ToArray();
        };
        Func<object, string> called = c => (operand.GetValue(c) as MethodInfo)?.Name;
        IList inputCodes = original();
        object[] output = rewrite(inputCodes);
        Check(output.Count(c => called(c) == "ForPeer") == 1, "peer window selected once per SendZDOs invocation");
        int helper = Array.FindIndex(output, c => called(c) == "ForPeer");
        Check(helper == 2 && (OpCode)opcode.GetValue(output[0]) == OpCodes.Ldarg_1 &&
            (OpCode)opcode.GetValue(output[1]) == OpCodes.Ldarg_2 &&
            (OpCode)opcode.GetValue(output[helper]) == OpCodes.Call &&
            ((MethodInfo)operand.GetValue(output[helper])).GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(object), typeof(bool) }),
            "peer window selector receives original peer and flush flag");
        Check((OpCode)opcode.GetValue(output[helper + 1]) == OpCodes.Stloc && operand.GetValue(output[helper + 1]) is LocalBuilder, "window cached in new invocation local");
        var window = (LocalBuilder)operand.GetValue(output[helper + 1]);
        Check(window.LocalType == typeof(int) && window.LocalIndex >= target.GetMethodBody().LocalVariables.Count, "window local does not alias original locals");
        Check(output.Count(c => (OpCode)opcode.GetValue(c) == OpCodes.Ldloc && ReferenceEquals(operand.GetValue(c), window)) == 2, "queue guard and package budget reuse the same window");
        Check(!output.Any(c => (OpCode)opcode.GetValue(c) == OpCodes.Ldc_I4 && Equals(operand.GetValue(c), 10240)), "both original queue limit constants replaced");
        Check(output.Count(c => called(c) == "get_ZdoQueueMinPackage") == 1, "minimum package guard retained as effective policy");
        foreach (string damage in new[] { "limit", "minimum", "queue-reader", "budget-subtract" })
        {
            IList damaged = original();
            int index = -1;
            for (int i = 0; i < damaged.Count; i++)
            {
                OpCode op = (OpCode)opcode.GetValue(damaged[i]);
                object arg = operand.GetValue(damaged[i]);
                if ((damage == "limit" && op == OpCodes.Ldc_I4 && Equals(arg, 10240)) ||
                    (damage == "minimum" && op == OpCodes.Ldc_I4 && Equals(arg, 2048)) ||
                    (damage == "queue-reader" && called(damaged[i]) == "GetSendQueueSize") ||
                    (damage == "budget-subtract" && op == OpCodes.Sub))
                { index = i; break; }
            }
            Check(index >= 0, damage + " mutation anchor exists in original body");
            opcode.SetValue(damaged[index], OpCodes.Nop);
            operand.SetValue(damaged[index], null);
            object[] fallback = rewrite(damaged);
            Check(fallback.Length == damaged.Count && fallback.Select((c, i) => ReferenceEquals(c, damaged[i])).All(v => v), "partial queue contract rolls back atomically: " + damage);
        }
    }

    private static void FixedWindowPolicy(object config)
    {
        foreach (string name in new[] { "AdaptiveSendWindow", "AdaptiveWindowState", "TransportTelemetry", "TransportObservation" })
            Check(mod.GetType("SkadiNet." + name, false) != null, "main DLL includes opt-in " + name);
        Type settings = ModType("ModConfig"), effective = ModType("EffectiveConfig");
        object experiment = settings.GetField("ExperimentalAdaptiveSendWindow", All).GetValue(null);
        Check(!(bool)experiment.GetType().GetProperty("Value").GetValue(experiment), "experimental send window defaults off");
        Check(!(bool)effective.GetProperty("AdaptiveSendWindowEnabled", All).GetValue(null), "effective adaptive switch defaults off");
        object definition = experiment.GetType().GetProperty("Definition").GetValue(experiment);
        Check((string)definition.GetType().GetProperty("Section").GetValue(definition) == "Experimental",
            "adaptive option remains separate from the simple throughput slider");
        var definitions = ((IEnumerable)config.GetType().GetProperty("Keys").GetValue(config)).Cast<object>();
        Check(definitions.Count(d => (string)d.GetType().GetProperty("Key").GetValue(d) == "AdaptiveSendWindow") == 1,
            "main config binds one experimental send-window option");
        foreach (string name in new[] { "ExperimentalAdaptiveSendWindow", "SchedulerDiagnostics" })
        {
            object entry = settings.GetField(name, All).GetValue(null);
            object description = entry.GetType().GetProperty("Description").GetValue(entry);
            string text = (string)description.GetType().GetProperty("Description").GetValue(description);
            Check(text.EndsWith(" [Local; Not Synced with Server]", StringComparison.Ordinal), name + " is local rather than server-synchronized");
        }

        Type patch = ModType("ZDOManSendZDOsQueueLimitTranspiler");
        PropertyInfo limit = patch.GetProperty("ZdoQueueLimit", All), minimum = patch.GetProperty("ZdoQueueMinPackage", All);
        try
        {
            foreach (int slider in new[] { 0, 1, 35, 100 })
            {
                SetConfig("Enabled", true);
                SetConfig("SchedulerThroughput", slider);
                int expectedLimit = slider == 0 ? 10240 : (int)effective.GetProperty("ZdoQueueLimitBytes", All).GetValue(null);
                int expectedMinimum = slider == 0 ? 2048 : (int)effective.GetProperty("ZdoQueueMinPackageBytes", All).GetValue(null);
                foreach (bool diagnostics in new[] { false, true })
                {
                    SetConfig("SchedulerDiagnostics", diagnostics);
                    Check((int)limit.GetValue(null) == expectedLimit && (int)minimum.GetValue(null) == expectedMinimum,
                        "fixed queue/minimum follows slider independently of diagnostics: slider=" + slider + " diagnostics=" + diagnostics);
                    foreach (bool adaptive in new[] { false, true })
                    {
                        SetConfig("ExperimentalAdaptiveSendWindow", adaptive);
                        Check((int)Call(ModType("AdaptiveSendWindow"), "ForPeer", new object(), false) == expectedLimit &&
                            (int)Call(ModType("AdaptiveSendWindow"), "ForPeer", new object(), true) == expectedLimit,
                            "no server instance never adapts ordinary or flush calls: slider=" + slider + " diagnostics=" + diagnostics + " adaptive=" + adaptive);
                        Check((bool)effective.GetProperty("AdaptiveSendWindowEnabled", All).GetValue(null) == (adaptive && slider != 0),
                            "effective flag obeys opt-in and scheduler slider: slider=" + slider + " adaptive=" + adaptive);
                    }
                }
                SetConfig("Enabled", false);
                Check((int)limit.GetValue(null) == 10240 && (int)minimum.GetValue(null) == 2048 &&
                    Convert.ToDouble(effective.GetProperty("SchedulerFrameBudgetMs", All).GetValue(null)) == 0,
                    "master off restores original queue/minimum and removes time budget: slider=" + slider);
                Check(!(bool)effective.GetProperty("AdaptiveSendWindowEnabled", All).GetValue(null), "master off disables adaptive policy: slider=" + slider);
            }
        }
        finally
        {
            SetConfig("ExperimentalAdaptiveSendWindow", false);
            SetConfig("SchedulerDiagnostics", false);
            SetConfig("Enabled", true);
            SetConfig("SchedulerThroughput", 35);
        }
    }

    private static readonly Dictionary<object, object> InjectedStatuses = new Dictionary<object, object>();
    private static int injectedReads;
    private static bool throwInjectedStatus;
    private static object ReadInjectedStatus(object socket)
    {
        injectedReads++;
        if (throwInjectedStatus) throw new InvalidOperationException("test transport failure");
        return InjectedStatuses[socket];
    }

    private static void AdaptiveWindowIntegration()
    {
        Type window = ModType("AdaptiveSendWindow"), telemetry = ModType("TransportTelemetry");
        Type socketType = game.GetType("ZSteamSocket");
        Type rawType = telemetry.GetNestedType("RawStatus", All);
        object experiment = ModType("ModConfig").GetField("ExperimentalAdaptiveSendWindow", All).GetValue(null);
        Check(!(bool)experiment.GetType().GetProperty("Value").GetValue(experiment), "adaptive windows are disabled by default");
        object definition = experiment.GetType().GetProperty("Definition").GetValue(experiment);
        Check((string)definition.GetType().GetProperty("Section").GetValue(definition) == "Experimental" &&
            (string)definition.GetType().GetProperty("Key").GetValue(definition) == "AdaptiveSendWindow", "comparison switch is separated into Experimental section");
        Call(telemetry, "ResolveReaders");
        FieldInfo client = telemetry.GetField("_clientStatus", All), server = telemetry.GetField("_gameServerStatus", All);
        object savedClient = client.GetValue(null), savedServer = server.GetValue(null);
        FieldInfo connection = telemetry.GetField("_connection", All);
        var savedConnection = (Func<object, uint>)connection.GetValue(null);
        int connectionReads = 0;
        connection.SetValue(null, new Func<object, uint>(socket => { connectionReads++; return savedConnection(socket); }));
        Check(savedClient != null && telemetry.GetField("_connection", All).GetValue(null) != null, "original Steam status and private connection accessors bind");
        var argument = System.Linq.Expressions.Expression.Parameter(typeof(object), "socket");
        var source = System.Linq.Expressions.Expression.Call(typeof(Program).GetMethod("ReadInjectedStatus", All), argument);
        Delegate injected = System.Linq.Expressions.Expression.Lambda(client.FieldType,
            System.Linq.Expressions.Expression.Convert(source, rawType), argument).Compile();
        client.SetValue(null, injected);
        server.SetValue(null, null);
        FieldInfo instanceField = game.GetType("ZNet").GetField("m_instance", All), roleField = game.GetType("ZNet").GetField("m_isServer", All);
        object savedInstance = instanceField.GetValue(null), savedRole = roleField.GetValue(null);
        instanceField.SetValue(null, FormatterServices.GetUninitializedObject(game.GetType("ZNet")));
        roleField.SetValue(null, true);
        Call(ModType("SchedulerDiagnostics"), "Initialize");
        Call(window, "Initialize");
        try
        {
            SetConfig("Enabled", true);
            SetConfig("SchedulerThroughput", 100);
            SetConfig("SchedulerDiagnostics", false);
            int cap = (int)ModType("EffectiveConfig").GetProperty("ZdoQueueLimitBytes", All).GetValue(null);
            object slow = NewSteamSocket(socketType, 1001), healthy = NewSteamSocket(socketType, 1002);
            InjectedStatuses[slow] = RawStatus(rawType, 200000, 20000f, 0.8f);
            InjectedStatuses[healthy] = RawStatus(rawType, 0, 100000f, 1f);
            object fixedPeer = NewNetworkPeer(slow);
            object fixedZdoPeer = FormatterServices.GetUninitializedObject(Binding("SendZDOsMethod").GetParameters()[0].ParameterType);
            fixedZdoPeer.GetType().GetField("m_peer", All).SetValue(fixedZdoPeer, fixedPeer);
            int defaultReads = injectedReads;
            throwInjectedStatus = true;
            foreach (bool diagnostics in new[] { false, true })
            {
                SetConfig("SchedulerDiagnostics", diagnostics);
                foreach (int slider in new[] { 1, 35, 100 })
                {
                    SetConfig("SchedulerThroughput", slider);
                    int fixedCap = (int)ModType("EffectiveConfig").GetProperty("ZdoQueueLimitBytes", All).GetValue(null);
                    Check((int)Call(window, "ForPeer", fixedZdoPeer, false) == fixedCap &&
                        (int)Call(window, "ForSocket", slow, 8.0) == fixedCap, "fixed window remains slider-based with diagnostics=" + diagnostics + " slider=" + slider);
                }
            }
            Check(injectedReads == defaultReads && connectionReads == 0, "default fixed window never enters transport or private connection readers");
            Check(!WeakTableContains(window, "Windows", slow) && !WeakTableContains(telemetry, "Samples", slow), "default fixed window creates no adaptive or telemetry socket state");
            throwInjectedStatus = false;
            SetConfig("SchedulerThroughput", 100);
            SetConfig("SchedulerDiagnostics", true);
            Type diagnosticType = ModType("SchedulerDiagnostics");
            long observedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            Call(diagnosticType, "BeginBatch", new ArrayList { fixedZdoPeer }, observedAt);
            int diagnosticReads = injectedReads;
            Call(diagnosticType, "BeforeSend", fixedZdoPeer);
            Check(injectedReads == diagnosticReads + 1 && WeakTableContains(telemetry, "Samples", slow),
                "diagnostic-only mode samples the actual original Steam socket");
            var diagnosticSamples = (IDictionary)diagnosticType.GetField("Samples", All).GetValue(null);
            object diagnosticSample = diagnosticSamples[fixedZdoPeer];
            Type sampleType = diagnosticSample.GetType();
            Call(diagnosticType, "BeforeSend", fixedZdoPeer);
            Check(injectedReads == diagnosticReads + 1 &&
                (int)sampleType.GetField("FreshSamples", All).GetValue(diagnosticSample) == 1 &&
                (double)sampleType.GetField("RttTotal", All).GetValue(diagnosticSample) == 100 &&
                (double)sampleType.GetField("OutTotal", All).GetValue(diagnosticSample) == 20000,
                "repeated diagnostic attempts count a shared native sample once in interval averages");
            Check((int)sampleType.GetField("PendingPeak", All).GetValue(diagnosticSample) == 200000 &&
                (int)sampleType.GetField("UnackedPeak", All).GetValue(diagnosticSample) == 1024 &&
                Math.Abs((float)sampleType.GetField("RemoteQualityMin", All).GetValue(diagnosticSample) - 0.8f) < 0.001f,
                "diagnostics keeps pending and unacked extrema separate from remote quality");
            string transportSummary = (string)Call(diagnosticType, "Transport", diagnosticSample, System.Diagnostics.Stopwatch.GetTimestamp());
            Check(transportSummary.Contains("transportFreshSamples=1") && transportSummary.Contains("sampledRttMeanMs=100.0") &&
                transportSummary.Contains("sampledOutMeanBytesPerSec=20000.0") && transportSummary.Contains("sampledPendingPeak=200000") &&
                transportSummary.Contains("sampledUnackedPeak=1024") && transportSummary.Contains("sampledRemoteQualityMin=0.800"),
                "transport report renders measured sample means and extrema without combining queue domains");
            Check((int)Call(window, "ForPeer", fixedZdoPeer, false) == cap && injectedReads == diagnosticReads + 1 &&
                !WeakTableContains(window, "Windows", slow), "diagnostic-only mode preserves fixed window without controller state");
            SetConfig("ExperimentalAdaptiveSendWindow", true);
            Check((int)Call(window, "ForPeer", fixedZdoPeer, false) == cap && injectedReads == diagnosticReads + 1,
                "enabling controller shares the fresh diagnostic sample instead of repeating native status read");
            Call(diagnosticType, "AfterSend", fixedZdoPeer, observedAt, System.Diagnostics.Stopwatch.GetTimestamp(), false, true);
            long lastDiagnosticAttempt = (long)sampleType.GetField("LastAttempt", All).GetValue(diagnosticSample);
            double lastObservationTimestamp = (double)sampleType.GetField("LastObservationTimestamp", All).GetValue(diagnosticSample);
            FieldInfo queueHooks = diagnosticType.GetField("QueueHooksAvailable", All);
            object savedQueueHooks = queueHooks.GetValue(null);
            queueHooks.SetValue(null, false);
            string[] diagnosticLines;
            try { diagnosticLines = CaptureDiagnosticReport(new ArrayList { fixedZdoPeer }, System.Diagnostics.Stopwatch.GetTimestamp()); }
            finally { queueHooks.SetValue(null, savedQueueHooks); }
            string peerLine = diagnosticLines.Single(line => line.StartsWith("[Scheduler] ", StringComparison.Ordinal));
            Check(peerLine.Contains("window=unavailable") && !peerLine.Contains("windowBytes=") && peerLine.Contains("reportedQueueBytes=unavailable"),
                "missing admission hooks render unavailable window and queue instead of zero measurements");
            Check((int)sampleType.GetField("FreshSamples", All).GetValue(diagnosticSample) == 0 &&
                (double)sampleType.GetField("RttTotal", All).GetValue(diagnosticSample) == 0 &&
                (double)sampleType.GetField("OutTotal", All).GetValue(diagnosticSample) == 0 &&
                (int)sampleType.GetField("PendingPeak", All).GetValue(diagnosticSample) == 0 &&
                (float)sampleType.GetField("RemoteQualityMin", All).GetValue(diagnosticSample) == -1 &&
                (double)sampleType.GetField("LastObservationTimestamp", All).GetValue(diagnosticSample) == lastObservationTimestamp &&
                (long)sampleType.GetField("LastAttempt", All).GetValue(diagnosticSample) == lastDiagnosticAttempt,
                "report clears interval transport statistics while preserving sample identity and last service");
            Call(diagnosticType, "BeforeSend", fixedZdoPeer);
            transportSummary = (string)Call(diagnosticType, "Transport", diagnosticSample, System.Diagnostics.Stopwatch.GetTimestamp());
            Check(injectedReads == diagnosticReads + 1 && (int)sampleType.GetField("FreshSamples", All).GetValue(diagnosticSample) == 0 &&
                !transportSummary.Contains("sampledRttMeanMs=") && transportSummary.Contains("rttMs=100.0"),
                "retained last sample remains labelled but is not recounted as a new interval observation");
            object diagnosticRpc = fixedPeer.GetType().GetField("m_rpc", All).GetValue(fixedPeer);
            FieldInfo socketField = diagnosticRpc.GetType().GetField("m_socket", All);
            socketField.SetValue(diagnosticRpc, null);
            try
            {
                Call(diagnosticType, "BeforeSend", fixedZdoPeer);
                transportSummary = (string)Call(diagnosticType, "Transport", diagnosticSample, System.Diagnostics.Stopwatch.GetTimestamp());
                var failures = (IDictionary)sampleType.GetField("ObservationFailures", All).GetValue(diagnosticSample);
                Check((int)failures["fallback-no-socket"] == 1 && transportSummary.Contains("transportFailures=fallback-no-socket:1") &&
                    transportSummary.Contains("observation=unavailable") && !transportSummary.Contains("rttMs="),
                    "unavailable observation reports its reason rather than a zero or previous RTT");
                CaptureDiagnosticReport(new ArrayList { fixedZdoPeer }, System.Diagnostics.Stopwatch.GetTimestamp());
                Check(failures.Count == 0 && (int)sampleType.GetField("ObservationUnavailable", All).GetValue(diagnosticSample) == 0,
                    "report clears unavailable counts and failure reasons for the next interval");
            }
            finally { socketField.SetValue(diagnosticRpc, slow); }
            Call(diagnosticType, "AfterSend", fixedZdoPeer, observedAt, System.Diagnostics.Stopwatch.GetTimestamp(), false, true);
            SetConfig("ExperimentalAdaptiveSendWindow", false);
            SetConfig("SchedulerDiagnostics", false);
            SetConfig("ExperimentalAdaptiveSendWindow", true);
            roleField.SetValue(null, false);
            int beforeClientReads = injectedReads, beforeClientConnections = connectionReads;
            Check((int)Call(window, "ForPeer", fixedZdoPeer, false) == cap && injectedReads == beforeClientReads && connectionReads == beforeClientConnections,
                "client role cannot sample or adapt even with the local experimental flag enabled");
            roleField.SetValue(null, true);
            Check((int)Call(window, "ForSocket", slow, 10.0) == cap, "adaptive wrapper bootstraps at existing slider cap");
            int slowWindow = cap;
            for (int i = 1; i <= 8; i++)
            {
                slowWindow = (int)Call(window, "ForSocket", slow, 10.0 + i);
                Check((int)Call(window, "ForSocket", healthy, 10.0 + i) == cap, "healthy peer window stays independent of congested peer " + i);
            }
            Check(slowWindow >= 10240 && slowWindow < cap, "automatic window backs off with diagnostics disabled");
            SetConfig("SchedulerDiagnostics", true);
            SetConfig("ExperimentalAdaptiveSendWindow", false);
            Check(!WeakTableContains(window, "Windows", slow) && WeakTableContains(telemetry, "Samples", slow), "turning off experiment clears controller while preserving diagnostic transport samples");
            int disabledReads = injectedReads, disabledConnectionReads = connectionReads;
            Check((int)Call(window, "ForPeer", fixedZdoPeer, false) == cap && (int)Call(window, "ForSocket", slow, 18.05) == cap,
                "turning off experiment immediately restores fixed window despite preceding congestion");
            Check(injectedReads == disabledReads && connectionReads == disabledConnectionReads,
                "disabled experiment does not continue connection or telemetry reads");
            SetConfig("ExperimentalAdaptiveSendWindow", true);
            Check((int)Call(window, "ForSocket", slow, 18.05) == cap, "re-enabling experiment starts fresh without old congestion penalty");
            SetConfig("SchedulerThroughput", 1);
            int smallerCap = (int)ModType("EffectiveConfig").GetProperty("ZdoQueueLimitBytes", All).GetValue(null);
            Check((int)Call(window, "ForSocket", slow, 18.1) <= smallerCap, "lower slider immediately caps cached peer window");
            SetConfig("SchedulerThroughput", 100);

            SetSteamConnection(slow, 2001);
            Check((int)Call(window, "ForSocket", slow, 18.2) == cap, "native handle replacement on same socket clears prior adaptation");

            object peer = NewNetworkPeer(slow);
            int reads = injectedReads;
            Check((int)Call(window, "ForPeer", peer, true) == cap && injectedReads == reads, "flush uses common cap without sampling or training");
            object zdoPeer = FormatterServices.GetUninitializedObject(Binding("SendZDOsMethod").GetParameters()[0].ParameterType);
            zdoPeer.GetType().GetField("m_peer", All).SetValue(zdoPeer, peer);
            Check((int)Call(window, "ForPeer", zdoPeer, false) == cap && injectedReads == reads + 1, "ordinary send traverses original ZDOPeer to ZNetPeer to RPC to socket and measures");
            Check((int)Call(window, "ForSocket", new object(), 19.0) == cap, "unknown transport uses existing slider cap");

            Check(WeakTableContains(window, "Windows", slow) && WeakTableContains(telemetry, "Samples", slow), "controller and telemetry retain active socket state");
            Call(ModType("PeerLifecycle"), "ClearDisconnectedPeer", peer);
            Check(!WeakTableContains(window, "Windows", slow) && !WeakTableContains(telemetry, "Samples", slow), "peer disconnect clears controller and telemetry state");
            Check((int)Call(window, "ForSocket", slow, 19.0) == cap, "reconnected socket starts from common cap");

            SetConfig("SchedulerThroughput", 0);
            reads = injectedReads;
            Check((int)Call(window, "ForSocket", slow, 20.0) == 10240 && injectedReads == reads, "zero slider restores vanilla window without measuring");
            Check(!WeakTableContains(window, "Windows", slow) && !WeakTableContains(telemetry, "Samples", slow), "zero slider clears controller and telemetry immediately");
            SetConfig("SchedulerThroughput", 100);
            Check((int)Call(window, "ForSocket", slow, 21.0) == cap, "re-enable starts without previous congestion history");
            SetConfig("Enabled", false);
            reads = injectedReads;
            Check((int)Call(window, "ForSocket", slow, 22.0) == 10240 && injectedReads == reads, "master switch disables adaptation and restores vanilla window");
            Check(!WeakTableContains(window, "Windows", slow) && !WeakTableContains(telemetry, "Samples", slow), "master switch clears peer measurements");
            SetConfig("Enabled", true);
            Call(window, "ForSocket", slow, 23.0);
            Call(ModType("SchedulerSessionResetPatch"), "Prefix");
            Check(!WeakTableContains(window, "Windows", slow) && !WeakTableContains(telemetry, "Samples", slow), "session reset clears peer measurements");
        }
        finally
        {
            SetConfig("ExperimentalAdaptiveSendWindow", false);
            Call(window, "Shutdown");
            Call(ModType("SchedulerDiagnostics"), "Shutdown");
            instanceField.SetValue(null, savedInstance);
            roleField.SetValue(null, savedRole);
            client.SetValue(null, savedClient);
            server.SetValue(null, savedServer);
            connection.SetValue(null, savedConnection);
            throwInjectedStatus = false;
            InjectedStatuses.Clear();
            SetConfig("SchedulerDiagnostics", false);
            SetConfig("Enabled", true);
            SetConfig("SchedulerThroughput", 35);
        }
    }

    private static object NewSteamSocket(Type socketType, uint connectionId)
    {
        object socket = FormatterServices.GetUninitializedObject(socketType);
        SetSteamConnection(socket, connectionId);
        return socket;
    }

    private static readonly List<string> DiagnosticLogLines = new List<string>();

    private static void ReceiveDiagnosticLog(object sender, object args)
    {
        DiagnosticLogLines.Add(Convert.ToString(args.GetType().GetProperty("Data").GetValue(args)));
    }

    private static string[] CaptureDiagnosticReport(IList peers, long now)
    {
        FieldInfo logger = ModType("Plugin").GetField("Log", All);
        object saved = logger.GetValue(null);
        object source = Activator.CreateInstance(logger.FieldType, "SkadiNet.tests.diagnostics");
        EventInfo logEvent = source.GetType().GetEvent("LogEvent", All);
        ParameterInfo[] parameters = logEvent.EventHandlerType.GetMethod("Invoke").GetParameters();
        var sender = System.Linq.Expressions.Expression.Parameter(parameters[0].ParameterType, "sender");
        var args = System.Linq.Expressions.Expression.Parameter(parameters[1].ParameterType, "args");
        Delegate handler = System.Linq.Expressions.Expression.Lambda(logEvent.EventHandlerType,
            System.Linq.Expressions.Expression.Call(typeof(Program).GetMethod("ReceiveDiagnosticLog", All), sender, args), sender, args).Compile();
        logEvent.AddEventHandler(source, handler);
        DiagnosticLogLines.Clear();
        logger.SetValue(null, source);
        try
        {
            Call(ModType("SchedulerDiagnostics"), "Report", peers, now);
            return DiagnosticLogLines.ToArray();
        }
        finally
        {
            logger.SetValue(null, saved);
            logEvent.RemoveEventHandler(source, handler);
            (source as IDisposable)?.Dispose();
        }
    }

    private static void SetSteamConnection(object socket, uint connectionId)
    {
        FieldInfo field = socket.GetType().GetField("m_con", All);
        object connection = Activator.CreateInstance(field.FieldType);
        field.FieldType.GetField("m_HSteamNetConnection", All).SetValue(connection, connectionId);
        field.SetValue(socket, connection);
    }

    private static object NewNetworkPeer(object socket)
    {
        Type netPeerType = game.GetType("ZNetPeer"), rpcType = game.GetType("ZRpc");
        object peer = FormatterServices.GetUninitializedObject(netPeerType), rpc = FormatterServices.GetUninitializedObject(rpcType);
        rpcType.GetField("m_socket", All).SetValue(rpc, socket);
        netPeerType.GetField("m_rpc", All).SetValue(peer, rpc);
        return peer;
    }

    private static object RawStatus(Type type, int pending, float outBytes, float remoteQuality)
    {
        object value = Activator.CreateInstance(type);
        string[] names = { "Success", "Connected", "Ping", "OutBytes", "LocalQuality", "RemoteQuality", "PendingReliable", "PendingUnreliable", "Unacked" };
        object[] values = { true, true, 100, outBytes, 1f, remoteQuality, pending, 0, 1024 };
        for (int i = 0; i < names.Length; i++) type.GetField(names[i], All).SetValue(value, values[i]);
        return value;
    }

    private static bool WeakTableContains(Type owner, string field, object key)
    {
        object table = owner.GetField(field, All).GetValue(null);
        return (bool)table.GetType().GetMethod("TryGetValue").Invoke(table, new[] { key, null });
    }

    private static void Codec()
    {
        Type codec = ModType("ZPackageTools"), package = game.GetType("ZPackage");
        foreach (string field in new[] { "_getArrayReader", "_sizeReader", "_getPosReader" })
            Check(codec.GetField(field, All).GetValue(null) != null, field);
        Check((bool)codec.GetProperty("Ready", All).GetValue(null), "codec bindings");
        byte[] bytes = Enumerable.Repeat((byte)42, 16000).ToArray();
        object raw = Activator.CreateInstance(package, new object[] { bytes });
        object[] compress = { raw, null };
        Check((bool)Call(codec, "TryBuildCompressedPackage", compress), "compress package");
        object[] decode = { compress[1], null };
        Check((bool)Call(codec, "TryDecompressPackage", decode), "decompress package");
        Check(bytes.SequenceEqual((byte[])package.GetMethod("GetArray").Invoke(decode[1], null)), "roundtrip bytes");
        Check(!(bool)Call(codec, "TryBuildCompressedPackage", new object[] { compress[1], null }), "no double compression");
        object tiny = Activator.CreateInstance(package, new object[] { new byte[] { 1, 2, 3 } });
        Check(!(bool)Call(codec, "TryBuildCompressedPackage", new object[] { tiny, null }), "small packet bypass");
        package.GetMethod("SetPos").Invoke(raw, new object[] { 3 });
        Check(!(bool)Call(codec, "TryDecompressPackage", new object[] { raw, null }), "uncompressed passthrough");
        Check((int)package.GetMethod("GetPos").Invoke(raw, null) == 3, "passthrough preserves position");
        byte[] wrapped = (byte[])package.GetMethod("GetArray").Invoke(compress[1], null);
        foreach (var mutation in new[] { new[] { 4, 99 }, new[] { 12, -1 }, new[] { 16, int.MaxValue } })
        {
            byte[] damaged = (byte[])wrapped.Clone();
            Buffer.BlockCopy(BitConverter.GetBytes(mutation[1]), 0, damaged, mutation[0], 4);
            object packet = Activator.CreateInstance(package, new object[] { damaged });
            package.GetMethod("SetPos").Invoke(packet, new object[] { 3 });
            bool rejected = false;
            try { Call(codec, "TryDecompressPackage", new object[] { packet, null }); }
            catch (TargetInvocationException ex) { rejected = ex.InnerException is InvalidDataException; }
            Check(rejected, "invalid compression header rejected at " + mutation[0]);
            Check((int)package.GetMethod("GetPos").Invoke(packet, null) == 3, "failed decode restores position");
        }
    }
}

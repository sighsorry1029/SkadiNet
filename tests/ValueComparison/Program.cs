using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using TextConsole = System.Console;

internal static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static Type[] Types;
    private static string managed, core;
    private static Assembly mod;
    private static Type feature;
    private static int checks, prefixCalls, postfixCalls, equalityCalls;
    private static uint nextId;
    private static Func<long> allocated;
    private static class World
    {
        internal static ZDOMan Manager;
        internal static HashSet<ZDOID> Changes;
        internal static HashSet<ZoneSystem.ChunkIndex>[] Dirty;
    }

    private static int Main(string[] args)
    {
        if (args.Length < 3) return 2;
        managed = args[1]; core = args[2];
        AppDomain.CurrentDomain.AssemblyResolve += new ResolveEventHandler(ResolveAssembly);
        try
        {
            Assembly.LoadFrom(Path.Combine(core, "BepInEx.dll")); Assembly.LoadFrom(Path.Combine(core, "0Harmony.dll"));
            Assembly.LoadFrom(Path.Combine(managed, "UnityEngine.CoreModule.dll")); Assembly.LoadFrom(Path.Combine(managed, "assembly_utils.dll"));
            Assembly.LoadFrom(Path.Combine(managed, "assembly_valheim.dll")); mod = Assembly.LoadFrom(Path.GetFullPath(args[0]));
            return Run(args.Length > 3);
        }
        catch (Exception ex) { TextConsole.Error.WriteLine(ex); return 1; }
    }

    private static Assembly ResolveAssembly(object sender, ResolveEventArgs e)
    {
        foreach (string dir in new[] { managed, core })
        {
            string path = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll");
            if (File.Exists(path)) return Assembly.LoadFrom(path);
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(bool fingerprints)
    {
        Types = new[] { typeof(float), typeof(Vector3), typeof(Quaternion), typeof(int), typeof(long) };
        if (fingerprints)
        {
            foreach (Type type in Types)
            {
                foreach (MethodInfo method in new[] { Target(type), type.GetMethod("Equals", new[] { typeof(object) }), type.GetMethod("Equals", new[] { type }) })
                    TextConsole.WriteLine(type.Name + " " + method + "=" + Call(mod.GetType("SkadiNet.CandidateCacheContract"), "Fingerprint", method));
            }
            int i = 0; foreach (CodeInstruction instruction in PatchProcessor.GetOriginalInstructions(Target(typeof(float)))) TextConsole.WriteLine((i++) + " " + instruction);
            return 0;
        }
        string sandbox = Path.Combine(Path.GetTempPath(), "SkadiNet-value-" + Guid.NewGuid());
        AccessTools.Method(typeof(BepInEx.Paths), "SetExecutablePath").Invoke(null, new object[] {
            Path.Combine(sandbox, "valheim.exe"), Path.Combine(sandbox, "BepInEx"), managed, new[] { core, managed } });
        var config = new ConfigFile(Path.Combine(sandbox, "SkadiNet.cfg"), false) { SaveOnConfigSet = false };
        Call(mod.GetType("SkadiNet.ModConfig"), "Bind", config); Call(mod.GetType("SkadiNet.ReflectionCache"), "Initialize");
        feature = mod.GetType("SkadiNet.ValueComparisonOptimization", true);
        var log = new BepInEx.Logging.ManualLogSource("ValueTest"); log.LogEvent += (s, e) => TextConsole.WriteLine("LOG: " + e.Data);
        mod.GetType("SkadiNet.Plugin").GetField("Log", All).SetValue(null, log);
        allocated = (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread"));
        float[] floats = { 0f, Float(unchecked((int)0x80000000)), 1f, 1.0000001f, -7f, float.NaN,
            Float(0x7fc00001), Float(0x7fc00002), float.PositiveInfinity, float.NegativeInfinity };
        var vectors = floats.Select(f => new Vector3(f, 2f, 3f)).Concat(new[] { new Vector3(1f, float.NaN, 3f) }).ToArray();
        var quaternions = floats.Select(f => new Quaternion(f, 2f, 3f, 4f)).Concat(new[] { new Quaternion(1f, 2f, 3f, float.NaN) }).ToArray();
        int[] ints = { 0, 1, -1, int.MinValue, int.MaxValue }; long[] longs = { 0L, 1L, -1L, long.MinValue, long.MaxValue };
        SetupZdoState();
        var engine = new Harmony("value-test.engine-fixtures");
        engine.Patch(AccessTools.PropertyGetter(typeof(Application), "persistentDataPath"), prefix: new HarmonyMethod(typeof(Program), nameof(FakePath)));
        engine.Patch(AccessTools.PropertyGetter(typeof(Quaternion), "eulerAngles"), prefix: new HarmonyMethod(typeof(Program), nameof(IdentityEuler)));
        engine.Patch(AccessTools.Method(typeof(Vector3), "op_Inequality"), transpiler: new HarmonyMethod(typeof(Program), nameof(IdentityComparison)));
        try
        {
            string[] zdoBaseline = ZdoOutcomes();
            if (Target(typeof(int)) == null)
            {
                Call(feature, "Install");
                Check(!Harmony.HasAnyPatches("sighsorry.SkadiNet.value-comparison"), "game-owned value comparisons have no mod detours");
                Check(ZdoOutcomes().SequenceEqual(zdoBaseline), "native ZDO.Set revisions, dirty markers and wire bytes");
                TextConsole.WriteLine("PASS: " + checks + " native comparison assertions.");
                return 0;
            }
            string[][] baseline = { Matrix(floats), Matrix(vectors), Matrix(quaternions), Matrix(ints), Matrix(longs) };
            long[] originalBytes = MeasureAll("unpatched original");
            Call(feature, "Install");
            foreach (Type type in Types) Check(Enabled(type), "installed " + type);
            string[][] optimized = { Matrix(floats), Matrix(vectors), Matrix(quaternions), Matrix(ints), Matrix(longs) };
            for (int i = 0; i < baseline.Length; i++) Check(baseline[i].SequenceEqual(optimized[i]), "dictionary bool/order/bits " + Types[i]);
            Check(ZdoOutcomes().SequenceEqual(zdoBaseline), "ZDO.Set revision/client-change/dirty/wire bytes, persistent/transient/server/client");
            Type writer = mod.GetType("SkadiNet.SerializeWriterOptimization", true);
            try
            {
                Call(writer, "Install"); Check((bool)Call(writer, "CanOptimize"), "writer optimization composes with value comparisons");
                Check(ZdoOutcomes().SequenceEqual(zdoBaseline), "composed writer/ZDO.Set revision/dirty/wire outcomes");
            }
            finally { Call(writer, "Shutdown"); }
            long[] optimizedBytes = MeasureAll("master ON, including hook gate");
            for (int i = 0; i < Types.Length; i++) Check(originalBytes[i] > 0 && optimizedBytes[i] == 0, "boxing removed " + Types[i]);
            Spillover(); Contracts(); ForeignHooks();
            SetMaster(false); foreach (Type type in Types) Check(!Enabled(type), "master OFF " + type);
            long[] disabledBytes = MeasureAll("master OFF boxed fallback");
            Check(disabledBytes.SequenceEqual(originalBytes), "master OFF restores original per-call boxing");
            Check(Matrix(floats).SequenceEqual(baseline[0]) && ZdoOutcomes().SequenceEqual(zdoBaseline), "master OFF original outcomes");
            SetMaster(true); foreach (Type type in Types) Check(Enabled(type), "master ON resumes " + type);
            Call(feature, "Shutdown");
            foreach (Type type in Types) Check(!Enabled(type) && !(Harmony.GetPatchInfo(Target(type))?.Owners.Contains("sighsorry.SkadiNet.value-comparison") ?? false), "shutdown " + type);
            Check(Matrix(floats).SequenceEqual(baseline[0]) && ZdoOutcomes().SequenceEqual(zdoBaseline), "shutdown restores original outcomes");
            EarlyHooks();
            Call(feature, "Install"); foreach (Type type in Types) Check(Enabled(type), "clean reinstall " + type);
            Check(Matrix(vectors).SequenceEqual(baseline[1]), "reinstall exact Vector3 equality");
            TextConsole.WriteLine("PASS: " + checks + " assertions; original utils=" + typeof(BinarySearchDictionary<,>).Module.ModuleVersionId);
            TextConsole.WriteLine("Original DLLs; actual dictionary/ZDO.Set/revision/dirty/package paths. Identity Euler/comparison engine fixtures only; no Unity world or live networking.");
            return 0;
        }
        finally { Call(feature, "Shutdown"); engine.UnpatchSelf(); }
    }

    private static float Float(int bits) => BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
    private static string[] Matrix<T>(T[] values)
    {
        var outcomes = new List<string>();
        foreach (T a in values) foreach (T b in values)
        {
            var map = new BinarySearchDictionary<int, T>();
            bool first = map.SetValue(5, a), second = map.SetValue(5, b), before = map.SetValue(-5, a), after = map.SetValue(25, b);
            outcomes.Add(first + ":" + second + ":" + before + ":" + after + ":" + map.Count + ":" + Bits(map[-5]) + ":" + Bits(map[5]) + ":" + Bits(map[25]));
            Check(map.Count == 3 && map.Select(pair => pair.Key).SequenceEqual(new[] { -5, 5, 25 }), "sorted insertion " + typeof(T));
        }
        return outcomes.ToArray();
    }
    private static string Bits(object value)
    {
        if (value is float f) return BitConverter.ToInt32(BitConverter.GetBytes(f), 0).ToString("X8");
        if (value is Vector3 v) return Bits(v.x) + Bits(v.y) + Bits(v.z);
        if (value is Quaternion q) return Bits(q.x) + Bits(q.y) + Bits(q.z) + Bits(q.w);
        return value.ToString();
    }
    private static bool Enabled(Type type) => (bool)feature.GetMethod("CanOptimize", All).MakeGenericMethod(type).Invoke(null, null);
    private static void SetMaster(bool value)
    {
        object entry = mod.GetType("SkadiNet.ModConfig").GetField("Enabled", All).GetValue(null);
        entry.GetType().GetProperty("Value").SetValue(entry, value);
    }
    private static long[] MeasureAll(string mode) => new[] { Measure(mode, 2f), Measure(mode, new Vector3(1, 2, 3)),
        Measure(mode, new Quaternion(1, 2, 3, 4)), Measure(mode, 2), Measure(mode, 2L) };
    private static long Measure<T>(string mode, T value)
    {
        var map = new BinarySearchDictionary<int, T>(); map.SetValue(1, value);
        for (int i = 0; i < 1000; i++) map.SetValue(1, value);
        var times = new List<double>(); long bytes = 0; const int count = 100000;
        for (int pass = 0; pass < 5; pass++)
        {
            var watch = new Stopwatch(); long before = allocated(); watch.Start();
            for (int i = 0; i < count; i++) map.SetValue(1, value);
            watch.Stop(); bytes = allocated() - before; times.Add(watch.Elapsed.TotalMilliseconds);
        }
        times.Sort(); TextConsole.WriteLine(mode + " " + typeof(T).Name + ": " + bytes + " B / " + times[2].ToString("F3") + " ms per " + count + " calls (median 5)");
        return bytes;
    }
    private static void Spillover()
    {
        var otherKey = new BinarySearchDictionary<long, int>();
        Check(otherKey.SetValue(1, 7) && !otherKey.SetValue(1, 7) && otherKey.SetValue(1, 8), "other key value semantics");
        var strings = new BinarySearchDictionary<int, string>();
        Check(strings.SetValue(1, "x") && !strings.SetValue(1, new string(new[] { 'x' })) && strings.SetValue(1, "y"), "string value semantics");
        var arrays = new BinarySearchDictionary<int, byte[]>(); byte[] one = { 1 }, two = { 1 };
        Check(arrays.SetValue(1, one) && !arrays.SetValue(1, one) && arrays.SetValue(1, two), "array reference semantics");
        foreach (Type type in new[] { typeof(BinarySearchDictionary<long, int>), typeof(BinarySearchDictionary<int, string>), typeof(BinarySearchDictionary<int, byte[]>) })
            Check(Harmony.GetPatchInfo(type.GetMethod("SetValue")) == null, "no spillover hook " + type);
    }
    private static void Contracts()
    {
        foreach (string damage in new[] { "missing", "operand", "stack", "branch", "interior-label", "duplicate", "exception" })
        {
            var generator = new DynamicMethod("contract", typeof(void), Type.EmptyTypes).GetILGenerator();
            var code = PatchProcessor.GetOriginalInstructions(Target(typeof(float)), generator);
            int at = code.FindIndex(c => c.opcode == OpCodes.Box);
            switch (damage)
            {
                case "missing": code[at].opcode = OpCodes.Nop; break;
                case "operand": code[at + 1].operand = typeof(int); break;
                case "stack": code[at - 1].opcode = OpCodes.Ldarg_1; break;
                case "branch": code[at + 3].opcode = OpCodes.Brtrue; break;
                case "interior-label": code[at + 1].labels.Add(generator.DefineLabel()); break;
                case "duplicate": code.AddRange(code.Skip(at).Take(3).Select(c => new CodeInstruction(c)).ToArray()); break;
                case "exception": code[at].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock)); break;
            }
            var result = ((IEnumerable<CodeInstruction>)Call(feature, "Transpile", code, Target(typeof(float)))).ToList();
            Check(result.Count == code.Count && result.Zip(code, ReferenceEquals).All(v => v), "malformed contract retained atomically: " + damage);
        }
    }
    private static void ForeignHooks()
    {
        var hook = new Harmony("value-test.late");
        try
        {
            hook.Patch(Target(typeof(int)), prefix: new HarmonyMethod(typeof(Program), nameof(Prefix)), postfix: new HarmonyMethod(typeof(Program), nameof(Postfix)));
            var map = new BinarySearchDictionary<int, int>(); prefixCalls = postfixCalls = 0;
            map.SetValue(1, 7); Check(!map.SetValue(1, 7), "late prefix/postfix preserve value");
            Check(prefixCalls == 2 && postfixCalls == 2 && Enabled(typeof(int)), "late prefix/postfix preserved");
            hook.UnpatchSelf();
            foreach (int priority in new[] { Priority.First, Priority.Last })
            {
                hook.Patch(Target(typeof(int)), transpiler: new HarmonyMethod(typeof(Program), nameof(ChangeFirstComparison)) {
                    priority = priority, after = priority == Priority.Last ? new[] { "sighsorry.SkadiNet.value-comparison" } : null });
                map = new BinarySearchDictionary<int, int>(); map.SetValue(1, 7);
                Check(map.SetValue(1, 7), "late first-match transpiler finds live original comparison priority " + priority);
                hook.UnpatchSelf(); Check(!map.SetValue(1, 7), "external removal resumes comparison " + priority);
            }
            MethodInfo boxed = typeof(Vector3).GetMethod("Equals", new[] { typeof(object) });
            var vectors = new BinarySearchDictionary<int, Vector3>(); var v = new Vector3(1, 2, 3);
            vectors.SetValue(1, v); vectors.SetValue(1, v); // JIT fast and fallback paths before a late hook.
            SetMaster(false); vectors.SetValue(1, v); SetMaster(true);
            hook.Patch(boxed, prefix: new HarmonyMethod(typeof(Program), nameof(EqualityOverride)));
            equalityCalls = 0; Check(!Enabled(typeof(Vector3)), "late object.Equals hook disables direct typed comparison");
            Check(vectors.SetValue(1, v) && equalityCalls > 0, "late object.Equals hook observed after both paths were JITted");
            hook.UnpatchSelf(); Check(Enabled(typeof(Vector3)) && !vectors.SetValue(1, v), "object.Equals unpatch resumes typed comparison");
            MethodInfo typed = typeof(Vector3).GetMethod("Equals", new[] { typeof(Vector3) });
            hook.Patch(typed, prefix: new HarmonyMethod(typeof(Program), nameof(EqualityOverride)));
            Check(!Enabled(typeof(Vector3)), "late typed Equals hook disables direct typed comparison");
            SetMaster(false); bool originalFallback = vectors.SetValue(1, v);
            SetMaster(true); Check(vectors.SetValue(1, v) == originalFallback, "typed hook uses identical boxed fallback for master ON/OFF");
            hook.UnpatchSelf(); Check(Enabled(typeof(Vector3)) && !vectors.SetValue(1, v), "typed Equals unpatch resumes comparison");
        }
        finally { hook.UnpatchSelf(); }
    }
    private static void EarlyHooks()
    {
        var hook = new Harmony("value-test.early");
        try
        {
            hook.Patch(Target(typeof(int)), prefix: new HarmonyMethod(typeof(Program), nameof(Prefix)), postfix: new HarmonyMethod(typeof(Program), nameof(Postfix)));
            hook.Patch(Target(typeof(long)), transpiler: new HarmonyMethod(typeof(Program), nameof(ChangeFirstComparison)));
            hook.Patch(typeof(Vector3).GetMethod("Equals", new[] { typeof(object) }), prefix: new HarmonyMethod(typeof(Program), nameof(EqualityOverride)));
            Call(feature, "Install");
            var ints = new BinarySearchDictionary<int, int>(); prefixCalls = postfixCalls = 0;
            ints.SetValue(1, 1); Check(!ints.SetValue(1, 1) && prefixCalls == 2 && postfixCalls == 2, "preexisting wrapping hooks preserved");
            var longs = new BinarySearchDictionary<int, long>(); longs.SetValue(1, 1); Check(longs.SetValue(1, 1), "preexisting body writer preserved");
            var vectors = new BinarySearchDictionary<int, Vector3>(); vectors.SetValue(1, Vector3.zero); equalityCalls = 0;
            Check(vectors.SetValue(1, Vector3.zero) && equalityCalls > 0 && !Enabled(typeof(Vector3)), "preexisting object equality hook preserved");
            Call(feature, "Shutdown");
            Check(Harmony.GetPatchInfo(Target(typeof(int))).Owners.Contains("value-test.early"), "shutdown retains foreign owner");
        }
        finally { Call(feature, "Shutdown"); hook.UnpatchSelf(); }
    }
    private static void Prefix() => prefixCalls++;
    private static void Postfix() => postfixCalls++;
    private static bool EqualityOverride(ref bool __result) { equalityCalls++; __result = false; return false; }
    private static IEnumerable<CodeInstruction> ChangeFirstComparison(IEnumerable<CodeInstruction> source)
    {
        var code = source.Select(c => new CodeInstruction(c)).ToList();
        int at = code.FindIndex(c => c.opcode == OpCodes.Box);
        if (at < 0 || code[at + 1].opcode != OpCodes.Constrained || code[at + 2].opcode != OpCodes.Callvirt)
            throw new InvalidOperationException("Foreign first-match transpiler could not find original boxed equality.");
        // Consume the boxed result and force changed=true through original storage.
        code.Insert(at + 3, new CodeInstruction(OpCodes.Pop)); code.Insert(at + 4, new CodeInstruction(OpCodes.Ldc_I4_0));
        return code;
    }

    private static void SetupZdoState()
    {
        object net = FormatterServices.GetUninitializedObject(typeof(ZNet)); typeof(ZNet).GetField("m_instance", All).SetValue(null, net);
        World.Manager = (ZDOMan)FormatterServices.GetUninitializedObject(typeof(ZDOMan));
        typeof(ZDOMan).GetField("s_instance", All).SetValue(null, World.Manager);
        World.Changes = new HashSet<ZDOID>(); typeof(ZDOMan).GetField("m_clientChangeQueue", All).SetValue(World.Manager, World.Changes);
        World.Dirty = new[] { new HashSet<ZoneSystem.ChunkIndex>(), new HashSet<ZoneSystem.ChunkIndex>() };
        typeof(ZDOMan).GetField("m_dirtyChunks", All).SetValue(World.Manager, World.Dirty);
    }
    private static string[] ZdoOutcomes()
    {
        var outcomes = new List<string>();
        foreach (bool server in new[] { false, true }) foreach (bool persistent in new[] { false, true })
        {
            typeof(ZNet).GetField("m_isServer", All).SetValue(null, server);
            AddZdoPairs(outcomes, persistent, (z, k, v) => z.Set(k, v), new[] { 0f, Float(unchecked((int)0x80000000)), float.NaN, Float(0x7fc00001), 1f, 1.0000001f });
            AddZdoPairs(outcomes, persistent, (z, k, v) => z.Set(k, v), new[] { Vector3.zero, new Vector3(Float(unchecked((int)0x80000000)), 0, 0), new Vector3(float.NaN, 0, 0), new Vector3(1, 2, 3), new Vector3(1.0000001f, 2, 3) });
            AddZdoPairs(outcomes, persistent, (z, k, v) => z.Set(k, v), new[] { new Quaternion(0, 0, 0, 1), new Quaternion(Float(unchecked((int)0x80000000)), 0, 0, 1), new Quaternion(float.NaN, 0, 0, 1), new Quaternion(Float(0x7fc00001), 0, 0, 1) });
            AddZdoPairs(outcomes, persistent, (z, k, v) => z.Set(k, v), new[] { 0, int.MinValue, int.MaxValue });
            AddZdoPairs(outcomes, persistent, (z, k, v) => z.Set(k, v), new[] { 0L, long.MinValue, long.MaxValue });
        }
        return outcomes.ToArray();
    }
    private static void AddZdoPairs<T>(List<string> outcomes, bool persistent, Action<ZDO, int, T> set, T[] values)
    {
        var changes = World.Changes; var dirty = World.Dirty;
        foreach (T a in values) foreach (T b in values)
        {
            var z = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO)); z.m_uid = new ZDOID(921234, ++nextId); z.Persistent = persistent;
            typeof(ZDO).GetField("m_prefab", All).SetValue(z, 1234);
            set(z, 17, a); changes.Clear(); dirty[0].Clear(); dirty[1].Clear();
            set(z, 17, b);
            var package = new ZPackage(); z.Serialize(package);
            outcomes.Add(z.DataRevision + ":" + changes.Contains(z.m_uid) + ":" + dirty[0].Count + ":" + dirty[1].Count + ":" + Convert.ToBase64String(package.GetArray()));
            bool changed = !a.Equals((object)b);
            Check(z.DataRevision == (changed ? 2U : 1U), "actual ZDO revision " + typeof(T));
            bool server = (bool)typeof(ZNet).GetField("m_isServer", All).GetValue(null);
            Check(changes.Contains(z.m_uid) == (changed && !server), "actual client change queue " + typeof(T));
            Check((dirty[0].Count > 0) == (changed && persistent), "actual persistent dirty chunks " + typeof(T));
        }
    }
    // Standalone Mono has no Unity native Quaternion Euler call. Both baseline and
    // optimized serialization receive the same identity Euler input; target equality
    // overloads and dictionary/ZDO revision/dirty methods are never stubbed.
    private static bool IdentityEuler(ref Vector3 __result) { __result = Vector3.zero; return false; }
    private static bool FakePath(ref string __result) { __result = Path.GetTempPath(); return false; }
    private static IEnumerable<CodeInstruction> IdentityComparison(IEnumerable<CodeInstruction> source) => new[] {
        new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Program), nameof(NonzeroRotation))), new CodeInstruction(OpCodes.Ret) };
    private static bool NonzeroRotation(Vector3 value) => value.x * value.x + value.y * value.y + value.z * value.z >= 9.99999944E-11f;

    private static MethodInfo Target(Type type) => typeof(BinarySearchDictionary<,>).MakeGenericType(typeof(int), type).GetMethod("SetValue");
    private static object Call(Type type, string name, params object[] args) => type.GetMethod(name, All).Invoke(null, args);
    private static void Check(bool condition, string message) { checks++; if (!condition) throw new Exception(message); }
}

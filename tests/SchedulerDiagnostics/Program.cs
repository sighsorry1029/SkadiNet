using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

internal static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static string managed, core;
    private static Assembly mod, game, harmony;
    private static Type codeType;
    private static FieldInfo operand, opcode, labels, blocks;
    private static MethodInfo read;
    private static int checks;

    private static int Main(string[] args)
    {
        if (args.Length != 3) { Console.Error.WriteLine("SchedulerDiagnostics <SkadiNet.dll> <original Managed> <BepInEx core>"); return 2; }
        managed = Path.GetFullPath(args[1]); core = Path.GetFullPath(args[2]);
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        try
        {
            Assembly bep = Load(Path.Combine(core, "BepInEx.dll"));
            string sandbox = Path.Combine(Path.GetTempPath(), "SkadiNet-diagnostic-contract-" + Guid.NewGuid());
            bep.GetType("BepInEx.Paths").GetMethod("SetExecutablePath", All).Invoke(null,
                new object[] { Path.Combine(sandbox, "valheim.exe"), Path.Combine(sandbox, "BepInEx"), managed, new[] { core, managed } });
            harmony = Load(Path.Combine(core, "0Harmony.dll"));
            Load(Path.Combine(managed, "UnityEngine.CoreModule.dll"));
            Load(Path.Combine(managed, "assembly_utils.dll"));
            game = Load(Path.Combine(managed, "assembly_valheim.dll"));
            mod = Load(Path.GetFullPath(args[0]));
            object config = Activator.CreateInstance(bep.GetType("BepInEx.Configuration.ConfigFile"), new object[] { Path.Combine(sandbox, "SkadiNet.cfg"), false });
            config.GetType().GetProperty("SaveOnConfigSet").SetValue(config, false);
            Call(ModType("ModConfig"), "Bind", config);
            Call(ModType("ReflectionCache"), "Initialize");
            codeType = harmony.GetType("HarmonyLib.CodeInstruction");
            operand = codeType.GetField("operand"); opcode = codeType.GetField("opcode");
            labels = codeType.GetField("labels"); blocks = codeType.GetField("blocks");
            read = harmony.GetType("HarmonyLib.PatchProcessor").GetMethod("GetOriginalInstructions", new[] { typeof(MethodBase), typeof(ILGenerator) });
            SendContract();
            CandidateContract();
            PackageBoundaries();
            Console.WriteLine("PASS: " + checks + " assertions; original MVID=" + game.ManifestModule.ModuleVersionId);
            Console.WriteLine("Original-IL contracts, atomic rejection, queue-transpiler ordering and Dungeon filter timing boundaries. No Unity world or live network execution.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void SendContract()
    {
        Type patch = ModType("SchedulerSendDiagnosticsPatch");
        MethodInfo target = Binding("SendZDOsMethod");
        Check(target.IsPrivate && target.DeclaringType.Assembly == game, "original private sender target");
        Check((bool)Call(patch, "Prepare"), "sender metadata contract prepares");
        IList original = Original(target);
        string[] snapshot = Snapshot(original);
        IList instrumented = Rewrite(patch, original);
        Check(Available("SendDetailHooksAvailable"), "original sender detail coverage available");
        Check(instrumented.Count > original.Count && snapshot.SequenceEqual(Snapshot(original)), "successful rewrite leaves original instruction metadata intact");
        Check(Calls(instrumented, "CandidatesBuilt") == 1 && Calls(instrumented, "PackageComplete") == 1, "one candidate and one package boundary per attempt");
        Check(Calls(instrumented, "BeginPhase") == 3 && Calls(instrumented, "EndPhase") == 1, "bounded candidate/package/RPC timing calls, no per-ZDO clock");
        Check(Calls(instrumented, "CreateSyncList") == 1 && Calls(instrumented, "Serialize") == 1 && Calls(instrumented, "Invoke") == 1,
            "original candidate, serialization and RPC calls preserved");
        Check(Calls(instrumented, "GetSendQueueSize") == 1, "detail patch adds no queue query");
        int noChange = Index(instrumented, c => Op(c) == OpCodes.Ldstr && Equals(operand.GetValue(c), "no-changes"));
        Check(noChange >= 0 && Called(instrumented[noChange + 1]) == "RecordOutcome" && Op(instrumented[noChange + 3]) == OpCodes.Ret,
            "no-change marker belongs to original false return");
        int packageCtor = Index(instrumented, c => Op(c) == OpCodes.Newobj && (operand.GetValue(c) as ConstructorInfo)?.DeclaringType.Name == "ZPackage");
        Check(packageCtor > 1 && Called(instrumented[packageCtor - 1]) == "BeginPhase" && ((IList)labels.GetValue(instrumented[packageCtor - 2])).Count > 0 &&
            ((IList)labels.GetValue(instrumented[packageCtor])).Count == 0, "package-entry branches include the diagnostic start boundary");
        foreach (bool diagnosticFirst in new[] { false, true })
        {
            IList input = Original(target);
            if (diagnosticFirst) input = Rewrite(patch, input);
            input = QueueRewrite(input, target);
            if (!diagnosticFirst) input = Rewrite(patch, input);
            Check(Available("SendDetailHooksAvailable") && Calls(input, "ForPeer") == 1 && Calls(input, "CandidatesBuilt") == 1 && Calls(input, "GetSendQueueSize") == 1,
                "queue and detail transpilers coexist in order diagnosticFirst=" + diagnosticFirst);
        }
        foreach (string damage in new[] { "candidate-call", "no-change-condition", "sent-counter", "serialize-call", "sentinel", "rpc-name", "duplicate-candidate" })
        {
            IList input = Original(target);
            int create = Index(input, c => Called(c) == "CreateSyncList");
            int index;
            switch (damage)
            {
                case "candidate-call": index = create; break;
                case "no-change-condition":
                    index = Index(input, c => input.IndexOf(c) > create && (Op(c) == OpCodes.Brtrue || Op(c) == OpCodes.Brtrue_S));
                    opcode.SetValue(input[index], OpCodes.Brfalse_S);
                    break;
                case "sent-counter": index = Index(input, c => Op(c) == OpCodes.Stfld && (operand.GetValue(c) as FieldInfo)?.Name == "m_zdosSent"); break;
                case "serialize-call": index = Index(input, c => Called(c) == "Serialize"); break;
                case "sentinel": index = Index(input, c => Op(c) == OpCodes.Ldsfld && (operand.GetValue(c) as FieldInfo)?.Name == "None"); break;
                case "rpc-name": index = Index(input, c => Op(c) == OpCodes.Ldstr && Equals(operand.GetValue(c), "ZDOData")); operand.SetValue(input[index], "OtherData"); break;
                default: index = create; input.Add(input[create]); break;
            }
            Check(index >= 0, "mutation anchor exists: " + damage);
            if (damage == "candidate-call" || damage == "sent-counter" || damage == "serialize-call" || damage == "sentinel")
            { opcode.SetValue(input[index], OpCodes.Nop); operand.SetValue(input[index], null); }
            IList result = Rewrite(patch, input);
            Check(!Available("SendDetailHooksAvailable") && SameObjects(result, input), "changed sender contract rolls back atomically: " + damage);
        }
        Rewrite(patch, Original(target));
    }

    private static void CandidateContract()
    {
        MethodInfo target = Binding("ZDOManCreateSyncListMethod");
        Type patch = ModType("SchedulerCandidateDiagnosticsPatch");
        Check(target.IsPrivate && target.DeclaringType.Assembly == game, "original private candidate target");
        IList input = Original(target);
        string[] snapshot = Snapshot(input);
        IList result = Rewrite(patch, input);
        Check(Available("CandidateHooksAvailable") && Calls(result, "BeginPhase") == 2 && Calls(result, "EndPhase") == 2,
            "one gather and one sort timer pair");
        Check(snapshot.SequenceEqual(Snapshot(input)), "candidate rewrite leaves original metadata intact");
        Call(ModType("DungeonLayerFilter"), "Initialize");
        Type dungeon = ModType("DungeonLayerCreateSyncListPatch");
        Check((bool)Call(dungeon, "Prepare"), "existing dungeon candidate contract prepares");
        result = Rewrite(patch, Rewrite(dungeon, Original(target)));
        int gather = Index(result, c => Called(c) == "FindSectorObjects");
        int filter = Index(result, c => Called(c) == "FilterServerCandidates");
        int sort = Index(result, c => Called(c) == "ServerSortSendZDOS");
        int prioritize = Index(result, c => Called(c) == "PrioritizeAlwaysSend");
        int force = Index(result, c => Called(c) == "AddForceSendZdos");
        Check(Available("CandidateHooksAvailable") && gather < filter && filter < sort && sort < prioritize && prioritize < force,
            "existing Dungeon filter, priority and forced send order preserved");
        Check(Called(result[gather + 2]) == "EndPhase" && gather + 2 < filter && Called(result[sort + 2]) == "EndPhase" && sort + 2 < prioritize,
            "gather/sort finish before Dungeon filter/prioritizer costs");
        foreach (string method in new[] { "FindSectorObjects", "ServerSortSendZDOS" })
        {
            input = Original(target);
            int index = Index(input, c => Called(c) == method);
            opcode.SetValue(input[index], OpCodes.Nop); operand.SetValue(input[index], null);
            Check(SameObjects(Rewrite(patch, input), input) && !Available("CandidateHooksAvailable"), "missing candidate phase rejects atomically: " + method);
            input = Original(target);
            input.Add(input[Index(input, c => Called(c) == method)]);
            Check(SameObjects(Rewrite(patch, input), input) && !Available("CandidateHooksAvailable"), "ambiguous candidate phase rejects atomically: " + method);
        }
        Rewrite(patch, Original(target));
        Call(ModType("DungeonLayerFilter"), "Shutdown");
    }

    private static void PackageBoundaries()
    {
        Type diagnostics = ModType("SchedulerDiagnostics"), patch = ModType("SchedulerSendDiagnosticsPatch");
        FieldInfo current = diagnostics.GetField("_current", All);
        object sample = Activator.CreateInstance(current.FieldType, true);
        Func<string, long> metric = name => Convert.ToInt64(sample.GetType().GetField(name, All).GetValue(sample));
        current.SetValue(null, sample);
        try
        {
            Call(diagnostics, "BeginPhase", 0);
            Call(patch, "CandidatesBuilt", new ArrayList { 1, 2, 3, 4, 5 }, int.MaxValue - 1);
            Check(metric("CandidateSamples") == 1 && metric("Candidates") == 5, "candidate boundary records complete final list count");
            Type packageType = (Type)ModType("ReflectionCache").GetField("ZPackageType", All).GetValue(null);
            object package = Activator.CreateInstance(packageType);
            packageType.GetMethod("Write", new[] { typeof(int) }).Invoke(package, new object[] { 123 });
            int bytes = (int)packageType.GetMethod("Size", Type.EmptyTypes).Invoke(package, null);
            Call(diagnostics, "BeginPhase", 3);
            Call(patch, "PackageComplete", package, int.MinValue);
            Check(metric("SentZdos") == 2 && metric("Remaining") == 3 && metric("PackageSamples") == 1,
                "original sent counter delta handles natural integer wrap and tracks remaining candidates");
            Check(metric("PackageBytes") == bytes && bytes > 0, "recorded package bytes use original ZPackage.Size before compression");
            Call(patch, "PackageComplete", new object(), int.MinValue);
            Check(metric("PackageSamples") == 1, "invalid package accessor cannot interrupt sender or report invented bytes");
            Call(patch, "PackageComplete", package, int.MinValue + 20);
            Check(metric("PackageSamples") == 1, "counter deltas beyond candidate count are not reported as workload");
            current.SetValue(null, null);
            Call(patch, "CandidatesBuilt", new ThrowingList(), 0);
            Call(patch, "PackageComplete", new object(), 0);
            Check(metric("CandidateSamples") == 1 && metric("PackageSamples") == 1,
                "inactive helpers skip list reads, package access and accumulation");
        }
        finally { current.SetValue(null, null); }
    }

    private sealed class ThrowingList : ArrayList
    {
        public override int Count => throw new InvalidOperationException("Inactive diagnostics must not read the list.");
    }

    private static IList QueueRewrite(IList input, MethodInfo target)
    {
        var method = new DynamicMethod("diagnostic_queue_contract", typeof(bool), new[] { target.DeclaringType }.Concat(target.GetParameters().Select(p => p.ParameterType)).ToArray(), typeof(Program), true);
        ILGenerator generator = method.GetILGenerator();
        foreach (LocalVariableInfo local in target.GetMethodBody().LocalVariables) generator.DeclareLocal(local.LocalType, local.IsPinned);
        return ToList((IEnumerable)Call(ModType("ZDOManSendZDOsQueueLimitTranspiler"), "Transpiler", input, generator));
    }
    private static IList Rewrite(Type patch, IList input) => ToList((IEnumerable)Call(patch, "Transpiler", input));
    private static IList ToList(IEnumerable input) { var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(codeType)); foreach (object item in input) list.Add(item); return list; }
    private static IList Original(MethodInfo method) => (IList)read.Invoke(null, new object[] { method, null });
    private static string[] Snapshot(IList input) => input.Cast<object>().Select(c => Op(c) + ":" + operand.GetValue(c) + ":" + ((IList)labels.GetValue(c)).Count + ":" + ((IList)blocks.GetValue(c)).Count).ToArray();
    private static bool SameObjects(IList a, IList b) => a.Count == b.Count && a.Cast<object>().Select((c, i) => ReferenceEquals(c, b[i])).All(x => x);
    private static OpCode Op(object c) => (OpCode)opcode.GetValue(c);
    private static string Called(object c) => (operand.GetValue(c) as MethodInfo)?.Name;
    private static int Calls(IList input, string method) => input.Cast<object>().Count(c => Called(c) == method);
    private static int Index(IList input, Func<object, bool> predicate) { for (int i = 0; i < input.Count; i++) if (predicate(input[i])) return i; return -1; }
    private static bool Available(string field) => (bool)ModType("SchedulerDiagnostics").GetField(field, All).GetValue(null);
    private static MethodInfo Binding(string field) => (MethodInfo)ModType("ReflectionCache").GetField(field, All).GetValue(null);
    private static Type ModType(string name) => mod.GetType("SkadiNet." + name, true);
    private static object Call(Type type, string name, params object[] args) => type.GetMethod(name, All).Invoke(null, args);
    private static Assembly Load(string path) => Assembly.Load(File.ReadAllBytes(path));
    private static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name;
        Assembly loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
        if (loaded != null) return loaded;
        foreach (string directory in new[] { core, managed })
        {
            string path = Path.Combine(directory, name + ".dll");
            if (File.Exists(path)) return Load(path);
        }
        return null;
    }
    private static void Check(bool condition, string description) { if (!condition) throw new Exception("FAIL: " + description); checks++; }
}

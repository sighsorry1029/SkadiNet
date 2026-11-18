using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

public static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static string managed, core;
    private static Assembly mod, game;
    private static Type rpcType, packageType, wrapperDefinition, fixtureType, actionType;
    private static Func<byte[], object> package;
    private static Func<object, byte[]> bytes;
    private static Action<object, int> setPosition;
    private static Func<object, int> position;
    private static object rpc;
    private static int checks;
    private static readonly List<string> trace = new List<string>();
    private static bool measuring;
    private static int handlerCalls;
    private static Action<object, object, object> reentrantInvoke;
    private static object reentrantWrapper, reentrantPackage;
    private static object retainedPayload;

    private sealed class Wrapper
    {
        internal readonly object Instance;
        internal readonly FieldInfo Action;
        internal readonly Action<object, object, object> Invoke;

        internal Wrapper(Type valueType, Delegate handler)
        {
            Type type = wrapperDefinition.MakeGenericType(valueType);
            Instance = Activator.CreateInstance(type, All, null, new object[] { handler }, null);
            Action = type.GetField("m_action", All);
            Invoke = Invoker(type.GetMethod("Invoke", All));
        }
    }

    private sealed class Result
    {
        internal string Trace;
        internal string Exception;
        internal int Position;
        public override string ToString() => "trace=" + Trace + "; exception=" + Exception + "; position=" + Position;
    }

    private sealed class ReadingFixture : BinaryReader
    {
        internal int LengthCalls, BytesCalls;
        internal ReadingFixture(byte[] data) : base(new MemoryStream(data)) { }
        public override int ReadInt32() { LengthCalls++; return base.ReadInt32(); }
        public override byte[] ReadBytes(int count) { BytesCalls++; return base.ReadBytes(count); }
    }

    private static int Main(string[] args)
    {
        if (args.Length != 3) { Console.Error.WriteLine("RpcInvoke <SkadiNet.dll> <original Managed> <BepInEx core>"); return 2; }
        if (Type.GetType("Mono.Runtime") == null) { Console.Error.WriteLine("Run through the isolated x64 Unity Mono host."); return 2; }
        managed = Path.GetFullPath(args[1]); core = Path.GetFullPath(args[2]);
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        object patcher = null;
        Type harmonyType = null;
        try
        {
            Assembly bep = Load(Path.Combine(core, "BepInEx.dll"));
            string sandbox = Path.Combine(Path.GetTempPath(), "SkadiNet-rpc-invoke-" + Guid.NewGuid());
            bep.GetType("BepInEx.Paths").GetMethod("SetExecutablePath", All).Invoke(null,
                new object[] { Path.Combine(sandbox, "valheim.exe"), Path.Combine(sandbox, "BepInEx"), managed, new[] { core, managed } });
            Assembly harmony = Load(Path.Combine(core, "0Harmony.dll"));
            Load(Path.Combine(managed, "UnityEngine.CoreModule.dll"));
            Load(Path.Combine(managed, "assembly_utils.dll"));
            game = Load(Path.Combine(managed, "assembly_valheim.dll"));
            mod = Load(Path.GetFullPath(args[0]));
            Directory.CreateDirectory(sandbox);
            string configPath = Path.Combine(sandbox, "SkadiNet.cfg");
            File.WriteAllText(configPath, "[General]\nRpcInvokeOptimization = false\n");
            object config = Activator.CreateInstance(bep.GetType("BepInEx.Configuration.ConfigFile"), new object[] { configPath, false });
            config.GetType().GetProperty("SaveOnConfigSet").SetValue(config, false);
            Call(ModType("ModConfig"), "Bind", config);
            Check(ModType("ModConfig").GetField("RpcInvokeOptimization", All) == null,
                "RPC individual setting is absent from the main DLL");
            var definitions = ((IEnumerable)config.GetType().GetProperty("Keys").GetValue(config)).Cast<object>();
            Check(!definitions.Any(d => (string)d.GetType().GetProperty("Key").GetValue(d) == "RpcInvokeOptimization"),
                "legacy false RPC option is not bound into runtime configuration");
            Call(ModType("ReflectionCache"), "Initialize");
            InitializeFixtures();

            Dictionary<string, Result> original = RunCases();
            Benchmark before = Measure();
            Benchmark stringBefore = Measure(typeof(string));
            Benchmark intBefore = Measure(typeof(int));
            Type patch = ModType("RpcPackageInvokePatch");
            Check((bool)Call(patch, "Prepare"), "original RPC invoke contract prepares");
            MethodInfo target = (MethodInfo)Call(patch, "TargetMethod");
            Check(target != null && target.DeclaringType.Assembly == game && target.DeclaringType.IsConstructedGenericType &&
                target.DeclaringType.GetGenericArguments().Single() == packageType,
                "patch targets the untouched original closed ZPackage wrapper");
            TranspilerContracts(harmony, patch, target);

            harmonyType = harmony.GetType("HarmonyLib.Harmony");
            Type harmonyMethod = harmony.GetType("HarmonyLib.HarmonyMethod");
            patcher = Activator.CreateInstance(harmonyType, "SkadiNet.tests.RpcInvoke");
            MethodInfo install = harmonyType.GetMethods(All).Single(m => m.Name == "Patch" && m.GetParameters().Length == 5);
            object[] patchArguments = { target, null, null, null, null };
            string[] patchKinds = { "Prefix", "Postfix", "Transpiler", "Finalizer" };
            for (int i = 0; i < patchKinds.Length; i++)
            {
                MethodInfo method = patch.GetMethod(patchKinds[i], All);
                if (method != null) patchArguments[i + 1] = Activator.CreateInstance(harmonyMethod, method);
            }
            install.Invoke(patcher, patchArguments);
            Check(harmonyType.GetMethod("GetPatchInfo", All).Invoke(null, new object[] { target }) != null, "actual Harmony patch installed");
            Delegate probe = Handler("Exact");
            Execute(new Wrapper(packageType, probe), package(Frame(new byte[] { 1 })));
            object verdicts = patch.GetField("Verdicts", All).GetValue(null);
            object[] verdictArguments = { probe, null };
            Check((bool)verdicts.GetType().GetMethod("TryGetValue").Invoke(verdicts, verdictArguments) &&
                (bool)verdictArguments[1].GetType().GetField("Eligible", All).GetValue(verdictArguments[1]),
                "actual original wrapper enters the eligible helper path despite legacy false option");
            SetConfig("SchedulerThroughput", 0);
            SetConfig("PayloadReducerStrength", 0);
            SetConfig("CompressionAggression", 0);
            Delegate independentProbe = Handler("Second");
            object[] independentVerdict = { independentProbe, null };
            Check(!(bool)verdicts.GetType().GetMethod("TryGetValue").Invoke(verdicts, independentVerdict),
                "slider-independence probe starts with no cached classification");
            Execute(new Wrapper(packageType, independentProbe), package(Frame(new byte[] { 2 })));
            Check((bool)verdicts.GetType().GetMethod("TryGetValue").Invoke(verdicts, independentVerdict) &&
                (bool)independentVerdict[1].GetType().GetField("Eligible", All).GetValue(independentVerdict[1]),
                "RPC optimization stays active with scheduler, payload and compression sliders at zero");
            SetConfig("SchedulerThroughput", 35);
            SetConfig("PayloadReducerStrength", 30);
            SetConfig("CompressionAggression", 50);
            Compare(original, RunCases(), "enabled patch");
            Benchmark after = Measure();
            Benchmark stringAfter = Measure(typeof(string));
            Benchmark intAfter = Measure(typeof(int));
            Benchmark dispatchBefore = MeasureDispatch(patch, false);
            Benchmark dispatchAfter = MeasureDispatch(patch, true);
            SetConfig("Enabled", false);
            Compare(original, RunCases(), "master disabled");
            Benchmark disabled = Measure();
            SetConfig("Enabled", true);
            Compare(original, RunCases(), "master re-enabled");
            HelperContracts(patch);
            SerializerPatchContract(harmony, patcher, install, harmonyMethod);

            harmonyType.GetMethod("UnpatchSelf", All).Invoke(patcher, null);
            patcher = null;
            Compare(original, RunCases(), "after unpatch");
            Console.WriteLine("BENCHMARK original: " + before);
            Console.WriteLine("BENCHMARK patched:  " + after);
            Console.WriteLine("BENCHMARK disabled: " + disabled);
            Console.WriteLine("BENCHMARK string original: " + stringBefore);
            Console.WriteLine("BENCHMARK string patched:  " + stringAfter);
            Console.WriteLine("BENCHMARK int original: " + intBefore);
            Console.WriteLine("BENCHMARK int patched:  " + intAfter);
            Console.WriteLine("BENCHMARK dispatch only DynamicInvoke: " + dispatchBefore);
            Console.WriteLine("BENCHMARK dispatch only typed helper:  " + dispatchAfter);
            if (before.Allocated < 0 || after.Allocated < 0)
                Console.WriteLine("NOT MEASURED: per-thread allocation counter unavailable in this Mono runtime.");
            Console.WriteLine("PASS: " + checks + " assertions; original MVID=" + game.ManifestModule.ModuleVersionId);
            Console.WriteLine("Original RPC wrappers, package reads and actual Harmony detours ran under x64 Unity Mono. No Unity world, live transport or multiplayer gameplay was run.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            if (patcher != null) harmonyType.GetMethod("UnpatchSelf", All).Invoke(patcher, null);
        }
    }

    private static void InitializeFixtures()
    {
        rpcType = game.GetType("ZRpc", true); packageType = game.GetType("ZPackage", true);
        wrapperDefinition = rpcType.GetNestedTypes(All).Single(t => t.Name == "RpcMethod`1");
        Check(wrapperDefinition.IsNestedPrivate, "original private generic wrapper access is retained");
        actionType = typeof(Action<,>).MakeGenericType(rpcType, packageType);
        rpc = Activator.CreateInstance(rpcType, new object[] { null });
        var ctor = new DynamicMethod("NewPackage", typeof(object), new[] { typeof(byte[]) }, typeof(Program).Module, true);
        ILGenerator il = ctor.GetILGenerator(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Newobj, packageType.GetConstructor(new[] { typeof(byte[]) })); il.Emit(OpCodes.Ret);
        package = (Func<byte[], object>)ctor.CreateDelegate(typeof(Func<byte[], object>));
        bytes = Adapter<Func<object, byte[]>>(packageType.GetMethod("GetArray"), typeof(byte[]), new[] { typeof(object) });
        setPosition = Adapter<Action<object, int>>(packageType.GetMethod("SetPos"), typeof(void), new[] { typeof(object), typeof(int) });
        position = Adapter<Func<object, int>>(packageType.GetMethod("GetPos"), typeof(int), new[] { typeof(object) });
        fixtureType = BuildHandlers();
    }

    private static Dictionary<string, Result> RunCases()
    {
        var results = new Dictionary<string, Result>();
        Delegate exact = Handler("Exact"), second = Handler("Second"), instance = Handler("Instance", Activator.CreateInstance(fixtureType));
        var wrapper = new Wrapper(packageType, exact);
        byte[] inner = { 0x12, 0x34, 0x56 };
        Add(results, "exact static", wrapper, Frame(inner));
        Add(results, "empty inner", wrapper, Frame(new byte[0]));
        Add(results, "missing length", wrapper, new byte[0]);
        Add(results, "short length", wrapper, new byte[] { 3, 0 });
        Add(results, "negative length", wrapper, BitConverter.GetBytes(-1));
        Add(results, "short body", wrapper, BitConverter.GetBytes(8).Concat(inner).ToArray());
        Add(results, "trailing data", wrapper, Frame(inner).Concat(new byte[] { 99, 98 }).ToArray());
        object offset = package(new byte[] { 21, 22, 23 }.Concat(Frame(inner)).ToArray());
        setPosition(offset, 3);
        results.Add("nonzero reader offset", Execute(wrapper, offset));
        results.Add("null outer package", Execute(wrapper, null));
        results.Add("null rpc", Execute(wrapper, package(Frame(inner)), null));
        Add(results, "exact instance", new Wrapper(packageType, instance), Frame(inner));

        wrapper.Action.SetValue(wrapper.Instance, second);
        Add(results, "same wrapper replaced action", wrapper, Frame(inner));
        wrapper.Action.SetValue(wrapper.Instance, null);
        Add(results, "same wrapper null action", wrapper, Frame(inner));
        wrapper.Action.SetValue(wrapper.Instance, exact);
        Add(results, "same wrapper restored action", wrapper, Frame(inner));
        Add(results, "null initial action", new Wrapper(packageType, null), Frame(inner));
        Add(results, "handler InvalidOperation", new Wrapper(packageType, Handler("ThrowInvalid")), Frame(inner));
        Add(results, "handler EndOfStream", new Wrapper(packageType, Handler("ThrowEnd")), Frame(inner));
        Add(results, "handler TargetInvocation", new Wrapper(packageType, Handler("ThrowWrapped")), Frame(inner));
        Add(results, "multicast", new Wrapper(packageType, Delegate.Combine(exact, second)), Frame(inner));
        Add(results, "multicast stops at exception", new Wrapper(packageType, Delegate.Combine(exact, Handler("ThrowInvalid"), second)), Frame(inner));
        Add(results, "contravariant first parameter", new Wrapper(packageType, Handler("ObjectFirst")), Frame(inner));
        Add(results, "contravariant payload parameter", new Wrapper(packageType, Handler("ObjectPayload")), Frame(inner));
        Delegate variedType = Delegate.CreateDelegate(typeof(Action<,>).MakeGenericType(typeof(object), packageType), fixtureType.GetMethod("ObjectFirst"));
        Add(results, "contravariant delegate runtime type", new Wrapper(packageType, variedType), Frame(inner));
        Delegate bound = Delegate.CreateDelegate(actionType, new object(), fixtureType.GetMethod("BoundStatic"));
        Add(results, "closed static bound argument", new Wrapper(packageType, bound), Frame(inner));
        Add(results, "other generic string", new Wrapper(typeof(string), Handler("String", null, typeof(string))), StringFrame("reference generic"));
        Add(results, "other generic string malformed", new Wrapper(typeof(string), Handler("String", null, typeof(string))), new byte[] { 255 });
        Add(results, "other generic int", new Wrapper(typeof(int), Handler("Integer", null, typeof(int))), BitConverter.GetBytes(42));
        Add(results, "other generic object", new Wrapper(typeof(object), Handler("ObjectPayload", null, typeof(object))), Frame(inner));

        object custom = package(new byte[] { 5, 6 });
        var reader = new ReadingFixture(Frame(inner));
        packageType.GetMethod("SetReader").Invoke(custom, new object[] { reader });
        Result readResult = Execute(new Wrapper(packageType, exact), custom);
        readResult.Trace += "/custom=" + reader.LengthCalls + "," + reader.BytesCalls + "," + reader.BaseStream.Position;
        results.Add("original custom BinaryReader", readResult);

        object registered = Activator.CreateInstance(rpcType, new object[] { null });
        MethodInfo register = rpcType.GetMethods(All).Single(m => m.Name == "Register" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1).MakeGenericMethod(packageType);
        register.Invoke(registered, new object[] { "fixture", exact });
        object registeredWrapper = ((IDictionary)rpcType.GetField("m_functions", All).GetValue(registered)).Values.Cast<object>().Single();
        results.Add("registered wrapper", ExecuteRaw(registeredWrapper, Invoker(registeredWrapper.GetType().GetMethod("Invoke", All)), package(Frame(inner)), registered));
        register.Invoke(registered, new object[] { "fixture", second });
        object registeredAgain = ((IDictionary)rpcType.GetField("m_functions", All).GetValue(registered)).Values.Cast<object>().Single();
        results.Add("re-registered wrapper", ExecuteRaw(registeredAgain, Invoker(registeredAgain.GetType().GetMethod("Invoke", All)), package(Frame(inner)), registered));
        Check(!ReferenceEquals(registeredWrapper, registeredAgain), "original registration replaces its wrapper");

        var nested = new Wrapper(packageType, second);
        reentrantInvoke = nested.Invoke; reentrantWrapper = nested.Instance; reentrantPackage = package(Frame(new byte[] { 0x88 }));
        Add(results, "reentrant handler", new Wrapper(packageType, Handler("Reentrant")), Frame(inner));
        reentrantInvoke = null; reentrantWrapper = null; reentrantPackage = null;

        retainedPayload = null;
        var retain = new Wrapper(packageType, Handler("Retain"));
        object source = package(Frame(inner));
        Result retained = Execute(retain, source);
        object firstPayload = retainedPayload;
        setPosition(source, 0);
        retain.Invoke(retain.Instance, rpc, source);
        retained.Trace += "/retained=" + BitConverter.ToString(bytes(firstPayload)) + "/newInstance=" + !ReferenceEquals(retainedPayload, firstPayload) + "/separateOuter=" + !ReferenceEquals(retainedPayload, source);
        results.Add("receiver owns independent package", retained);
        retainedPayload = null;
        return results;
    }

    private static void Add(Dictionary<string, Result> output, string name, Wrapper wrapper, byte[] data) => output.Add(name, Execute(wrapper, package(data)));
    private static Result Execute(Wrapper wrapper, object data) => ExecuteRaw(wrapper.Instance, wrapper.Invoke, data, rpc);
    private static Result Execute(Wrapper wrapper, object data, object connection) => ExecuteRaw(wrapper.Instance, wrapper.Invoke, data, connection);
    private static Result ExecuteRaw(object wrapper, Action<object, object, object> invoke, object data, object connection)
    {
        trace.Clear();
        Exception error = null;
        try { invoke(wrapper, connection, data); }
        catch (Exception ex) { error = ex; }
        return new Result { Trace = string.Join("|", trace), Exception = ExceptionChain(error), Position = data == null ? -1 : position(data) };
    }

    private static void Compare(Dictionary<string, Result> expected, Dictionary<string, Result> actual, string phase)
    {
        Check(expected.Count == actual.Count, phase + " has the same case count");
        foreach (var item in expected)
        {
            Result value = actual[item.Key];
            Check(value.Trace == item.Value.Trace, phase + " / " + item.Key + " handler trace: " + value + " expected " + item.Value);
            Check(value.Exception == item.Value.Exception, phase + " / " + item.Key + " exception chain: " + value + " expected " + item.Value);
            Check(value.Position == item.Value.Position, phase + " / " + item.Key + " consumed bytes: " + value + " expected " + item.Value);
        }
    }

    private static void TranspilerContracts(Assembly harmony, Type patch, MethodInfo target)
    {
        Type code = harmony.GetType("HarmonyLib.CodeInstruction");
        MethodInfo read = harmony.GetType("HarmonyLib.PatchProcessor").GetMethod("GetOriginalInstructions", new[] { typeof(MethodBase), typeof(ILGenerator) });
        object original = read.Invoke(null, new object[] { target, null });
        object[] input = ((IEnumerable)original).Cast<object>().ToArray();
        object[] output = ((IEnumerable)Call(patch, "Transpiler", original)).Cast<object>().ToArray();
        FieldInfo opcode = code.GetField("opcode"), operand = code.GetField("operand"), labels = code.GetField("labels");
        MethodInfo helper = patch.GetMethod("Invoke", All);
        Check(output.Count(c => Equals(operand.GetValue(c), helper)) == 1, "transpiler emits exactly one typed helper call");
        Check(output.Length == input.Length + 1 && output.Count(c => (operand.GetValue(c) as MethodInfo)?.Name == "Deserialize") == 1,
            "transpiler preserves original Deserialize and only adds wrapper argument");
        Check(input.All(c => !Equals(operand.GetValue(c), helper)), "transpiler does not mutate input instructions");
        foreach (string damage in new[] { "missing DynamicInvoke", "changed return shape", "earlier branch label" })
        {
            IList damaged = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(code));
            foreach (object instruction in input) damaged.Add(Activator.CreateInstance(code, instruction));
            if (damage == "missing DynamicInvoke")
            {
                object call = damaged.Cast<object>().Single(c => (operand.GetValue(c) as MethodInfo)?.Name == "DynamicInvoke");
                opcode.SetValue(call, OpCodes.Nop); operand.SetValue(call, null);
            }
            else if (damage == "changed return shape") opcode.SetValue(damaged[damaged.Count - 2], OpCodes.Nop);
            else
            {
                Label label = new DynamicMethod("Label", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel();
                ((IList)labels.GetValue(damaged[0])).Add(label);
            }
            object[] fallback = ((IEnumerable)Call(patch, "Transpiler", damaged)).Cast<object>().ToArray();
            Check(fallback.Length == damaged.Count && fallback.Select((c, i) => ReferenceEquals(c, damaged[i])).All(x => x),
                "atomic original/current IL fallback on " + damage);
        }
    }

    private static void HelperContracts(Type patch)
    {
        MethodInfo helper = patch.GetMethod("Invoke", All);
        var adapter = (Func<Delegate, object[], object, object>)Delegate.CreateDelegate(typeof(Func<Delegate, object[], object, object>), helper);
        Delegate exact = Handler("Exact");
        var wrapper = new Wrapper(packageType, exact);
        foreach (var item in new[]
        {
            new object[] { "normal", exact, new object[] { rpc, package(new byte[] { 1, 2 }) }, wrapper.Instance },
            new object[] { "null payload", exact, new object[] { rpc, null }, wrapper.Instance },
            new object[] { "null rpc", exact, new object[] { null, package(new byte[] { 1 }) }, wrapper.Instance },
            new object[] { "null arguments", exact, null, wrapper.Instance },
            new object[] { "missing argument", exact, new object[] { rpc }, wrapper.Instance },
            new object[] { "extra argument", exact, new object[] { rpc, package(new byte[0]), 1 }, wrapper.Instance },
            new object[] { "wrong rpc", exact, new object[] { new object(), package(new byte[0]) }, wrapper.Instance },
            new object[] { "wrong payload", exact, new object[] { rpc, "other" }, wrapper.Instance },
            new object[] { "wrong wrapper", exact, new object[] { rpc, package(new byte[0]) }, new object() },
            new object[] { "null wrapper", exact, new object[] { rpc, package(new byte[0]) }, null },
            new object[] { "null action", null, new object[] { rpc, package(new byte[0]) }, wrapper.Instance },
            new object[] { "handler EndOfStream", Handler("ThrowEnd"), new object[] { rpc, package(new byte[0]) }, wrapper.Instance },
            new object[] { "handler wrapped", Handler("ThrowWrapped"), new object[] { rpc, package(new byte[0]) }, wrapper.Instance }
        })
        {
            Delegate action = (Delegate)item[1]; object[] arguments = (object[])item[2]; object owner = item[3];
            Result normal = Capture(() => action.DynamicInvoke(arguments));
            Result optimized = Capture(() => adapter(action, arguments, owner));
            Check(normal.Exception == optimized.Exception && normal.Trace == optimized.Trace, "helper preserves " + item[0] + ": " + optimized + " expected " + normal);
        }
    }

    private static Result Capture(Action invoke)
    {
        trace.Clear(); Exception error = null;
        try { invoke(); } catch (Exception ex) { error = ex; }
        return new Result { Trace = string.Join("|", trace), Exception = ExceptionChain(error) };
    }

    private static void SerializerPatchContract(Assembly harmony, object patcher, MethodInfo install, Type harmonyMethod)
    {
        MethodInfo target = rpcType.GetMethods(All).Single(m => m.Name == "Deserialize" && m.ReturnType == typeof(object[]) && m.GetParameters().Length == 3);
        object postfix = Activator.CreateInstance(harmonyMethod, typeof(Program).GetMethod(nameof(RewriteArguments)));
        install.Invoke(patcher, new[] { target, null, postfix, null, null });
        var wrapper = new Wrapper(packageType, Handler("Exact"));
        SetConfig("Enabled", false);
        Result baseline = Execute(wrapper, package(Frame(new byte[] { 0x11 })));
        SetConfig("Enabled", true);
        Result optimized = Execute(wrapper, package(Frame(new byte[] { 0x11 })));
        Check(baseline.Trace.Contains("AA-BB") && optimized.Trace == baseline.Trace && optimized.Exception == baseline.Exception && optimized.Position == baseline.Position,
            "another Harmony Deserialize postfix can replace its argument array and remains effective");
    }

    public static void RewriteArguments(ref object[] __result)
    {
        if (__result != null && __result.Length == 2 && packageType.IsInstanceOfType(__result[1]))
            __result = new[] { __result[0], package(new byte[] { 0xAA, 0xBB }) };
    }

    public static void Observe(object connection, object value, int kind)
    {
        handlerCalls++;
        if (measuring) return;
        string content = value == null ? "null" : packageType.IsInstanceOfType(value) ? BitConverter.ToString(bytes(value)) : value.ToString();
        trace.Add(kind + ":" + (connection == null ? "null" : "rpc") + ":" + content);
        if (kind == 2) throw new InvalidOperationException("handler fault");
        if (kind == 3) throw new EndOfStreamException("handler stream fault");
        if (kind == 4) throw new TargetInvocationException(new IOException("already wrapped"));
        if (kind == 8) reentrantInvoke(reentrantWrapper, connection, reentrantPackage);
        if (kind == 9) retainedPayload = value;
    }

    private static Type BuildHandlers()
    {
        AssemblyBuilder assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("SkadiNetRpcHandlers"), AssemblyBuilderAccess.Run);
        TypeBuilder type = assembly.DefineDynamicModule("handlers").DefineType("RpcHandlers", TypeAttributes.Public | TypeAttributes.Sealed);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        EmitHandler(type, "Exact", new[] { rpcType, packageType }, 0);
        EmitHandler(type, "Second", new[] { rpcType, packageType }, 1);
        EmitHandler(type, "ThrowInvalid", new[] { rpcType, packageType }, 2);
        EmitHandler(type, "ThrowEnd", new[] { rpcType, packageType }, 3);
        EmitHandler(type, "ThrowWrapped", new[] { rpcType, packageType }, 4);
        EmitHandler(type, "Instance", new[] { rpcType, packageType }, 5, true);
        EmitHandler(type, "ObjectFirst", new[] { typeof(object), packageType }, 6);
        EmitHandler(type, "ObjectPayload", new[] { rpcType, typeof(object) }, 7);
        EmitHandler(type, "Reentrant", new[] { rpcType, packageType }, 8);
        EmitHandler(type, "Retain", new[] { rpcType, packageType }, 9);
        EmitHandler(type, "BoundStatic", new[] { typeof(object), rpcType, packageType }, 10, false, 1);
        EmitHandler(type, "String", new[] { rpcType, typeof(string) }, 11);
        EmitHandler(type, "Integer", new[] { rpcType, typeof(int) }, 12);
        return type.CreateType();
    }

    private static void EmitHandler(TypeBuilder owner, string name, Type[] parameters, int kind, bool instance = false, int offset = 0)
    {
        MethodBuilder method = owner.DefineMethod(name, MethodAttributes.Public | (instance ? 0 : MethodAttributes.Static), typeof(void), parameters);
        ILGenerator il = method.GetILGenerator();
        int index = (instance ? 1 : 0) + offset;
        il.Emit(OpCodes.Ldarg, index); il.Emit(OpCodes.Ldarg, index + 1);
        if (parameters[offset + 1].IsValueType) il.Emit(OpCodes.Box, parameters[offset + 1]);
        il.Emit(OpCodes.Ldc_I4, kind); il.Emit(OpCodes.Call, typeof(Program).GetMethod(nameof(Observe))); il.Emit(OpCodes.Ret);
    }

    private static Delegate Handler(string name, object target = null, Type valueType = null)
    {
        Type action = typeof(Action<,>).MakeGenericType(rpcType, valueType ?? packageType);
        return target == null ? Delegate.CreateDelegate(action, fixtureType.GetMethod(name)) : Delegate.CreateDelegate(action, target, fixtureType.GetMethod(name));
    }

    private static Action<object, object, object> Invoker(MethodInfo method) => Adapter<Action<object, object, object>>(method, typeof(void), new[] { typeof(object), typeof(object), typeof(object) });
    private static T Adapter<T>(MethodInfo method, Type result, Type[] parameters) where T : class
    {
        var adapter = new DynamicMethod("Call_" + method.Name + "_" + Guid.NewGuid().ToString("N"), result, parameters, typeof(Program).Module, true);
        ILGenerator il = adapter.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, method.DeclaringType);
        ParameterInfo[] inputs = method.GetParameters();
        for (int i = 0; i < inputs.Length; i++)
        {
            il.Emit(OpCodes.Ldarg, i + 1);
            if (parameters[i + 1] != inputs[i].ParameterType) il.Emit(OpCodes.Castclass, inputs[i].ParameterType);
        }
        il.Emit(OpCodes.Callvirt, method); il.Emit(OpCodes.Ret);
        return adapter.CreateDelegate(typeof(T)) as T;
    }

    private sealed class Benchmark
    {
        internal long Allocated = -1;
        internal double Milliseconds;
        internal double Minimum, Maximum;
        internal int Count;
        public override string ToString() => Count + " calls x 5, median " + Milliseconds.ToString("F3") + " ms [" + Minimum.ToString("F3") + ", " + Maximum.ToString("F3") + "], " + (Allocated < 0 ? "allocation unavailable" : Allocated + " bytes (" + ((double)Allocated / Count).ToString("F1") + " B/call)");
    }

    private static Benchmark Measure(Type valueType = null)
    {
        return Median(Enumerable.Range(0, 5).Select(_ => MeasureRound(valueType ?? packageType)).ToArray());
    }

    private static Benchmark Median(Benchmark[] samples)
    {
        Benchmark result = samples.OrderBy(s => s.Milliseconds).ElementAt(samples.Length / 2);
        result.Minimum = samples.Min(s => s.Milliseconds); result.Maximum = samples.Max(s => s.Milliseconds);
        return result;
    }

    private static Benchmark MeasureRound(Type valueType)
    {
        string method = valueType == packageType ? "Exact" : valueType == typeof(string) ? "String" : "Integer";
        byte[] raw = valueType == packageType ? Frame(new byte[] { 1, 2, 3, 4 }) : valueType == typeof(string) ? StringFrame("fixture") : BitConverter.GetBytes(42);
        var wrapper = new Wrapper(valueType, Handler(method, null, valueType));
        object data = package(raw);
        MethodInfo allocation = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", All);
        Func<long> allocated = allocation == null ? null : (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), allocation);
        const int warmup = 2000, iterations = 20000;
        measuring = true;
        try
        {
            for (int i = 0; i < warmup; i++) { setPosition(data, 0); wrapper.Invoke(wrapper.Instance, rpc, data); }
            var watch = new Stopwatch();
            long started = allocated?.Invoke() ?? -1;
            int before = handlerCalls;
            watch.Start();
            for (int i = 0; i < iterations; i++) { setPosition(data, 0); wrapper.Invoke(wrapper.Instance, rpc, data); }
            watch.Stop();
            long ended = allocated?.Invoke() ?? -1;
            Check(handlerCalls - before == iterations, "benchmark sends each handler call exactly once");
            return new Benchmark { Allocated = started < 0 ? -1 : ended - started, Milliseconds = watch.Elapsed.TotalMilliseconds, Count = iterations };
        }
        finally { measuring = false; }
    }

    private static Benchmark MeasureDispatch(Type patch, bool optimized)
    {
        Delegate handler = Handler("Exact");
        var wrapper = new Wrapper(packageType, handler);
        object[] arguments = { rpc, package(new byte[] { 1, 2, 3, 4 }) };
        var helper = (Func<Delegate, object[], object, object>)Delegate.CreateDelegate(typeof(Func<Delegate, object[], object, object>), patch.GetMethod("Invoke", All));
        Action call = optimized ? (Action)(() => helper(handler, arguments, wrapper.Instance)) : () => handler.DynamicInvoke(arguments);
        MethodInfo allocation = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", All);
        Func<long> allocated = allocation == null ? null : (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), allocation);
        const int warmup = 2000, iterations = 20000;
        var samples = new Benchmark[5];
        measuring = true;
        try
        {
            for (int sample = 0; sample < samples.Length; sample++)
            {
                for (int i = 0; i < warmup; i++) call();
                var watch = new Stopwatch();
                long started = allocated?.Invoke() ?? -1;
                int before = handlerCalls;
                watch.Start();
                for (int i = 0; i < iterations; i++) call();
                watch.Stop();
                long ended = allocated?.Invoke() ?? -1;
                Check(handlerCalls - before == iterations, "dispatch benchmark executes each handler exactly once");
                samples[sample] = new Benchmark { Allocated = started < 0 ? -1 : ended - started, Milliseconds = watch.Elapsed.TotalMilliseconds, Count = iterations };
            }
            return Median(samples);
        }
        finally { measuring = false; }
    }

    private static byte[] Frame(byte[] data) => BitConverter.GetBytes(data.Length).Concat(data).ToArray();
    private static byte[] StringFrame(string value)
    {
        using (var stream = new MemoryStream())
        {
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) writer.Write(value);
            return stream.ToArray();
        }
    }
    private static string ExceptionChain(Exception error) => error == null ? "none" : error.GetType().FullName + (error.InnerException == null ? "" : " -> " + ExceptionChain(error.InnerException));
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
    private static Type ModType(string name) => mod.GetType("SkadiNet." + name, true);
    private static object Call(Type type, string name, params object[] args) => type.GetMethod(name, All).Invoke(null, args);
    private static void SetConfig(string name, object value)
    {
        object entry = ModType("ModConfig").GetField(name, All).GetValue(null);
        entry.GetType().GetProperty("Value").SetValue(entry, value);
    }
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception("FAIL: " + description);
        checks++;
    }
}

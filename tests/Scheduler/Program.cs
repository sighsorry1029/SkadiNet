using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;

internal static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static string managed, core;
    private static Assembly mod;
    private static int checks;

    private static int Main(string[] args)
    {
        if (args.Length != 3) { Console.Error.WriteLine("Scheduler <SkadiNet.dll> <original Managed> <BepInEx core>"); return 2; }
        if (Type.GetType("Mono.Runtime") == null) { Console.Error.WriteLine("Run this target using the isolated x64 Unity Mono host."); return 2; }
        managed = Path.GetFullPath(args[1]); core = Path.GetFullPath(args[2]);
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        object patcher = null;
        Type harmonyType = null;
        try
        {
            Assembly bep = Load(Path.Combine(core, "BepInEx.dll"));
            string sandbox = Path.Combine(Path.GetTempPath(), "SkadiNet-scheduler-detour-" + Guid.NewGuid());
            bep.GetType("BepInEx.Paths").GetMethod("SetExecutablePath", All).Invoke(null,
                new object[] { Path.Combine(sandbox, "valheim.exe"), Path.Combine(sandbox, "BepInEx"), managed, new[] { core, managed } });
            Assembly harmony = Load(Path.Combine(core, "0Harmony.dll"));
            Load(Path.Combine(managed, "UnityEngine.CoreModule.dll"));
            Load(Path.Combine(managed, "assembly_utils.dll"));
            Assembly game = Load(Path.Combine(managed, "assembly_valheim.dll"));
            mod = Load(Path.GetFullPath(args[0]));
            object config = Activator.CreateInstance(bep.GetType("BepInEx.Configuration.ConfigFile"), new object[] { Path.Combine(sandbox, "SkadiNet.cfg"), false });
            config.GetType().GetProperty("SaveOnConfigSet").SetValue(config, false);
            Call(ModType("ModConfig"), "Bind", config);
            object experiment = ModType("ModConfig").GetField("ExperimentalAdaptiveSendWindow", All).GetValue(null);
            Check(!(bool)experiment.GetType().GetProperty("Value").GetValue(experiment), "runtime queue checks default to fixed window policy");
            Call(ModType("ReflectionCache"), "Initialize");
            Type patch = ModType("ZDOManSendZDOsQueueLimitTranspiler");
            MethodInfo target = (MethodInfo)ModType("ReflectionCache").GetField("SendZDOsMethod", All).GetValue(null);
            Check(target != null && target.IsPrivate && target.DeclaringType.Assembly == game, "unchanged original private SendZDOs target");
            Check((bool)Call(patch, "Prepare"), "original SendZDOs contract prepares");

            Type netPeerType = game.GetType("ZNetPeer"), rpcType = game.GetType("ZRpc");
            Type socketInterface = netPeerType.GetField("m_socket", All).FieldType;
            Type fakeSocketType = BuildSocket(socketInterface);
            object socket = Activator.CreateInstance(fakeSocketType);
            object netPeer = FormatterServices.GetUninitializedObject(netPeerType);
            object rpc = FormatterServices.GetUninitializedObject(rpcType);
            netPeerType.GetField("m_socket", All).SetValue(netPeer, socket);
            netPeerType.GetField("m_rpc", All).SetValue(netPeer, rpc);
            rpcType.GetField("m_socket", All).SetValue(rpc, socket);
            object peer = FormatterServices.GetUninitializedObject(target.GetParameters()[0].ParameterType);
            peer.GetType().GetField("m_peer", All).SetValue(peer, netPeer);
            object manager = FormatterServices.GetUninitializedObject(target.DeclaringType);
            FieldInfo instanceField = game.GetType("ZNet").GetField("m_instance", All), roleField = game.GetType("ZNet").GetField("m_isServer", All);
            instanceField.SetValue(null, FormatterServices.GetUninitializedObject(game.GetType("ZNet")));
            Call(ModType("SchedulerDiagnostics"), "Initialize");
            Call(ModType("AdaptiveSendWindow"), "Initialize");

            harmonyType = harmony.GetType("HarmonyLib.Harmony");
            Type harmonyMethod = harmony.GetType("HarmonyLib.HarmonyMethod");
            patcher = Activator.CreateInstance(harmonyType, "SkadiNet.tests.Scheduler");
            object transpiler = Activator.CreateInstance(harmonyMethod, patch.GetMethod("Transpiler", All));
            MethodInfo install = harmonyType.GetMethods(All).Single(m => m.Name == "Patch" && m.GetParameters().Length == 5);
            install.Invoke(patcher, new[] { target, null, null, transpiler, null });
            object info = harmonyType.GetMethod("GetPatchInfo", All).Invoke(null, new object[] { target });
            Check(info != null, "Harmony installed transpiler on original method");
            Type diagnosticPatch = ModType("SchedulerSendDiagnosticsPatch");
            Check((bool)Call(diagnosticPatch, "Prepare"), "original SendZDOs diagnostic contract prepares");
            object diagnosticTranspiler = Activator.CreateInstance(harmonyMethod, diagnosticPatch.GetMethod("Transpiler", All));
            install.Invoke(patcher, new[] { target, null, null, diagnosticTranspiler, null });
            info = harmonyType.GetMethod("GetPatchInfo", All).Invoke(null, new object[] { target });
            Check(((IEnumerable)info.GetType().GetField("Transpilers", All).GetValue(info)).Cast<object>().Count() == 2,
                "queue and detailed diagnostic transpilers coexist on the untouched original");

            FieldInfo queue = fakeSocketType.GetField("Queue"), calls = fakeSocketType.GetField("Calls");
            foreach (bool serverRole in new[] { false, true })
            foreach (bool adaptive in new[] { false, true })
            foreach (bool diagnostics in new[] { false, true })
            foreach (int slider in new[] { 0, 1, 35, 100 })
            {
                roleField.SetValue(null, serverRole);
                SetConfig("ExperimentalAdaptiveSendWindow", adaptive);
                SetConfig("SchedulerDiagnostics", diagnostics);
                SetConfig("SchedulerThroughput", slider);
                int limit = slider == 0 ? 10240 : (int)ModType("EffectiveConfig").GetProperty("ZdoQueueLimitBytes", All).GetValue(null);
                int minimum = slider == 0 ? 2048 : (int)ModType("EffectiveConfig").GetProperty("ZdoQueueMinPackageBytes", All).GetValue(null);
                foreach (bool flush in new[] { false, true })
                    foreach (int queued in new[] { limit + 1, limit - minimum + 1 })
                    {
                        queue.SetValue(socket, queued);
                        int before = (int)calls.GetValue(socket);
                        long started = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (diagnostics && serverRole && slider != 0)
                        {
                            Call(ModType("SchedulerDiagnostics"), "BeginBatch", new ArrayList { peer }, started);
                            Call(ModType("SchedulerDiagnostics"), "BeforeSend", peer);
                        }
                        bool sent = (bool)target.Invoke(manager, new[] { peer, (object)flush });
                        if (diagnostics && serverRole && slider != 0)
                        {
                            Call(ModType("SchedulerDiagnostics"), "AfterSend", peer, started, System.Diagnostics.Stopwatch.GetTimestamp(), sent, true);
                            object sample = ((IDictionary)ModType("SchedulerDiagnostics").GetField("Samples", All).GetValue(null))[peer];
                            string expectedReason = !flush && queued > limit ? "queue-full" : "min-budget";
                            Check((int)sample.GetType().GetField("QueueBytes", All).GetValue(sample) == queued &&
                                (string)sample.GetType().GetField("Outcome", All).GetValue(sample) == expectedReason,
                                "diagnostics records the exact original admission queue and branch reason including flush semantics");
                        }
                        Check(!sent, "patched original queue/budget exit server=" + serverRole + " adaptive=" + adaptive + " diagnostics=" + diagnostics + " slider=" + slider + " flush=" + flush + " queued=" + queued);
                        Check((int)calls.GetValue(socket) == before + 1, "original socket queue read once");
                    }
            }
            harmonyType.GetMethod("UnpatchSelf", All).Invoke(patcher, null);
            install.Invoke(patcher, new[] { target, null, null, diagnosticTranspiler, null });
            install.Invoke(patcher, new[] { target, null, null, transpiler, null });
            SetConfig("SchedulerThroughput", 35);
            int reversedLimit = (int)ModType("EffectiveConfig").GetProperty("ZdoQueueLimitBytes", All).GetValue(null);
            queue.SetValue(socket, reversedLimit + 1);
            int beforeReversed = (int)calls.GetValue(socket);
            Check(!(bool)target.Invoke(manager, new[] { peer, (object)false }) && (int)calls.GetValue(socket) == beforeReversed + 1,
                "reversed transpiler registration order preserves original fresh queue check");
            SetConfig("Enabled", false);
            queue.SetValue(socket, 10241);
            int beforeMasterOff = (int)calls.GetValue(socket);
            Check(!(bool)target.Invoke(manager, new[] { peer, (object)false }) && (int)calls.GetValue(socket) == beforeMasterOff + 1,
                "master off returns to untouched vanilla admission limit even with experimental options enabled");
            Call(ModType("AdaptiveSendWindow"), "Shutdown");
            Call(ModType("SchedulerDiagnostics"), "Shutdown");
            instanceField.SetValue(null, null);
            harmonyType.GetMethod("UnpatchSelf", All).Invoke(patcher, null);
            patcher = null;
            queue.SetValue(socket, 10241);
            Check(!(bool)target.Invoke(manager, new[] { peer, (object)false }), "original queue guard executes after unpatch");
            Console.WriteLine("PASS: " + checks + " assertions; original MVID=" + game.ManifestModule.ModuleVersionId);
            Console.WriteLine("Actual Harmony transpiler and original SendZDOs execute under x64 Unity Mono; fake ISocket takes queue/minimum exits before Unity world, serialization or native transport calls.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            if (patcher != null) harmonyType.GetMethod("UnpatchSelf", All).Invoke(patcher, null);
        }
    }

    private static Type BuildSocket(Type contract)
    {
        AssemblyBuilder assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("SkadiNetSocketFixture"), AssemblyBuilderAccess.Run);
        TypeBuilder type = assembly.DefineDynamicModule("socket").DefineType("SocketFixture", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), new[] { contract });
        type.DefineDefaultConstructor(MethodAttributes.Public);
        FieldBuilder queue = type.DefineField("Queue", typeof(int), FieldAttributes.Public), calls = type.DefineField("Calls", typeof(int), FieldAttributes.Public);
        foreach (MethodInfo method in contract.GetMethods())
        {
            MethodBuilder implementation = type.DefineMethod(method.Name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                method.ReturnType, method.GetParameters().Select(p => p.ParameterType).ToArray());
            ILGenerator il = implementation.GetILGenerator();
            if (method.Name == "GetSendQueueSize")
            {
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Dup); il.Emit(OpCodes.Ldfld, calls); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stfld, calls);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, queue);
            }
            else if (method.ReturnType != typeof(void))
            {
                if (method.ReturnType.IsValueType)
                {
                    LocalBuilder result = il.DeclareLocal(method.ReturnType);
                    il.Emit(OpCodes.Ldloca, result); il.Emit(OpCodes.Initobj, method.ReturnType); il.Emit(OpCodes.Ldloc, result);
                }
                else il.Emit(OpCodes.Ldnull);
            }
            il.Emit(OpCodes.Ret);
            type.DefineMethodOverride(implementation, method);
        }
        return type.CreateType();
    }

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

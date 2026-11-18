using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;

internal static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static string managed, core;
    private static Assembly mod, game, unity, harmony;
    private static int checks;
    private static int setterAttempts;
    private static Type Reduction => T("CreatureSyncReduction");
    private static Type Channel => T("CreatureSyncChannel");

    private static int Main(string[] args)
    {
        if (args.Length < 3 || args.Length > 4) { Console.Error.WriteLine("CreatureSync <SkadiNet.dll> <original Managed> <BepInEx core> [policy]"); return 2; }
        managed = Path.GetFullPath(args[1]); core = Path.GetFullPath(args[2]);
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        try
        {
            Assembly bep = Load(Path.Combine(core, "BepInEx.dll"));
            string sandbox = Path.Combine(Path.GetTempPath(), "SkadiNet-creature-" + Guid.NewGuid());
            bep.GetType("BepInEx.Paths").GetMethod("SetExecutablePath", All).Invoke(null,
                new object[] { Path.Combine(sandbox, "valheim.exe"), Path.Combine(sandbox, "BepInEx"), managed, new[] { core, managed } });
            harmony = Load(Path.Combine(core, "0Harmony.dll"));
            unity = Load(Path.Combine(managed, "UnityEngine.CoreModule.dll"));
            Load(Path.Combine(managed, "assembly_utils.dll"));
            game = Load(Path.Combine(managed, "assembly_valheim.dll"));
            mod = Load(Path.GetFullPath(args[0]));
            object log = Activator.CreateInstance(bep.GetType("BepInEx.Logging.ManualLogSource"), "CreatureSyncTests");
            EventInfo logEvent = log.GetType().GetEvent("LogEvent", All);
            logEvent.AddEventHandler(log, Delegate.CreateDelegate(logEvent.EventHandlerType, typeof(Program).GetMethod("Log", All)));
            T("Plugin").GetField("Log", All).SetValue(null, log);
            Directory.CreateDirectory(sandbox);
            string configPath = Path.Combine(sandbox, "SkadiNet.cfg");
            File.WriteAllText(configPath, "[General]\nCreatureSyncReduction = false\n");
            object config = Activator.CreateInstance(bep.GetType("BepInEx.Configuration.ConfigFile"), new object[] { configPath, false });
            config.GetType().GetProperty("SaveOnConfigSet").SetValue(config, false);
            Call(T("ModConfig"), "Bind", config);
            Check(T("ModConfig").GetField("CreatureSyncReduction", All) == null, "creature individual setting field removed");
            Check(!((IEnumerable)config.GetType().GetProperty("Keys").GetValue(config)).Cast<object>()
                .Any(d => (string)d.GetType().GetProperty("Key").GetValue(d) == "CreatureSyncReduction"),
                "legacy false creature option is not bound");
            Call(T("ReflectionCache"), "Initialize");
            Call(T("ZdoKeyPolicy"), "Initialize");
            if (args.Length == 4 && args[3] == "policy")
            {
                Policy(); Transitions(); SettledPending(); QuaternionScope();
                Console.WriteLine("PASS: " + checks + " deterministic policy/state assertions; no game Character type, Harmony detour or Unity native call executed.");
                return 0;
            }
            Console.WriteLine("Original Character=" + game.GetType("Character", true));
            Console.WriteLine("Original ZSyncTransform=" + game.GetType("ZSyncTransform", true));
            Call(Reduction, "Initialize");
            if (!(bool)Reduction.GetProperty("Ready", All).GetValue(null))
                foreach (FieldInfo field in Reduction.GetFields(All).Where(f => f.IsStatic && !f.FieldType.IsValueType)) Console.WriteLine(field.Name + "=" + field.GetValue(null));
            Check((bool)Reduction.GetProperty("Ready", All).GetValue(null), "original private/public contracts and expression delegates ready");
            Contracts();
            Policy();
            Transitions();
            SettledPending();
            OriginalCacheAccessors();
            SetterFailure();
            QuaternionScope();
            Reset();
            Call(Reduction, "Shutdown");
            Check(!(bool)Reduction.GetProperty("Ready", All).GetValue(null), "shutdown disables feature");
            Console.WriteLine("PASS: " + checks + " assertions; game MVID=" + game.ManifestModule.ModuleVersionId);
            Console.WriteLine("Original Managed=" + managed);
            Console.WriteLine("Original metadata/IL, compiled accessors and deterministic data checks in an isolated managed host; no Unity game process, Harmony detours or multiplayer execution.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static Assembly Load(string path) => Type.GetType("Mono.Runtime") != null
        ? Assembly.LoadFrom(path) : Assembly.Load(File.ReadAllBytes(path));
    private static void Log(object sender, object args) => Console.WriteLine("LOG: " + args.GetType().GetProperty("Data").GetValue(args));
    private static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name;
        Assembly loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
        if (loaded != null) return loaded;
        foreach (string dir in new[] { core, managed })
            if (File.Exists(Path.Combine(dir, name + ".dll"))) return Load(Path.Combine(dir, name + ".dll"));
        return null;
    }
    private static Type T(string name) => mod.GetType("SkadiNet." + name, true);
    private static object Call(Type type, string method, params object[] args) => type.GetMethod(method, All).Invoke(null, args);
    private static object Invoke(object instance, string method, params object[] args) => instance.GetType().GetMethod(method, All).Invoke(instance, args);
    private static void Check(bool value, string label) { if (!value) throw new Exception("FAIL: " + label); checks++; }
    private static object Vec(float x, float y = 0, float z = 0) => Activator.CreateInstance(unity.GetType("UnityEngine.Vector3"), x, y, z);
    private static object Quat(float degrees)
    {
        double half = degrees * Math.PI / 360.0;
        return Activator.CreateInstance(unity.GetType("UnityEngine.Quaternion"), 0f, (float)Math.Sin(half), 0f, (float)Math.Cos(half));
    }
    private static bool Test(string name, params object[] args) => (bool)Call(Reduction, name, args);

    private static void Policy()
    {
        Check(Test("SmallPosition", Vec(10), Vec(10.01f)), "idle position jitter suppressed");
        Check(!Test("SmallPosition", Vec(10), Vec(10.03f)), "position beyond deadband retained");
        Check(!Test("SmallPosition", Vec(10), Vec(1000)), "teleport distance retained");
        Check(!Test("SmallPosition", Vec(0), Vec(float.NaN)), "NaN position retained");
        Check(!Test("SmallPosition", Vec(0), Vec(float.PositiveInfinity)), "infinite position retained");
        Check(Test("SmallVelocity", Vec(0.01f), Vec(0.02f)), "nonzero idle velocity jitter suppressed");
        Check(!Test("SmallVelocity", Vec(0.01f), Vec(0)), "exact stop retained");
        Check(!Test("SmallVelocity", Vec(0), Vec(0.000001f)), "smallest restart retained without snapping");
        Check(!Test("SmallVelocity", Vec(0.01f), Vec(-0.01f)), "direction reversal retained");
        Check(!Test("SmallVelocity", Vec(0.01f), Vec(float.NaN)), "NaN velocity retained");
        Check(!Test("SmallVelocity", Vec(0.01f), Vec(1)), "large velocity retained");
        Check(Test("SmallTilt", Quat(0), Quat(0.5f)), "subdegree tilt suppressed");
        Check(!Test("SmallTilt", Quat(0), Quat(2)), "larger tilt retained");
        Check(!Test("SmallTilt", Quat(0), Activator.CreateInstance(unity.GetType("UnityEngine.Quaternion"))), "invalid quaternion retained");
        Check(!Test("IsMoving", Vec(0.01f), Vec(0)), "idle motion noise eligible");
        Check(Test("IsMoving", Vec(0), Vec(0.000001f)), "any movement intent retained");
        Check(Test("IsMoving", Vec(0.051f), Vec(0)), "physical movement retained");
        Check(Test("IsMoving", Vec(float.NaN), Vec(0)), "invalid movement is not idle");
        foreach (string name in new[] { "s_bodyVelocity", "s_velHash" })
            Check((bool)Call(T("ZdoKeyPolicy"), "ShouldNeverCull", game.GetType("ZDOVars").GetField(name).GetValue(null)), name + " bypasses generic reducer");
        Check(!(bool)Call(T("ZdoKeyPolicy"), "ShouldNeverCull", game.GetType("ZDOVars").GetField("s_tiltrot").GetValue(null)), "generic tilt behavior unchanged outside exact scope");
    }

    private static object Id(long user, uint id) => Activator.CreateInstance(T("ZdoIdKey"), All, null, new object[] { user, id }, null);
    private static bool Suppress(object state, string channel, bool moving, bool stopped, bool small, double now)
        => (bool)Invoke(state, "Suppress", Enum.Parse(Channel, channel), moving, stopped, small, now);
    private static void Transitions()
    {
        foreach (string channel in Enum.GetNames(Channel))
        {
            object state = Activator.CreateInstance(T("CreatureSyncState"), true);
            Invoke(state, "Identify", Id(1, 1), 1L, (ushort)1);
            Check(!Suppress(state, channel, false, true, true, 10), channel + " first write retained");
            Check(Suppress(state, channel, false, true, true, 10.1), channel + " repeated jitter suppressed");
            Check(!Suppress(state, channel, false, false, true, 10.2), channel + " tiny physical restart retained");
            Check(Suppress(state, channel, false, false, true, 10.3), channel + " ongoing tiny jitter suppressed");
            Check(!Suppress(state, channel, false, true, true, 10.4), channel + " exact physical stop retained");
            Check(!Suppress(state, channel, true, true, true, 10.5), channel + " movement intent first write retained");
            Check(!Suppress(state, channel, true, false, true, 10.6), channel + " moving update retained");
            Check(!Suppress(state, channel, false, false, true, 10.7), channel + " settling transition retained");
            Check(Suppress(state, channel, false, false, true, 10.8), channel + " settled jitter suppressed");
            Check(!Suppress(state, channel, false, false, true, 11.7), channel + " one second refresh retained");
            Check(!Suppress(state, channel, false, false, false, 11.8), channel + " large change retained");
            Check(!Suppress(state, channel, false, false, true, 1), channel + " clock reset retained");
            Invoke(state, "Identify", Id(1, 1), 2L, (ushort)2);
            Check(!Suppress(state, channel, false, false, true, 1.1), channel + " owner change retained");
            Invoke(state, "Identify", Id(1, 1), 2L, (ushort)4);
            Check(!Suppress(state, channel, false, false, true, 1.2), channel + " owner away and back revision retained");
            Invoke(state, "Identify", Id(1, 2), 2L, (ushort)4);
            Check(!Suppress(state, channel, false, false, true, 1.3), channel + " recycled character new ZDO retained");
        }
    }

    private static void Reset()
    {
        FieldInfo states = Reduction.GetField("_states", All);
        object before = states.GetValue(null);
        object config = T("ModConfig").GetField("Enabled", All).GetValue(null);
        config.GetType().GetProperty("Value").SetValue(config, false);
        Check(!ReferenceEquals(before, states.GetValue(null)), "master disable clears weak state");
        before = states.GetValue(null);
        config.GetType().GetProperty("Value").SetValue(config, true);
        Check(!ReferenceEquals(before, states.GetValue(null)), "master re-enable starts fresh weak state");
    }

    private static void SettledPending()
    {
        foreach (string channel in Enum.GetNames(Channel))
        {
            object state = Activator.CreateInstance(T("CreatureSyncState"), true);
            Invoke(state, "Identify", Id(1, 1), 1L, (ushort)1);
            Suppress(state, channel, false, true, true, 0);
            // Mirrors the game's exact cached-value gate and the cache-store wrapper:
            // an observation changes once, then remains exactly constant forever.
            float cached = 0, observation = 0.01f, published = 0;
            int attempts = 0, writes = 0;
            for (int tick = 1; tick <= 20; tick++)
            {
                if (cached.Equals(observation)) continue;
                attempts++;
                bool skip = Suppress(state, channel, false, true, true, tick / 10.0);
                if (!skip) { published = observation; writes++; }
                if (!(bool)Invoke(state, "HasPending", Enum.Parse(Channel, channel))) cached = observation;
            }
            Check(published == observation && cached == observation && attempts == 10 && writes == 1,
                channel + " settled final value published at refresh, then vanilla gate resumes");
        }
    }

    private static void QuaternionScope()
    {
        Type scopeType = T("CreatureQuaternionWriteScope");
        object first = new object(), second = new object();
        object outer = Activator.CreateInstance(scopeType, All, null, new object[] { first, 1 }, null);
        Check((bool)Call(scopeType, "Contains", first, 1), "exact scope included");
        Check(!(bool)Call(scopeType, "Contains", first, 2) && !(bool)Call(scopeType, "Contains", second, 1), "other ZDO/key excluded");
        object nested = Activator.CreateInstance(scopeType, All, null, new object[] { second, 2 }, null);
        Check((bool)Call(scopeType, "Contains", second, 2) && !(bool)Call(scopeType, "Contains", first, 1), "nested scope exact");
        Invoke(nested, "Dispose");
        Check((bool)Call(scopeType, "Contains", first, 1), "nested scope restores outer");
        Invoke(outer, "Dispose");
        Check(!(bool)Call(scopeType, "Contains", first, 1), "scope leaves no bypass");
    }

    private static void OriginalCacheAccessors()
    {
        object character = FormatterServices.GetUninitializedObject(game.GetType("Character"));
        object sync = FormatterServices.GetUninitializedObject(game.GetType("ZSyncTransform"));
        game.GetType("ZSyncTransform").GetField("m_character", All).SetValue(sync, character);
        object state = Activator.CreateInstance(T("CreatureSyncState"), true);
        Invoke(state, "Identify", Id(1, 8), 1L, (ushort)1);
        object weak = Reduction.GetField("_states", All).GetValue(null);
        Invoke(weak, "Add", character, state);
        foreach (string channel in Enum.GetNames(Channel))
        {
            bool tilt = channel == "Tilt";
            object caller = channel == "Position" || channel == "TransformVelocity" ? sync : character;
            object before = tilt ? Quat(0) : Vec(0);
            object next = tilt ? Quat(0.5f) : Vec(0.01f);
            string helper = "Cache" + channel;
            FieldInfo field = (FieldInfo)Reduction.GetField(channel == "Position" ? "PositionCacheField" : channel == "TransformVelocity" ? "TransformVelocityCacheField" : channel == "BodyVelocity" ? "BodyVelocityCacheField" : "TiltCacheField", All).GetValue(null);
            Call(Reduction, helper, caller, before);
            Check(field.GetValue(caller).Equals(before), channel + " original private cache setter executes");
            Suppress(state, channel, false, true, true, 0);
            Check(Suppress(state, channel, false, true, true, 0.1), channel + " pending observation created");
            Call(Reduction, helper, caller, next);
            Check(field.GetValue(caller).Equals(before), channel + " actual cache wrapper preserves published value");
            Check(!Suppress(state, channel, false, true, true, 1), channel + " pending refresh permitted");
            Call(Reduction, helper, caller, next);
            Check(field.GetValue(caller).Equals(next), channel + " actual cache wrapper advances on refresh");
        }
        object payloadSetting = T("ModConfig").GetField("PayloadReducerStrength", All).GetValue(null);
        object schedulerSetting = T("ModConfig").GetField("SchedulerThroughput", All).GetValue(null);
        payloadSetting.GetType().GetProperty("Value").SetValue(payloadSetting, 0);
        schedulerSetting.GetType().GetProperty("Value").SetValue(schedulerSetting, 0);
        foreach (string channel in Enum.GetNames(Channel))
        {
            Suppress(state, channel, false, true, true, 10);
            Suppress(state, channel, false, true, true, 10.1);
        }
        object published = game.GetType("ZSyncTransform").GetField("m_positionCached", All).GetValue(sync);
        Call(Reduction, "CachePosition", sync, Vec(0.02f));
        Check(game.GetType("ZSyncTransform").GetField("m_positionCached", All).GetValue(sync).Equals(published),
            "creature pending cache remains active with legacy false entry and payload/scheduler sliders zero");
        payloadSetting.GetType().GetProperty("Value").SetValue(payloadSetting, 30);
        schedulerSetting.GetType().GetProperty("Value").SetValue(schedulerSetting, 35);
        game.GetType("ZSyncTransform").GetField("m_characterParentSync", All).SetValue(sync, true);
        Call(Reduction, "CachePosition", sync, Vec(0.02f));
        Check(!(bool)Invoke(state, "HasPending", Enum.Parse(Channel, "Position")) && !(bool)Invoke(state, "HasPending", Enum.Parse(Channel, "TransformVelocity")), "stable parent-sync opt-out clears only transform channels");
        Check((bool)Invoke(state, "HasPending", Enum.Parse(Channel, "BodyVelocity")) && (bool)Invoke(state, "HasPending", Enum.Parse(Channel, "Tilt")), "parent-sync opt-out retains body and tilt channels");
        game.GetType("ZSyncTransform").GetField("m_characterParentSync", All).SetValue(sync, false);
        Check(!Suppress(state, "Position", false, true, true, 10.2), "parent-sync re-entry first position retained");
    }

    private static void ThrowSetter() { setterAttempts++; throw new InvalidOperationException("fixture-original-setter-failure"); }
    private static void SetterFailure()
    {
        object config = T("ModConfig").GetField("Enabled", All).GetValue(null);
        config.GetType().GetProperty("Value").SetValue(config, false);
        object character = FormatterServices.GetUninitializedObject(game.GetType("Character"));
        object sync = FormatterServices.GetUninitializedObject(game.GetType("ZSyncTransform"));
        game.GetType("ZSyncTransform").GetField("m_character", All).SetValue(sync, character);
        object weak = Reduction.GetField("_states", All).GetValue(null);
        foreach (string name in new[] { "_setPosition", "_setVector", "_setQuaternion" })
        {
            object state = Activator.CreateInstance(T("CreatureSyncState"), true);
            Invoke(weak, "Add", character, state);
            FieldInfo field = Reduction.GetField(name, All);
            object saved = field.GetValue(null);
            Type[] args = field.FieldType.GetMethod("Invoke").GetParameters().Select(p => p.ParameterType).ToArray();
            var failing = new DynamicMethod("fail", typeof(void), args, typeof(Program), true);
            ILGenerator il = failing.GetILGenerator();
            il.Emit(OpCodes.Call, typeof(Program).GetMethod("ThrowSetter", All)); il.Emit(OpCodes.Ret);
            field.SetValue(null, failing.CreateDelegate(field.FieldType));
            setterAttempts = 0;
            bool propagated = false;
            try
            {
                if (name == "_setPosition") Call(Reduction, "WritePosition", new object(), Vec(1), sync);
                else if (name == "_setVector") Call(Reduction, "WriteBodyVelocity", new object(), 1, Vec(1), character);
                else Call(Reduction, "WriteTilt", new object(), 1, Quat(1), character);
            }
            catch (TargetInvocationException ex) { propagated = ex.InnerException?.Message == "fixture-original-setter-failure"; }
            finally { field.SetValue(null, saved); }
            object[] lookup = { character, null };
            Check(propagated && setterAttempts == 1, name + " failure propagated without setter retry");
            Check(!(bool)weak.GetType().GetMethod("TryGetValue").Invoke(weak, lookup), name + " failure discards tentative state");
        }
        config.GetType().GetProperty("Value").SetValue(config, true);
    }

    private static void Contracts()
    {
        Type code = harmony.GetType("HarmonyLib.CodeInstruction");
        FieldInfo operand = code.GetField("operand"), opcode = code.GetField("opcode"), labels = code.GetField("labels"), blocks = code.GetField("blocks");
        MethodInfo read = harmony.GetType("HarmonyLib.PatchProcessor").GetMethod("GetOriginalInstructions", new[] { typeof(MethodBase), typeof(ILGenerator) });
        Type listType = typeof(List<>).MakeGenericType(code);
        Func<MethodInfo, IList> original = method => (IList)read.Invoke(null, new object[] { method, null });
        Func<IList, MethodInfo, IList> rewrite = (input, method) =>
        {
            object result = Call(T("CreatureSyncTranspiler"), "Rewrite", input, method);
            return (IList)Activator.CreateInstance(listType, result);
        };
        Func<IList, int> helpers = list => list.Cast<object>().Count(c => (operand.GetValue(c) as MethodInfo)?.DeclaringType == Reduction);
        foreach (string field in new[] { "OwnerSyncMethod", "SyncVelocityMethod", "GroundTiltMethod" })
        {
            var method = (MethodInfo)Reduction.GetField(field, All).GetValue(null);
            Check(method.DeclaringType.Assembly == game && method.IsPrivate, field + " original private target");
            IList input = original(method), output = rewrite(input, method);
            int expected = field == "OwnerSyncMethod" ? 2 : 1;
            Check(helpers(output) == expected * 2, field + " expected exact write/cache callsites replaced");
            Check(helpers(input) == 0, field + " input untouched");
            Check(output.Count == input.Count + expected, field + " only caller arguments inserted");
            foreach (object instruction in output)
            {
                var helper = operand.GetValue(instruction) as MethodInfo;
                if (helper?.DeclaringType != Reduction) continue;
                if (helper.Name.StartsWith("Cache"))
                {
                    Check((OpCode)opcode.GetValue(instruction) == OpCodes.Call && helper.ReturnType == typeof(void) && helper.GetParameters().Length == 2,
                        field + " cache helper replaces stfld stack exactly");
                    continue;
                }
                int index = output.IndexOf(instruction);
                Check((OpCode)opcode.GetValue(output[index - 1]) == OpCodes.Ldarg_0 && (OpCode)opcode.GetValue(instruction) == OpCodes.Call,
                    field + " stack caller then static helper");
                Check(helper.ReturnType == typeof(void) && helper.GetParameters().Last().ParameterType == typeof(object), field + " helper stack signature");
            }
            // If a competing patch changed one relevant write, none of this caller is rewritten.
            input = original(method);
            object replaced = input.Cast<object>().First(c => (operand.GetValue(c) as MethodInfo) == (MethodInfo)Reduction.GetField(field == "OwnerSyncMethod" ? "SetPositionMethod" : field == "SyncVelocityMethod" ? "SetVectorMethod" : "SetQuaternionMethod", All).GetValue(null));
            opcode.SetValue(replaced, OpCodes.Nop); operand.SetValue(replaced, null);
            Check(helpers(rewrite(input, method)) == 0, field + " incomplete shape skips whole caller");

            input = original(method);
            FieldInfo cacheField = (FieldInfo)Reduction.GetField(field == "OwnerSyncMethod" ? "PositionCacheField" : field == "SyncVelocityMethod" ? "BodyVelocityCacheField" : "TiltCacheField", All).GetValue(null);
            object cacheStore = input.Cast<object>().First(c => (OpCode)opcode.GetValue(c) == OpCodes.Stfld && Equals(operand.GetValue(c), cacheField));
            opcode.SetValue(cacheStore, OpCodes.Nop); operand.SetValue(cacheStore, null);
            Check(helpers(rewrite(input, method)) == 0, field + " missing cache store rejects writes too");

            // Preserve branch destinations at the inserted argument, without changing input labels.
            input = original(method);
            output = rewrite(input, method);
            object changed = output.Cast<object>().First(c => (operand.GetValue(c) as MethodInfo)?.DeclaringType == Reduction);
            string helperName = ((MethodInfo)operand.GetValue(changed)).Name;
            MethodInfo setter = (MethodInfo)Reduction.GetField(helperName == "WritePosition" ? "SetPositionMethod" : helperName == "WriteTilt" ? "SetQuaternionMethod" : "SetVectorMethod", All).GetValue(null);
            object call = input.Cast<object>().First(c => (operand.GetValue(c) as MethodInfo) == setter);
            Label label = new DynamicMethod("labels", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel();
            ((IList)labels.GetValue(call)).Add(label);
            output = rewrite(input, method);
            changed = output.Cast<object>().First(c => (operand.GetValue(c) as MethodInfo)?.Name == helperName);
            Check(((IList)labels.GetValue(changed)).Count == 0 && ((IList)labels.GetValue(output[output.IndexOf(changed) - 1])).Contains(label), field + " branch label moved to caller load");
            Check(((IList)labels.GetValue(call)).Contains(label), field + " original label retained");

            input = original(method);
            Type blockType = harmony.GetType("HarmonyLib.ExceptionBlock"), blockEnum = harmony.GetType("HarmonyLib.ExceptionBlockType");
            ((IList)blocks.GetValue(input[0])).Add(Activator.CreateInstance(blockType, Enum.Parse(blockEnum, "BeginExceptionBlock"), null));
            Check(helpers(rewrite(input, method)) == 0, field + " unfamiliar exception region left intact");
        }

        // Execute newly compiled private/public accessors on original CLR-loadable objects.
        object zdo = FormatterServices.GetUninitializedObject(game.GetType("ZDO"));
        game.GetType("ZDO").GetField("m_uid").SetValue(zdo, Activator.CreateInstance(game.GetType("ZDOID"), 99L, (uint)44));
        game.GetType("ZDO").GetProperty("OwnerRevision").SetValue(zdo, (ushort)9);
        object id = ((Delegate)Reduction.GetField("_id", All).GetValue(null)).DynamicInvoke(zdo);
        Check((long)id.GetType().GetField("UserId", All).GetValue(id) == 99 && (uint)id.GetType().GetField("Id", All).GetValue(id) == 44, "original identity accessor executes");
        Check((ushort)((Delegate)Reduction.GetField("_ownerRevision", All).GetValue(null)).DynamicInvoke(zdo) == 9, "original owner revision accessor executes");
    }
}

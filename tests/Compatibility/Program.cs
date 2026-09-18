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
            object config = Activator.CreateInstance(bep.GetType("BepInEx.Configuration.ConfigFile"),
                new object[] { Path.Combine(sandbox, "SkadiNet.cfg"), false });
            config.GetType().GetProperty("SaveOnConfigSet").SetValue(config, false);
            Call(ModType("ModConfig"), "Bind", config);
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
            Console.WriteLine("PASS: " + checks + " assertions; MVID=" + game.ManifestModule.ModuleVersionId);
            using (var sha = SHA256.Create()) Console.WriteLine("Mod SHA256=" + BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(args[0]))).Replace("-", ""));
            Console.WriteLine("Original Managed=" + managed);
            Console.WriteLine("Managed CLR data/IL tests only. No Unity initialization, Harmony detours or multiplayer execution.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static Assembly Load(string path) => Assembly.Load(File.ReadAllBytes(path));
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
        var idType = game.GetType("ZDOID");
        var extra = game.GetType("ZDOExtraData");
        Type[] types = { typeof(float), unity.GetType("UnityEngine.Vector3"), unity.GetType("UnityEngine.Quaternion"), typeof(int), typeof(long), typeof(string), typeof(byte[]) };
        object[] values = { 1f, Activator.CreateInstance(types[1]), Activator.CreateInstance(types[2]), 1, 1L, "value", new byte[] { 1, 2 } };
        string[] storage = { "s_floats", "s_vec3", "s_quats", "s_ints", "s_longs", "s_strings", "s_byteArrays" };
        foreach (string name in new[] { "s_playerID", "s_rudder", "s_health" })
            for (int i = 0; i < types.Length; i++)
            {
                object zdo = NewZdo();
                object id = zdo.GetType().GetField("m_uid").GetValue(zdo);
                object key = game.GetType("ZDOVars").GetField(name).GetValue(null);
                // Seed isolated original storage directly. Dedicated-server Pool<T>.Create
                // depends on Mono's netstandard facade, which desktop CLR cannot execute.
                // The unchanged original GetData and the mod's actual classifier run below.
                var store = (IDictionary)extra.GetField(storage[i], All).GetValue(null);
                Type dictionaryType = store.GetType().GetGenericArguments()[1];
                object dictionary = Activator.CreateInstance(dictionaryType);
                dictionaryType.GetMethod("Add", new[] { typeof(int), types[i] }).Invoke(dictionary, new[] { key, values[i] });
                store.Add(id, dictionary);
                Classify(zdo, name == "s_playerID", name == "s_rudder", name + "/group" + i);
            }
        Classify(NewZdo(), false, false, "empty data");
        Classify(null, true, false, "null ZDO");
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
            object[] args = { invalid, false, false };
            Call(Policy, "ClassifyGroup", args);
            Check((bool)args[1], "invalid group fails closed");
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

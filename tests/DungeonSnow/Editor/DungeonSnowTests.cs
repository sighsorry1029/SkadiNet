using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using UnityEngine;

// Copy this file into Assets/Editor of an empty Unity project matching the game.
// Set GAME_MANAGED to the role's original Managed folder, BEP_CORE to BepInEx/core and SKD to the merged DLL.
// Run Unity -batchmode -nographics -quit -projectPath <project> -executeMethod DungeonSnowTests.Run -logFile <log>.
// Start a fresh process per original DLL set and require DUNGEON_SNOW_PASS. This fixture does not start a live peer.
public static class DungeonSnowTests
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static Assembly game, mod;
    private static Type layer, zdoList;
    private static int checks;
    private static uint sequence;
    private static Type Game(string name) => game.GetType(name, true);
    private static Type Mod(string name) => mod.GetType("SkadiNet." + name, true);
    private static object Raw(Type type) => FormatterServices.GetUninitializedObject(type);
    private static FieldInfo Field(Type type, string field) => type.GetField(field, Members);
    private static object Get(object instance, string name) => Field(instance.GetType(), name).GetValue(instance);
    private static void Set(object instance, string name, object value) => Field(instance.GetType(), name).SetValue(instance, value);
    private static void Static(Type type, string name, object value) => Field(type, name).SetValue(null, value);
    private static object Call(Type type, string name, params object[] args) => type.GetMethod(name, Members).Invoke(null, args);
    private static IList List(params object[] objects)
    {
        var result = (IList)Activator.CreateInstance(zdoList);
        foreach (object obj in objects) result.Add(obj);
        return result;
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Debug.Log("DUNGEON_SNOW " + ++checks + " " + label);
    }

    private static object Zdo(int prefab, Vector3 point)
    {
        object zdo = Raw(Game("ZDO"));
        Set(zdo, "m_uid", Activator.CreateInstance(Game("ZDOID"), 1234L, ++sequence));
        Set(zdo, "m_prefab", prefab);
        Set(zdo, "m_position", point);
        return zdo;
    }

    public static void Run()
    {
        string managed = Environment.GetEnvironmentVariable("GAME_MANAGED");
        string core = Environment.GetEnvironmentVariable("BEP_CORE");
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            foreach (string dir in new[] { managed, core })
            {
                string file = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll");
                if (File.Exists(file)) return Assembly.LoadFrom(file);
            }
            return null;
        };
        Assembly.LoadFrom(Path.Combine(core, "0Harmony.dll"));
        Assembly.LoadFrom(Path.Combine(managed, "assembly_utils.dll"));
        game = Assembly.LoadFrom(Path.Combine(managed, "assembly_valheim.dll"));
        mod = Assembly.LoadFrom(Environment.GetEnvironmentVariable("SKD"));
        Call(Mod("ReflectionCache"), "Initialize");
        layer = Mod("DungeonLayerFilter");
        zdoList = typeof(List<>).MakeGenericType(Game("ZDO"));
        var gameObject = new GameObject("synthetic scene");
        gameObject.SetActive(false);
        var scene = gameObject.AddComponent(Game("ZNetScene"));
        var net = gameObject.AddComponent(Game("ZNet"));
        var player = gameObject.AddComponent(Game("Player"));
        Static(Game("ZNetScene"), "s_instance", scene);
        Static(Game("ZNet"), "m_instance", net);
        Static(Game("ZNet"), "m_isServer", true);
        Static(Game("Player"), "m_localPlayer", player);
        var generator = Raw(Game("WorldGenerator"));
        Set(generator, "m_world", Raw(Game("World")));
        Static(Game("WorldGenerator"), "m_instance", generator);
        var biome = Game("WorldGenerator").GetMethod("GetBiome", new[] { typeof(Vector3) });
        Vector3 north = Vector3.zero;
        for (int z = 110; z < 153 && north == Vector3.zero; z++)
            for (int x = -30; x < 0; x++)
            {
                Vector3 point = new Vector3(x * 64, 0, z * 64);
                Vector3 diagonal = point - new Vector3(64, 0, 64);
                if (biome.Invoke(generator, new object[] { point }).ToString() == "DeepNorth" &&
                    biome.Invoke(generator, new object[] { diagonal }).ToString() != "DeepNorth")
                {
                    north = point;
                    break;
                }
            }
        Check(north != Vector3.zero, "found a negative-X Deep North sector with an ordinary diagonal neighbor");
        const int ordinary = 20723;
        object opposite = Zdo(ordinary, north + Vector3.up * 1700f);
        object south = Zdo(ordinary, Vector3.up * 1700f);
        object proxy = Zdo((int)Call(layer, "StableHash", "LocationProxy"), Vector3.up * 1700f);
        Static(layer, "_alwaysLoad", Call(layer, "CreateBaseAlwaysLoad"));
        IList near = List(south);
        Call(layer, "FilterClientCandidates", near, List());
        Check(near.Count == 1, "inactive filter leaves scene candidates intact");
        Static(layer, "_active", true);
        var readiness = Game("TerrainComp").GetMethod("IsAreaReadyForSnow", Members);
        bool checksSnow = readiness != null;
        near = List(south, proxy, opposite);
        IList far = List(proxy, opposite, south);
        Call(layer, "FilterClientCandidates", near, far);
        Check(!near.Contains(south) && near.Contains(proxy) && near.Contains(opposite) == checksSnow,
            "near honors the original allowlist, ordinary south objects and the game snow contract");
        Check(!far.Contains(proxy) && !far.Contains(south) && far.Contains(opposite) == checksSnow,
            "distant list retains original restrictive policy except around northern snow");
        near = List(opposite, south, proxy);
        Call(layer, "FilterAreaReadyCandidates", Vector3.zero, near);
        Check(!near.Contains(south) && near.Contains(proxy) && near.Contains(opposite) == checksSnow,
            "loading probes include both northern layers and preserve the normal near policy");

        var peer = Raw(Game("ZNetPeer"));
        var rpc = Raw(Game("ZRpc"));
        Set(peer, "m_rpc", rpc);
        Set(peer, "m_refPos", Vector3.zero);
        near = List(opposite, south);
        Call(layer, "FilterServerCandidates", peer, near, List());
        Check(near.Count == 2, "server does not thin an unnegotiated peer");
        var state = Call(Mod("FeatureNegotiation"), "GetOrCreateByRpc", rpc);
        Set(state, "HandshakeSent", true);
        Set(state, "HandshakeReceived", true);
        Set(state, "RemoteCapabilities", Enum.Parse(Mod("PeerFeatureFlags"), "DungeonLayers"));
        near = List(opposite, south, proxy);
        far = List(opposite, south);
        Call(layer, "FilterServerCandidates", peer, near, far);
        Check(near.Contains(proxy) && !near.Contains(south) && !far.Contains(south) &&
            near.Contains(opposite) == checksSnow && far.Contains(opposite) == checksSnow,
            "negotiated remote peer uses northern policy in both gathers without a TerrainComp record in either");
        Check(!(bool)Call(layer, "IsOwnershipCandidateAllowed", north, north + Vector3.up * 1700f),
            "cross-layer ownership qualification remains unchanged");
        if (checksSnow) CheckReadiness(gameObject, net, scene, north, ordinary, opposite, readiness);
        Static(Game("Player"), "m_localPlayer", null);
        near = List(south);
        Call(layer, "FilterClientCandidates", near, List());
        Check(near.Count == 1, "dedicated process leaves client creation list untouched");
        Debug.Log("DUNGEON_SNOW_PASS " + checks + " " + game.ManifestModule.ModuleVersionId);
    }

    private static void CheckReadiness(GameObject root, Component net, Component scene, Vector3 north,
        int ordinary, object opposite, MethodInfo readiness)
    {
        root.transform.position = north;
        var terrain = root.AddComponent(Game("TerrainComp"));
        var zones = Raw(Game("ZoneSystem"));
        foreach (var field in new[] { "m_zones", "m_loadingObjectsInZones" })
            Set(zones, field, Activator.CreateInstance(Field(Game("ZoneSystem"), field).FieldType));
        Static(Game("ZoneSystem"), "s_instance", zones);
        var mgr = Raw(Game("ZDOMan"));
        Static(Game("ZDOMan"), "s_instance", mgr);
        foreach (var field in new[] { "m_visitedSectorIndices", "m_portalObjects" })
            Set(mgr, field, Activator.CreateInstance(Field(Game("ZDOMan"), field).FieldType));
        var sectors = Array.CreateInstance(zdoList, 512 * 512);
        Set(mgr, "m_objectsBySector", sectors);
        var registeredZones = (IDictionary)Get(zones, "m_zones");
        var getZone = Game("ZoneSystem").GetMethod("GetZone", new[] { typeof(Vector3) });
        var index = Game("ZoneSystem").GetMethod("GetSectorIndex", new[] { typeof(Vector3) });
        object zone = getZone.Invoke(null, new object[] { north });
        Func<bool> ready = () => (bool)readiness.Invoke(terrain, null);
        Check(!ready(), "native readiness rejects a missing center zone");
        registeredZones.Add(zone, null);
        Check(ready(), "native readiness accepts an empty loaded center");
        var loading = (IDictionary)Get(zones, "m_loadingObjectsInZones");
        loading.Add(zone, List());
        Check(!ready(), "native readiness rejects a zone still loading");
        loading.Clear();
        var prefabs = (IDictionary)Get(scene, "m_namedPrefabs");
        prefabs.Add(ordinary, root);
        var instances = (IDictionary)Get(scene, "m_instances");
        var view = root.AddComponent(Game("ZNetView"));
        // Supply a normal roof in the neighboring zone, while the local reference is in the dungeon.
        Vector3 neighbor = north - new Vector3(64, 0, 64);
        object roof = Zdo(ordinary, neighbor + Vector3.up * 5);
        object underground = Zdo(ordinary, neighbor + Vector3.down * 40);
        registeredZones.Add(getZone.Invoke(null, new object[] { neighbor }), null);
        foreach (var pair in new[] { (north, opposite), (neighbor, roof) })
        {
            object sector = index.Invoke(null, new object[] { pair.Item1 });
            sectors.SetValue(pair.Item2 == roof ? List(roof, underground) : List(opposite), Convert.ToInt32(Get(sector, "Sector")));
        }
        Check(!ready(), "valid missing objects keep original readiness false");
        Set(net, "m_referencePosition", north + Vector3.up * 1700f);
        IList near = List(roof, opposite);
        Call(layer, "FilterClientCandidates", near, List());
        Check(near.Count == 2, "surface roof and dungeon object survive entry grace");
        Static(layer, "_previousLayerUntil", 0d);
        near = List(roof, underground, opposite);
        Call(layer, "FilterClientCandidates", near, List());
        Check(near.Count == 3, "above- and below-ground objects in the diagonal non-snow sector survive after grace expires");
        instances.Add(opposite, view);
        Check(!ready(), "the real snow check still waits for the ordinary neighboring roof");
        instances.Add(roof, view);
        Check(!ready(), "the real snow check still waits for the underground object");
        instances.Add(underground, view);
        Check(ready(), "the real snow check proceeds only after all instances exist");
        instances.Remove(roof);
        registeredZones.Remove(getZone.Invoke(null, new object[] { neighbor }));
        Check(ready(), "original readiness excludes an unloaded neighboring zone");
        Static(Game("WorldGenerator"), "m_instance", null);
        near = List(Zdo(ordinary, Vector3.zero));
        Call(layer, "FilterClientCandidates", near, List());
        Check(near.Count == 1, "world transition preserves candidates while biome information is unavailable");
        var replacement = Raw(Game("WorldGenerator"));
        var menuWorld = Raw(Game("World"));
        Set(menuWorld, "m_menu", true);  // This generator produces no Deep North at the same coordinates.
        Set(replacement, "m_world", menuWorld);
        Static(Game("WorldGenerator"), "m_instance", replacement);
        near = List(roof);
        Call(layer, "FilterClientCandidates", near, List());
        Check(near.Count == 0, "world change invalidates the previous world's cached snow region");
    }
}

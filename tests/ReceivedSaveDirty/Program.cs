using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using HarmonyLib;
using BepInEx.Configuration;
using UnityEngine;
using TextConsole = System.Console;

internal static class Program
{
    [DllImport("mono-2.0-sgen.dll", CallingConvention=CallingConvention.Cdecl)] static extern void mono_add_internal_call(string name,IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate float Clock();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Offset();
    static readonly Clock FakeClock=()=>1f; static readonly Offset FakeOffset=()=>0;
    [StructLayout(LayoutKind.Sequential)] struct Rotation { public float X, Y, Z, W; }
    [StructLayout(LayoutKind.Sequential)] struct Angles { public float X, Y, Z; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Euler(ref Rotation rotation, out Angles angles);
    static readonly Euler IdentityEuler = ToIdentityEuler;
    static bool unsupportedRotation;

    static void ToIdentityEuler(ref Rotation rotation, out Angles angles)
    {
        if (rotation.X != 0f || rotation.Y != 0f || rotation.Z != 0f || rotation.W != 1f)
            unsupportedRotation = true;
        angles = default;
    }
    static int Main(string[] args)
    {
        if(args.Length<3)return 2;
        AppDomain.CurrentDomain.AssemblyResolve+=(_,e)=>{foreach(string dir in args.Skip(1).Take(2)){string path=Path.Combine(dir,new AssemblyName(e.Name).Name+".dll");if(File.Exists(path))return Assembly.LoadFrom(path);}return null;};
        mono_add_internal_call("UnityEngine.Time::get_time",Marshal.GetFunctionPointerForDelegate(FakeClock));
        mono_add_internal_call("UnityEngine.Object::GetOffsetOfInstanceIDInCPlusPlusObject",Marshal.GetFunctionPointerForDelegate(FakeOffset));
        // Valheim 1.0.30 initializes ZDO's shared identity rotation through this Unity call.
        mono_add_internal_call("UnityEngine.Quaternion::Internal_ToEulerRad_Injected",Marshal.GetFunctionPointerForDelegate(IdentityEuler));
        try
        {
            int result=(int)typeof(Program).Assembly.GetType("Checks").GetMethod("Run",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,new object[]{args});
            if (unsupportedRotation) throw new InvalidOperationException("Test fixture received a nonidentity quaternion.");
            return result;
        }
        catch(Exception ex){TextConsole.Error.WriteLine(ex);return 1;}
    }
}
internal static partial class Checks
{
    const BindingFlags F=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
    static int checks; static ZDOMan manager; static ZRpc rpc; static ZDO ordinary,portal;
    static Assembly mod;
    static Type feature, reader;
    static HashSet<ZoneSystem.ChunkIndex>[] dirty; static bool[] portalDirty;
    static object Raw(Type t)=>FormatterServices.GetUninitializedObject(t);
    static void Set(object target,string name,object value)=>target.GetType().GetField(name,F).SetValue(target,value);
    static void Static(Type t,string name,object value)=>t.GetField(name,F).SetValue(null,value);
    static object Call(object target,string name,params object[] args)=>target.GetType().GetMethod(name,F).Invoke(target,args);
    static void Check(bool b,string message){checks++;if(!b)throw new Exception(message);TextConsole.WriteLine("OK "+message);}
    [MethodImpl(MethodImplOptions.NoInlining)] static int Run(string[] args)
    {
        TextConsole.WriteLine("Original="+typeof(ZDO).Assembly.Location+" MVID="+typeof(ZDO).Module.ModuleVersionId);
        mod=Assembly.LoadFrom(args[0]);
        if(args.Length>3 && args[3] != "--mods")
        {
            var fingerprint=mod.GetType("SkadiNet.CandidateCacheContract").GetMethod("Fingerprint",F);
            foreach(var item in new[]{Tuple.Create(typeof(ZDOMan),"RPC_ZDOData"),Tuple.Create(typeof(ZDOMan),"SetDirtySector"),
                Tuple.Create(typeof(ZDOMan),"SetDirtyPortals"),Tuple.Create(typeof(ZDOMan),"SetDirtyChunks"),Tuple.Create(typeof(ZDOMan),"get_DirtyChunks"),
                Tuple.Create(typeof(ZDOMan),"set_DirtyPortalObjects"),Tuple.Create(typeof(ZDO),"get_Persistent"),Tuple.Create(typeof(ZDO),"GetPrefab"),
                Tuple.Create(typeof(ZNet),"get_instance"),Tuple.Create(typeof(ZNet),"IsServer"),Tuple.Create(typeof(Game),"get_instance"),Tuple.Create(typeof(Game),"get_PortalPrefabHash")})
            {
                var method=item.Item1.GetMethod(item.Item2,F);
                TextConsole.WriteLine(item.Item1.Name+"."+item.Item2+"="+fingerprint.Invoke(null,new object[]{method}));
            }
            var code=PatchProcessor.GetOriginalInstructions(typeof(ZDOMan).GetMethod("RPC_ZDOData",F));
            for(int i=0;i<code.Count;i++)if(code[i].operand is MethodInfo m && m.Name=="Deserialize")
                for(int j=i-5;j<i+8;j++)TextConsole.WriteLine(j+" "+code[j]);
            return 0;
        }
        string sandbox=Path.Combine(Path.GetTempPath(),"SkadiNet-received-save-"+Guid.NewGuid());
        AccessTools.Method(typeof(BepInEx.Paths),"SetExecutablePath").Invoke(null,new object[]{
            Path.Combine(sandbox,"valheim.exe"),Path.Combine(sandbox,"BepInEx"),args[1],new[]{args[2],args[1]}});
        var config=new ConfigFile(Path.Combine(sandbox,"SkadiNet.cfg"),false){SaveOnConfigSet=false};
        Invoke(mod.GetType("SkadiNet.ModConfig"),"Bind",config); Invoke(mod.GetType("SkadiNet.ReflectionCache"),"Initialize");
        feature=mod.GetType("SkadiNet.ReceivedSaveDirtyPatch",true);reader=mod.GetType("SkadiNet.DeserializeReaderOptimization",true);
        var log=new BepInEx.Logging.ManualLogSource("ReceivedSaveDirtyTest");log.LogEvent+=(s,e)=>TextConsole.WriteLine("LOG: "+e.Data);
        mod.GetType("SkadiNet.Plugin").GetField("Log",F).SetValue(null,log);
        var harness=new Harmony("received-save-dirty.tests.environment");
        var observer = mod.GetType("SkadiNet.ClientStutterGuardZdoDataPatch", true);
        var plugin = new Harmony((string)mod.GetType("SkadiNet.Plugin", true).GetField("PluginGuid", F).GetRawConstantValue());
        var receive = typeof(ZDOMan).GetMethod("RPC_ZDOData", F);
        harness.Patch(AccessTools.PropertyGetter(typeof(Application),"persistentDataPath"),prefix:new HarmonyMethod(typeof(Checks),nameof(FakePath)));
        harness.Patch(AccessTools.Method(typeof(ZLog),"Log"),prefix:new HarmonyMethod(typeof(Checks),nameof(SkipLog)));
        try
        {
            Setup();
            Check(SaveCandidates().Count==0,"Clean already-mapped ordinary and portal objects have no save candidates");
            Receive(ordinary,2,20);
            Check(ordinary.GetInt(99)==20 && ordinary.DataRevision==2,"Original RPC_ZDOData accepted new revision/value");
            Check(dirty[0].Count==0 && !portalDirty[0],"Original unchanged-position remote update left save marks clean");
            Check(SaveCandidates().Count==0,"Original GetSaveClonePerChunk omits accepted changed ordinary object");
            plugin.CreateClassProcessor(observer).Patch();
            Check(Harmony.GetPatchInfo(receive).Prefixes.Any(p => p.owner == plugin.Id && p.PatchMethod == observer.GetMethod("Prefix", F)),
                "Production stutter observer registered before save marker");
            Invoke(reader,"Install");Check((bool)Invoke(reader,"CanOptimize"),"Product allocation-reduced reader is active");
            Invoke(feature,"Install");Check((bool)Invoke(feature,"CanMark"),"Product receive callsite marking installs");
            Check((bool)Invoke(reader,"CanOptimize"),"Receive marking does not disable the reader optimization");
            ExistingAndAdmission();
            PersistenceAndCreation();
            SaveTiming();
            PartialPackets();
            MovementAndTombstones();
            HookBoundaries();
            ObserverBoundaries(plugin, observer, receive);
            if (args.Length > 3) ReviewedReceiveMods(receive, args[4], args[5]);
            Check((bool)Invoke(reader,"CanOptimize"),"Reader optimization remains active after all receive cases");
            SetMaster(false);Setup();Receive(ordinary,2,20);
            Check(dirty[0].Count==0 && !portalDirty[0],"Master OFF preserves original receive marking");
            SetMaster(true);Invoke(feature,"Shutdown");Setup();Receive(ordinary,2,20);
            Check(dirty[0].Count==0 && !portalDirty[0],"Shutdown removes only the product receive hook");
            Check(Harmony.GetPatchInfo(receive).Prefixes.Any(p => p.owner == plugin.Id && p.PatchMethod == observer.GetMethod("Prefix", F)),
                "Save feature shutdown leaves stutter observer installed");
            Check((bool)Invoke(reader,"CanOptimize"),"Reader remains active after receive feature shutdown");
            TextConsole.WriteLine("PASS "+checks+" assertions. Original receive/save selection plus actual product hooks. No disk save, world load or network.");
            return 0;
        }
        finally{Invoke(feature,"Shutdown");Invoke(reader,"Shutdown");plugin.UnpatchSelf();harness.UnpatchSelf();}
    }
    static object Invoke(Type type,string name,params object[] args)=>type.GetMethod(name,F).Invoke(null,args);
    static void SetMaster(bool enabled)=>((ConfigEntry<bool>)mod.GetType("SkadiNet.ModConfig").GetField("Enabled",F).GetValue(null)).Value=enabled;
    static bool HasCandidate(ZDO z)=>SaveCandidates().Any(c=>c.Item2.Any(v=>v.m_uid==z.m_uid));
    static void ExistingAndAdmission()
    {
        Setup();byte[] packet=Packet(Record(ordinary,2,20)).GetArray();
        var wire=new ZPackage(packet);Call(manager,"RPC_ZDOData",rpc,wire);
        Check(ordinary.GetInt(99)==20 && ordinary.DataRevision==2,"Accepted ordinary value/revision remain original");
        Check(packet.SequenceEqual(wire.GetArray()),"Receive hook does not change packet bytes");
        Check(dirty[0].Count>0 && !portalDirty[0] && HasCandidate(ordinary),"Existing fixed-position persistent update enters original save candidates");
        ClearDirty();Receive(portal,2,30);
        Check(portal.GetInt(99)==30 && portal.DataRevision==2 && portalDirty[0],"Existing portal data marks its separate save bucket");
        Check(SaveCandidates().Any(c=>c.Item1.Equals(ZoneSystem.ChunkPortal)&&c.Item2.Any(z=>z.m_uid==portal.m_uid)),"Existing portal enters original portal save candidates");
        ClearDirty();Receive(ordinary,2,999);Receive(ordinary,1,888);
        Check(ordinary.GetInt(99)==20 && ordinary.DataRevision==2 && dirty[0].Count==0,"Equal and lower revisions still skip Deserialize and marking");
        Call(manager,"RPC_ZDOData",rpc,Packet(Record(ordinary,2,999,ownerRevision:2,owner:888)));
        Check(ordinary.GetInt(99)==20 && ordinary.OwnerRevision==2 && ordinary.GetOwner()==888 && dirty[0].Count==0,"Owner-only stale-data branch stays unchanged");
        Call(manager,"RPC_ZDOData",(ZRpc)Raw(typeof(ZRpc)),Packet(Record(ordinary,3,999)));
        Check(ordinary.GetInt(99)==20 && ordinary.DataRevision==2 && dirty[0].Count==0,"Unknown peer still returns before accepting data or marking");
        Setup();Static(typeof(ZNet),"m_isServer",false);Receive(ordinary,2,20);Receive(portal,2,30);
        Check(ordinary.GetInt(99)==20 && portal.GetInt(99)==30 && dirty[0].Count==0 && !portalDirty[0],"Client receive behavior stays unchanged without new save work");
    }
    static void PersistenceAndCreation()
    {
        Setup();ordinary.Persistent=false;Receive(ordinary,2,20,false);
        Check(!ordinary.Persistent && ordinary.GetInt(99)==20 && dirty[0].Count==0,"Always nonpersistent update adds no save work");
        Receive(ordinary,3,30,true);
        Check(ordinary.Persistent && dirty[0].Count>0 && HasCandidate(ordinary),"Nonpersistent to persistent transition enters save candidates");
        Setup();Receive(ordinary,2,20,false);
        Check(!ordinary.Persistent && ordinary.GetInt(99)==20 && dirty[0].Count==0 && SaveCandidates().Count==0,
            "Persistent to nonpersistent preserves original behavior; prior disk removal policy is outside this fix");
        Setup();Receive(portal,2,20,false);
        Check(!portal.Persistent && !portalDirty[0],"Persistent to nonpersistent portal is not reclassified or removed by this fix");
        Setup();var fresh=NewZdo(20,1000);Receive(fresh,2,20);
        var accepted=manager.GetZDO(fresh.m_uid);
        Check(accepted!=null && !ReferenceEquals(accepted,fresh) && accepted.GetInt(99)==20 && accepted.DataRevision==2,"Original create path handles a new persistent ZDO");
        Check(dirty[0].Count>0 && HasCandidate(accepted),"New persistent ZDO is marked after successful Deserialize");
        Setup();fresh=NewZdo(21,1000);Receive(fresh,2,20,false);accepted=manager.GetZDO(fresh.m_uid);
        Check(accepted!=null && !accepted.Persistent && dirty[0].Count==0 && !HasCandidate(accepted),"New nonpersistent ZDO stays unsaved");
        Setup();fresh=NewZdo(22,2000);Receive(fresh,2,20);accepted=manager.GetZDO(fresh.m_uid);
        Check(accepted!=null && portalDirty[0] && HasCandidate(accepted),"Original new portal registration and save selection remain intact");
    }
    static void SaveTiming()
    {
        foreach(bool success in new[]{true,false})
        {
            Setup();Receive(ordinary,2,20);var selected=SaveCandidates();
            Check(selected.Any(c=>c.Item2.Any(z=>z.m_uid==ordinary.m_uid)),"Update before save selection is selected: completion="+success);
            Call(manager,"BeginSave");Receive(ordinary,3,30);Receive(portal,2,40);
            Check(dirty[1].Count>0 && portalDirty[1],"During-save ordinary/portal updates use bucket 1: completion="+success);
            manager.EndSave(success);Call(manager,"UpdateSaveState");
            Check(dirty[0].Count>0 && dirty[1].Count==0 && portalDirty[0] && !portalDirty[1],"Save completion retains pending ordinary/portal work: completion="+success);
            Check(HasCandidate(ordinary)&&HasCandidate(portal),"Following save selects both pending objects: completion="+success);
        }
    }
    static void PartialPackets()
    {
        Setup();var failed=Packet(Record(ordinary,2,20,truncated:true));
        Check(Fails(failed),"Truncated first object propagates original receive failure");
        Check(dirty[0].Count==0 && !portalDirty[0],"Failed first Deserialize is not marked successful");
        Check(ordinary.DataRevision==2,"Original revision-before-Deserialize ordering is retained on failure");
        Setup();failed=Packet(Record(ordinary,2,20),Record(portal,2,30,truncated:true));
        Check(Fails(failed),"Truncated later object propagates original receive failure");
        Check(ordinary.GetInt(99)==20 && dirty[0].Count>0 && !portalDirty[0],"Earlier successful object is marked despite later Deserialize failure");
        Check(HasCandidate(ordinary),"Earlier successful object still enters save candidates after later failure");
        Setup();failed=Packet(Record(ordinary,2,20));byte[] bytes=failed.GetArray();failed=new ZPackage(bytes.Take(bytes.Length-1).ToArray());
        Check(Fails(failed) && dirty[0].Count>0,"Truncated outer terminator does not erase earlier success marking");
    }
    static void MovementAndTombstones()
    {
        Setup();Call(manager,"RPC_ZDOData",rpc,Packet(Record(ordinary,2,20,position:new Vector3(1,0,1))));
        Check(ordinary.GetPosition()==new Vector3(1,0,1) && HasCandidate(ordinary),"Same-sector remote movement and save marking coexist");
        Setup();Call(manager,"RPC_ZDOData",rpc,Packet(Record(ordinary,2,20,position:new Vector3(640,0,0))));
        Check(ordinary.GetPosition()==new Vector3(640,0,0) && dirty[0].Count>0 && HasCandidate(ordinary),"Cross-sector invalidation/relocation behavior remains intact");
        Setup();var tombstone=NewZdo(44,1000);
        ((Dictionary<ZDOID,long>)typeof(ZDOMan).GetField("m_deadZDOs",F).GetValue(manager))[tombstone.m_uid]=1;
        Receive(tombstone,2,20);var accepted=manager.GetZDO(tombstone.m_uid);
        var destroys=(List<ZDOID>)typeof(ZDOMan).GetField("m_destroySendList",F).GetValue(manager);
        Check(accepted!=null && accepted.GetOwner()==111 && destroys.SequenceEqual(new[]{tombstone.m_uid}),"New tombstoned ZDO still transfers owner and queues original destruction");
        Check(accepted.GetInt(99)==20 && accepted.DataRevision==2 && dirty[0].Count>0,"Marker does not bypass Deserialize or alter tombstone data revision");
    }
    static void HookBoundaries()
    {
        MethodInfo target=typeof(ZDOMan).GetMethod("RPC_ZDOData",F);
        var foreign=new Harmony("received-save-dirty.tests.foreign");
        try
        {
            foreign.Patch(target,prefix:new HarmonyMethod(typeof(Checks),nameof(Noop)));
            Check(!(bool)Invoke(feature,"CanMark"),"Late foreign receive hook suspends added marker");
            Setup();Receive(ordinary,2,20);
            Check(ordinary.GetInt(99)==20 && dirty[0].Count==0,"Late hook fallback retains original receive behavior");
            Invoke(feature,"Shutdown");Invoke(feature,"Install");
            Check(!(bool)Invoke(feature,"CanMark"),"Pre-existing foreign receive hook prevents installation");
            Check(Harmony.GetPatchInfo(target).Prefixes.Any(p=>p.owner==foreign.Id),"Product fallback preserves the foreign hook");
        }
        finally{foreign.UnpatchSelf();}
        Invoke(feature,"Install");Check((bool)Invoke(feature,"CanMark"),"Explicit clean reinstall succeeds");
        try
        {
            foreign.Patch(target,transpiler:new HarmonyMethod(typeof(Checks),nameof(Passthrough)));
            Check(!(bool)Invoke(feature,"CanMark"),"Foreign receive transpiler also suspends marker");
            Setup();Receive(ordinary,2,20);Check(ordinary.GetInt(99)==20 && dirty[0].Count==0,"Foreign transpiler fallback retains receiving");
        }
        finally{foreign.UnpatchSelf();}
        Check((bool)Invoke(feature,"CanMark"),"Removing late foreign hook restores reviewed receive contract");
        var original=PatchProcessor.GetOriginalInstructions(target);
        var malformed=original.Select(c=>new CodeInstruction(c)).ToList();
        int i=malformed.FindIndex(c=>c.operand is MethodInfo m&&m.Name=="Deserialize");malformed[i].opcode=OpCodes.Nop;malformed[i].operand=null;
        var unchanged=((IEnumerable<CodeInstruction>)Invoke(feature,"Transpile",malformed)).ToList();
        Check(!unchanged.Any(c=>c.operand is MethodInfo m&&m.DeclaringType==feature),"Missing Deserialize boundary fails without inserting partial hook");
    }
    static void Noop() { }
    static void ObserverBoundaries(Harmony plugin, Type observer, MethodInfo receive)
    {
        var foreign = new Harmony("received-save-dirty.tests.observer-identity");
        var observerMethod = observer.GetMethod("Prefix", F);
        plugin.UnpatchSelf();
        Check((bool)Invoke(feature, "CanMark"), "Marker stays active without the observer");
        try
        {
            foreign.Patch(receive, prefix: new HarmonyMethod(observerMethod));
            Check(!(bool)Invoke(feature, "CanMark"), "A matching prefix method under another owner suspends marking");
        }
        finally { foreign.UnpatchSelf(); }
        plugin.Patch(receive, prefix: new HarmonyMethod(typeof(Checks), nameof(Noop)));
        Check(!(bool)Invoke(feature, "CanMark"), "A different prefix under the plugin owner suspends marking");
        plugin.UnpatchSelf();
        plugin.CreateClassProcessor(observer).Patch();
        Check((bool)Invoke(feature, "CanMark"), "A late production observer coexists with an installed marker");
        plugin.Patch(receive, prefix: new HarmonyMethod(observerMethod));
        Check(!(bool)Invoke(feature, "CanMark"), "Duplicate observer registration suspends marking");
        plugin.UnpatchSelf();
        plugin.CreateClassProcessor(observer).Patch();
    }
    static IEnumerable<CodeInstruction> Passthrough(IEnumerable<CodeInstruction> instructions)=>instructions;
    static bool Fails(ZPackage packet){try{Call(manager,"RPC_ZDOData",rpc,packet);return false;}catch(TargetInvocationException e){return e.InnerException is EndOfStreamException;}}
    static bool SkipLog()=>false;
    static bool FakePath(ref string __result){__result="probe-no-save";return false;}
    static void Setup()
    {
        ZDOExtraData.Init();
        // Vacant pooled shells avoid the engine-only identity quaternion constructor;
        // new-object tests still execute original ZDOPool.Get/Init/Initialize/CreateNewZDO.
        var pool=(Stack<ZDO>)typeof(ZDOPool).GetField("s_free",F).GetValue(null);
        if(pool.Count==0)for(int i=0;i<4;i++){var vacant=(ZDO)Raw(typeof(ZDO));Set(vacant,"m_prefab",-1);vacant.m_uid=ZDOID.None;pool.Push(vacant);}
        manager=(ZDOMan)Raw(typeof(ZDOMan));Static(typeof(ZDOMan),"s_instance",manager);Set(manager,"m_sessionID",111L);
        Set(manager,"m_width",512);Set(manager,"m_objectsBySector",new List<ZDO>[512*512]);
        Set(manager,"m_objectsByID",new Dictionary<ZDOID,ZDO>());Set(manager,"m_deadZDOs",new Dictionary<ZDOID,long>());
        Set(manager,"m_destroySendList",new List<ZDOID>());
        Set(manager,"m_portalObjects",new Dictionary<ZoneSystem.SectorIndex,List<ZDO>>());
        dirty=new[]{new HashSet<ZoneSystem.ChunkIndex>(),new HashSet<ZoneSystem.ChunkIndex>()};portalDirty=new bool[2];
        Set(manager,"m_dirtyChunks",dirty);Set(manager,"m_dirtyPortalObjects",portalDirty);
        Set(manager,"m_saveData",Activator.CreateInstance(typeof(ZDOMan).GetNestedType("SaveData",F),true));
        var mapping=new ChunkSaveMapping();Set(manager,"m_chunkSaveMapping",mapping);
        var game=(Game)Raw(typeof(Game));typeof(Game).GetProperty("instance",F).SetValue(null,game);typeof(Game).GetProperty("PortalPrefabHash",F).SetValue(game,new List<int>{2000});
        var net=(ZNet)Raw(typeof(ZNet));Static(typeof(ZNet),"m_instance",net);Static(typeof(ZNet),"m_isServer",true);
        Type peerType=typeof(ZDOMan).GetNestedType("ZDOPeer",F);object peer=Activator.CreateInstance(peerType,true);
        rpc=(ZRpc)Raw(typeof(ZRpc));var netPeer=(ZNetPeer)Raw(typeof(ZNetPeer));netPeer.m_rpc=rpc;netPeer.m_uid=777;
        Set(net,"m_peers",new List<ZNetPeer>{netPeer});
        Set(peer,"m_peer",netPeer);IList peers=(IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(peerType));peers.Add(peer);Set(manager,"m_peers",peers);
        ordinary=NewZdo(1,1000);portal=NewZdo(2,2000);
        ((Dictionary<ZDOID,ZDO>)typeof(ZDOMan).GetField("m_objectsByID",F).GetValue(manager)).Add(ordinary.m_uid,ordinary);
        ((Dictionary<ZDOID,ZDO>)typeof(ZDOMan).GetField("m_objectsByID",F).GetValue(manager)).Add(portal.m_uid,portal);
        manager.AddToSector(ordinary,ordinary.GetSectorIndex());
        manager.AddToSector(portal,portal.GetSectorIndex());Call(manager,"AddIfPortal",portal,portal.GetPrefab());
        var chunk=ZoneSystem.GetZonesChunk(ordinary.GetSectorIndex());mapping.CreateOrUpdate(chunk);mapping.Get(chunk).m_numZDOs=1;
        mapping.CreateOrUpdate(ZoneSystem.ChunkPortal);mapping.Get(ZoneSystem.ChunkPortal).m_numZDOs=1;
        ClearDirty();
    }
    static ZDO NewZdo(uint id,int prefab)
    {
        var z=(ZDO)Raw(typeof(ZDO));z.m_uid=new ZDOID(777,id);z.Persistent=true;z.DataRevision=1;z.OwnerRevision=1;
        Set(z,"m_prefab",prefab);Set(z,"m_position",new Vector3(0,0,0));z.SetOwnerInternal(777);ZDOExtraData.Set(z.m_uid,99,10);return z;
    }
    static void Receive(ZDO z,uint revision,int value,bool persistent=true)=>Call(manager,"RPC_ZDOData",rpc,Packet(Record(z,revision,value,persistent)));
    static ZPackage Record(ZDO z,uint revision,int value,bool persistent=true,bool truncated=false,Vector3? position=null,ushort ownerRevision=1,long owner=777)
    {
        var body=new ZPackage();body.Write((ushort)(persistent?0x110:0x10));body.Write(z.GetPrefab());body.WriteNumItems(1);body.Write(99);if(!truncated)body.Write(value);
        var p=new ZPackage();p.Write(z.m_uid);p.Write(ownerRevision);p.Write(revision);p.Write(owner);p.Write(position??z.GetPosition());p.Write(body);return p;
    }
    static ZPackage Packet(params ZPackage[] records)
    {
        using(var stream=new MemoryStream())
        {
            var header=new ZPackage();header.Write(0);byte[] bytes=header.GetArray();stream.Write(bytes,0,bytes.Length);
            foreach(var record in records){bytes=record.GetArray();stream.Write(bytes,0,bytes.Length);}
            var tail=new ZPackage();tail.Write(ZDOID.None);bytes=tail.GetArray();stream.Write(bytes,0,bytes.Length);
            return new ZPackage(stream.ToArray());
        }
    }
    static List<Tuple<ZoneSystem.ChunkIndex,List<ZDO>>> SaveCandidates()=> (List<Tuple<ZoneSystem.ChunkIndex,List<ZDO>>>)Call(manager,"GetSaveClonePerChunk");
    static void ClearDirty(){dirty[0].Clear();dirty[1].Clear();portalDirty[0]=portalDirty[1]=false;}
}

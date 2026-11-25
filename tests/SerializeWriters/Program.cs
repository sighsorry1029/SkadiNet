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
    private static string managed, core;
    private static Assembly mod;
    private static Type feature;
    private static int checks;
    private static uint nextId;
    private static FieldInfo Rotation, Prefab, WriterField, StreamField;
    private static int hookedWrites, hookedHelpers, hookedCallback;
    private static string callbackTarget;
    private static readonly List<int> writeTrace = new List<int>();

    private static int Main(string[] args)
    {
        if (args.Length < 3) return 2;
        managed = args[1]; core = args[2];
        AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
        try
        {
            Assembly.LoadFrom(Path.Combine(core,"BepInEx.dll")); Assembly.LoadFrom(Path.Combine(core,"0Harmony.dll"));
            Assembly.LoadFrom(Path.Combine(managed,"UnityEngine.CoreModule.dll")); Assembly.LoadFrom(Path.Combine(managed,"assembly_utils.dll"));
            Assembly.LoadFrom(Path.Combine(managed,"assembly_valheim.dll"));
            mod = Assembly.LoadFrom(Path.GetFullPath(args[0]));
            return Run(args.Length > 3);
        }
        catch (Exception ex) { TextConsole.Error.WriteLine(ex); return 1; }
    }

    private static Assembly ResolveAssembly(object sender, ResolveEventArgs e)
    {
        string name = new AssemblyName(e.Name).Name + ".dll";
        foreach(string dir in new[] { managed, core }) { string p=Path.Combine(dir,name); if(File.Exists(p))return Assembly.LoadFrom(p); }
        return null;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(bool fingerprintsOnly)
    {
        Rotation=typeof(ZDO).GetField("m_rotation",All); Prefab=typeof(ZDO).GetField("m_prefab",All);
        WriterField=typeof(ZPackage).GetField("m_writer",All); StreamField=typeof(ZPackage).GetField("m_stream",All);
        Type normalizer = mod.GetType("SkadiNet.CandidateCacheContract");
        if (fingerprintsOnly)
        {
            foreach (MethodBase m in new MethodBase[] { typeof(ZDODataHelper).GetMethod("WriteData").MakeGenericMethod(typeof(float)),
                AccessTools.Method(typeof(HarmonyLib.Public.Patching.PatchManager),"ToPatchInfo"),
                AccessTools.Method(typeof(HarmonyLib.Public.Patching.PatchManager),"GetPatchInfo"),
                AccessTools.Method(typeof(HarmonyLib.Public.Patching.PatchManager),"GetPatchedMethods") })
                TextConsole.WriteLine(m.Name + "=" + Call(normalizer,"Fingerprint",m));
            return 0;
        }
        string sandbox = Path.Combine(Path.GetTempPath(),"SkadiNet-serialize-" + Guid.NewGuid());
        AccessTools.Method(typeof(BepInEx.Paths),"SetExecutablePath").Invoke(null,new object[] {
            Path.Combine(sandbox,"valheim.exe"),Path.Combine(sandbox,"BepInEx"),managed,new[] {core,managed} });
        var config = new ConfigFile(Path.Combine(sandbox,"SkadiNet.cfg"), false) { SaveOnConfigSet=false };
        Call(mod.GetType("SkadiNet.ModConfig"),"Bind",config);
        Call(mod.GetType("SkadiNet.ReflectionCache"),"Initialize");
        feature = mod.GetType("SkadiNet.SerializeWriterOptimization",true);
        var log = new BepInEx.Logging.ManualLogSource("SerializeTest");
        log.LogEvent += (s,e) => TextConsole.WriteLine("LOG: " + e.Data);
        mod.GetType("SkadiNet.Plugin").GetField("Log",All).SetValue(null,log);
        var engine = new Harmony("serialize-test.engine");
        // The original Serialize reads Euler angles only from Quaternion.identity.
        // A standalone Mono host has no native quaternion implementation.
        engine.Patch(AccessTools.PropertyGetter(typeof(Quaternion),"eulerAngles"),
            prefix: new HarmonyMethod(typeof(Program),nameof(IdentityEuler)));
        // Mono detouring a struct-return Unity getter outside the engine can expose
        // an undefined native ABI result. Compare the known identity Euler input
        // directly in this fixture; production Serialize and all writer IL stay intact.
        engine.Patch(AccessTools.Method(typeof(Vector3),"op_Inequality"),
            transpiler: new HarmonyMethod(typeof(Program),nameof(IdentityComparison)));
        try
        {
            var fixtures = BuildFixtures();
            var expected = fixtures.Select(z=>Capture(z)).ToArray();
            int[] samples={0,9,14,15,13}; string[] labels={"empty","one-int","one-string","all-seven","511-ints"};

            Call(feature,"Install");
            if (typeof(ZDODataHelper).GetMethod("WriteData").GetParameters()[2].ParameterType.GetGenericTypeDefinition() == typeof(Action<,>))
            {
                Check(!Enabled() && !(Harmony.GetPatchInfo(typeof(ZDO).GetMethod("Serialize"))?.Owners.Contains("sighsorry.SkadiNet.serialize-writers") ?? false),
                    "native two-argument writers have no mod detour");
                for (int i = 0; i < fixtures.Count; i++) Equal(Capture(fixtures[i]), expected[i], "native writer bytes " + i);
                TextConsole.WriteLine("PASS: " + checks + " native writer assertions.");
                return 0;
            }
            Check(Enabled(),"original metadata/helper body installs actual Serialize detour");
            for(int i=0;i<fixtures.Count;i++) Equal(Capture(fixtures[i]),expected[i],"original byte equality fixture " + i);
            FaultsAndReentrancy(fixtures);
            ForeignHooks(fixtures.Last());
            Contracts();
            for(int i=0;i<samples.Length;i++)
            {
                Measurement[] pair=MeasurePair(fixtures[samples[i]]);
                TextConsole.WriteLine("MEASURE "+labels[i]+" master-off original: "+pair[0]+" -> optimized: "+pair[1]);
                Check(pair[1].Bytes<pair[0].Bytes,"Serialize allocation reduced "+labels[i]);
            }
            SetMaster(false); Check(!Enabled(),"master OFF uses original body");
            Equal(Capture(fixtures.Last()),expected.Last(),"master OFF bytes");
            SetMaster(true); Check(Enabled(),"master ON resumes optimized body");
            Call(feature,"Shutdown"); Check(!Enabled(),"shutdown disables helper");
            Equal(Capture(fixtures.Last()),expected.Last(),"unpatch restores original bytes");
            var early=new Harmony("serialize-test.early");
            early.Patch(typeof(ZDODataHelper).GetMethod("WriteData").MakeGenericMethod(typeof(float)),prefix:new HarmonyMethod(typeof(Program),nameof(HelperHook)));
            Call(feature,"Install");Check(!Enabled(),"existing related hook prevents installation");
            hookedHelpers=0;Capture(fixtures.Last());Check(hookedHelpers>0,"existing hook keeps original Serialize usable");
            early.UnpatchSelf();Call(feature,"Install");Check(Enabled(),"clean explicit reinstall succeeds");Call(feature,"Shutdown");
            TextConsole.WriteLine("PASS: " + checks + " assertions; original MVID=" + typeof(ZDO).Module.ModuleVersionId);
            TextConsole.WriteLine("Original untouched DLL/Harmony Serialize execution with identity-Euler/comparison engine fixtures only. No Unity world/live networking.");
            return 0;
        }
        finally { Call(feature,"Shutdown"); engine.UnpatchSelf(); }
    }

    private static bool IdentityEuler(ref Vector3 __result) { __result=Vector3.zero; return false; }
    private static IEnumerable<CodeInstruction> IdentityComparison(IEnumerable<CodeInstruction> ignored)
    {
        return new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(Program),nameof(NonzeroRotation))),new CodeInstruction(OpCodes.Ret)};
    }
    private static bool NonzeroRotation(Vector3 value)=>value.x*value.x+value.y*value.y+value.z*value.z>=9.99999944E-11f;
    private static List<ZDO> BuildFixtures()
    {
        var list=new List<ZDO>{NewZdo()};
        for(int mask=0;mask<8;mask++)
        {
            ZDO z=NewZdo(); z.Persistent=(mask&1)!=0; z.Distant=(mask&2)!=0; z.Type=(ZDO.ObjectType)(mask%4);
            if((mask&4)!=0) Rotation.SetValue(z,new Vector3(1.25f,-20.5f,359f));
            ZDOExtraData.Set(z.m_uid,31,1.25f); ZDOExtraData.Set(z.m_uid,-5,new Vector3(-7,8,9));
            ZDOExtraData.Set(z.m_uid,29,new Quaternion(0.1f,0.2f,0.3f,0.4f));
            ZDOExtraData.Set(z.m_uid,17,int.MinValue); ZDOExtraData.Set(z.m_uid,18,long.MaxValue);
            ZDOExtraData.Set(z.m_uid,20,"한글\0🧊"); ZDOExtraData.Set(z.m_uid,22,new byte[]{0,255,17,34});
            if((mask&1)!=0) ZDOExtraData.SetConnection(z.m_uid,ZDOExtraData.ConnectionType.Portal,new ZDOID(8,99));
            list.Add(z);
        }
        foreach(int count in new[]{1,254,255,256,511})
        {
            ZDO z=NewZdo(); for(int i=0;i<count;i++) ZDOExtraData.Set(z.m_uid,i,i*7); list.Add(z);
        }
        ZDO oneType=NewZdo(); ZDOExtraData.Set(oneType.m_uid,1,"only strings"); list.Add(oneType);
        list.Add(list[8]);
        return list;
    }
    private static ZDO NewZdo()
    {
        ZDO z=(ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO)); z.m_uid=new ZDOID(34567,++nextId);
        Prefab.SetValue(z,123456); Rotation.SetValue(z,Vector3.zero); return z;
    }
    [MethodImpl(MethodImplOptions.NoInlining)] private static void Serialize(ZDO z,ZPackage pkg)=>z.Serialize(pkg);
    private static byte[] Capture(ZDO z) { var p=new ZPackage(); Serialize(z,p); return p.GetArray(); }
    private static void Equal(byte[] a,byte[] b,string label)=>Check(a.SequenceEqual(b),label);
    private static void SetMaster(bool value)
    {
        object entry=mod.GetType("SkadiNet.ModConfig").GetField("Enabled",All).GetValue(null);
        entry.GetType().GetProperty("Value").SetValue(entry,value);
    }
    private static bool Enabled()=>(bool)Call(feature,"CanOptimize");
    private static object Call(Type type,string name,params object[] args)=>type.GetMethod(name,All).Invoke(null,args);
    private static void Check(bool value,string message) { checks++; if(!value)throw new Exception("FAIL: "+message); }

    private sealed class CustomWriter:BinaryWriter
    {
        internal int Calls,ThrowAt,CallbackAt=1;
        internal Action Callback;
        internal CustomWriter(Stream stream):base(stream){}
        public override void Write(int value)
        {
            Calls++; if(Calls==CallbackAt){Action callback=Callback; Callback=null; callback?.Invoke();}
            if(ThrowAt!=0&&Calls==ThrowAt)throw new InvalidDataException("fixture-write");
            base.Write(value);
        }
    }
    private static string WithWriter(ZDO z,int throwAt,Action callback,out byte[] bytes,int callbackAt=1)
    {
        var p=new ZPackage(); var writer=new CustomWriter((Stream)StreamField.GetValue(p)){ThrowAt=throwAt,Callback=callback,CallbackAt=callbackAt};
        WriterField.SetValue(p,writer); string failure="none";
        try { Serialize(z,p); } catch(Exception ex){failure=ex.GetType().FullName+":"+ex.Message;}
        bytes=p.GetArray(); return failure+":"+p.GetPos();
    }
    private static void FaultsAndReentrancy(List<ZDO> fixtures)
    {
        ZDO z=fixtures.Last();
        foreach(int n in new[]{1,2,3,5,8})
        {
            SetMaster(false); string original=WithWriter(z,n,null,out byte[] a);
            SetMaster(true); string changed=WithWriter(z,n,null,out byte[] b);
            Check(original==changed,"same exception/position at write "+n); Equal(a,b,"same partial bytes at write "+n);
        }
        foreach(bool on in new[]{false,true})
        {
            SetMaster(on); byte[] nested=null;
            string status=WithWriter(z,0,()=>nested=Capture(fixtures[9]),out byte[] outer);
            Check(status.StartsWith("none"),"reentrant original/optimized writer succeeds "+on);
            Equal(nested,Capture(fixtures[9]),"nested package stays separate "+on);
            Equal(outer,Capture(z),"outer package stays separate "+on);
        }
        ZDO snapshot=NewZdo(); ZDOExtraData.Set(snapshot.m_uid,42,123);
        byte[] before=Capture(snapshot);
        WithWriter(snapshot,0,()=>ZDOExtraData.Set(snapshot.m_uid,42,456),out byte[] actual);
        Equal(before,actual,"GetData List snapshots survive a writer callback mutation");
        Check(!actual.SequenceEqual(Capture(snapshot)),"next Serialize observes the changed source");
        var hook=new Harmony("serialize-test.snapshot");
        try
        {
            hook.Patch(AccessTools.Method(typeof(ZDOExtraData),"GetData"),postfix:new HarmonyMethod(typeof(Program),nameof(CaptureSnapshot)));
            string[] status=new string[2];byte[][] partial=new byte[2][];
            for(int i=0;i<2;i++)
            {
                SetMaster(i==1);
                status[i]=WithWriter(snapshot,0,()=>activeSnapshot.Add(new KeyValuePair<int,int>(99,99)),out partial[i],3);
                Check(status[i].StartsWith(typeof(InvalidOperationException).FullName),"snapshot enumeration detects mutation "+i);
            }
            Check(status[0]==status[1],"same enumerator exception/position");Equal(partial[0],partial[1],"same enumerator partial bytes");
        }
        finally {hook.UnpatchSelf();}
        foreach(bool on in new[]{false,true})
        {
            SetMaster(on); string error=null; try { Serialize(z,null); } catch(Exception ex){error=ex.GetType().FullName;}
            Check(error==typeof(NullReferenceException).FullName,"null package exception retained "+on);
        }
    }

    private static List<KeyValuePair<int,int>> activeSnapshot;
    private static void CaptureSnapshot(List<KeyValuePair<int,int>> __4)=>activeSnapshot=__4;
    private static void ForeignHooks(ZDO z)
    {
        var h=new Harmony("serialize-test.foreign");
        try
        {
            byte[] original=Capture(z);
            h.Patch(AccessTools.Method(typeof(ZDO),"Serialize"),transpiler:new HarmonyMethod(typeof(Program),nameof(FirstMatchHook)) { priority=Priority.Last, after=new[]{"sighsorry.SkadiNet.serialize-writers"} });
            Check(!Enabled(),"foreign Serialize transpiler switches to single original body");
            Check(!Capture(z).SequenceEqual(original),"first-match foreign Serialize edit remains effective");
            h.UnpatchSelf(); Check(Enabled(),"foreign Serialize unpatch resumes optimized body");
            Equal(Capture(z),original,"foreign Serialize unpatch restores bytes");
            hookedWrites=0;
            h.Patch(AccessTools.Method(typeof(ZPackage),"Write",new[]{typeof(int)}),prefix:new HarmonyMethod(typeof(Program),nameof(WriteHook)));
            Check(Enabled(),"Write hook is preserved instead of disabling direct writers"); Capture(z);
            Check(hookedWrites>0,"late Write hook runs through compiled adapter");
            SetMaster(false);writeTrace.Clear();Capture(z);int[] originalTrace=writeTrace.ToArray();
            SetMaster(true);writeTrace.Clear();Capture(z);
            Check(writeTrace.SequenceEqual(originalTrace),"late Write hook gets identical original/optimized argument order");
            Check(writeTrace.Contains(17)&&writeTrace.Contains(int.MinValue),"late Write hook observes extra-data key and value, not only header");
            h.UnpatchSelf();
            foreach(Type t in new[]{typeof(float),typeof(string),typeof(object)})
            {
                MethodInfo helper=typeof(ZDODataHelper).GetMethod("WriteData").MakeGenericMethod(t);
                // An empty record before patching exercises delayed registration too.
                HarmonyLib.Public.Patching.PatchManager.ToPatchInfo(helper);
                Check(Enabled(),"empty generic record is allowed "+t);
                h.Patch(helper,prefix:new HarmonyMethod(typeof(Program),nameof(HelperHook)));
                Check(!Enabled(),"all related closed generic hooks disable skipped helper "+t);
                hookedHelpers=0; callbackTarget=null; Capture(z);
                if(t==typeof(float)||t==typeof(string)) Check(hookedHelpers>0&&callbackTarget.Contains("DisplayClass"),"original callback identity restored "+t);
                h.UnpatchSelf(); Check(Enabled(),"unpatch restores optimized writers "+t);
            }
            MethodInfo callback=(MethodInfo[])feature.GetField("_callbacks",All).GetValue(null) is MethodInfo[] callbacks ? callbacks[0] : null;
            h.Patch(callback,prefix:new HarmonyMethod(typeof(Program),nameof(CallbackHook)));
            Check(!Enabled(),"capture callback hook disables bypass"); hookedCallback=0; Capture(z);
            Check(hookedCallback>0,"original captured callback hook executes"); h.UnpatchSelf();
        }
        finally {h.UnpatchSelf();}
    }
    private static IEnumerable<CodeInstruction> FirstMatchHook(IEnumerable<CodeInstruction> instructions)
    {
        var body=instructions.ToList(); int index=body.FindIndex(c=>c.opcode==OpCodes.Ldfld&&Equals(c.operand,Prefab));
        if(index<0)throw new Exception("fixture prefab load absent");
        body.Insert(index+1,new CodeInstruction(OpCodes.Ldc_I4_1));body.Insert(index+2,new CodeInstruction(OpCodes.Add));return body;
    }
    private static void WriteHook(int __0){hookedWrites++;writeTrace.Add(__0);}
    private static void HelperHook(object __2){hookedHelpers++;callbackTarget=((Delegate)__2).Target?.GetType().Name??"null";}
    private static void CallbackHook(){hookedCallback++;}
    private static void Contracts()
    {
        MethodInfo[] helper=(MethodInfo[])feature.GetField("_originalHelpers",All).GetValue(null);MethodInfo original=helper[0];
        try
        {
            helper[0]=AccessTools.Method(typeof(Program),nameof(ChangedHelper));
            bool refused=false;try{Call(feature,"ValidateHelpers");}catch(TargetInvocationException ex){refused=ex.InnerException is InvalidOperationException;}
            Check(refused,"related helper body mutation is rejected");
        }
        finally {helper[0]=original;}
        MethodInfo target=typeof(ZDO).GetMethod("Serialize");
        foreach(string damage in new[]{"callback","capture","extra-use","long-local","branch"})
        {
            var dm=new DynamicMethod("check",typeof(void),Type.EmptyTypes); ILGenerator il=dm.GetILGenerator();
            List<CodeInstruction> code=PatchProcessor.GetOriginalInstructions(target,il);
            if(damage=="capture")code[4].opcode=OpCodes.Nop;
            else if(damage=="callback")code.First(c=>c.opcode==OpCodes.Ldftn).opcode=OpCodes.Nop;
            else if(damage=="extra-use")code.Insert(code.Count-1,new CodeInstruction(OpCodes.Ldloc_0));
            else if(damage=="long-local")code.Insert(code.Count-1,new CodeInstruction(OpCodes.Ldloc_S,(byte)0));
            else {int i=code.FindIndex(c=>c.opcode==OpCodes.Ldftn);code[i].labels.Add(il.DefineLabel());}
            var output=((IEnumerable<CodeInstruction>)Call(feature,"Transpile",code,il)).ToList();
            Check(output.Count==code.Count&&output.Zip(code,(a,b)=>ReferenceEquals(a,b)).All(v=>v),"changed contract rejects atomically "+damage);
        }
    }
    private static void ChangedHelper(ZPackage package,List<KeyValuePair<int,float>> data,Action<float> callback) { }
    private sealed class Measurement
    {
        internal double Ms; internal long Bytes;
        public override string ToString()=>Ms.ToString("F2")+" ms / "+Bytes+" bytes per call";
    }
    private static Measurement[] MeasurePair(ZDO z)
    {
        var getter=typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread",BindingFlags.Static|BindingFlags.Public);
        var allocated=(Func<long>)Delegate.CreateDelegate(typeof(Func<long>),getter);
        var p=new ZPackage();var times=new[]{new List<double>(),new List<double>()};long[] bytes=new long[2];const int count=50000;
        for(int r=0;r<5;r++)
        {
            // Alternate order to avoid comparing a cold process with a later heated
            // CPU. OFF keeps the same installed detour but takes its original body.
            for(int pass=0;pass<2;pass++)
            {
                int mode=(pass+r)%2;SetMaster(mode==1);
                for(int i=0;i<500;i++){p.Clear();Serialize(z,p);}
                long first=allocated();var watch=Stopwatch.StartNew();
                for(int i=0;i<count;i++){p.Clear();Serialize(z,p);}
                watch.Stop();bytes[mode]=(allocated()-first)/count;times[mode].Add(watch.Elapsed.TotalMilliseconds);
            }
        }
        SetMaster(true);times[0].Sort();times[1].Sort();
        return new[]{new Measurement{Ms=times[0][2],Bytes=bytes[0]},new Measurement{Ms=times[1][2],Bytes=bytes[1]}};
    }
}

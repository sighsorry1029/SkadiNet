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
    private static int checks, helperCalls, packageCalls, addCalls;
    private static uint nextId;
    private static FieldInfo Rotation, Prefab, ReaderField, StreamField;
    private static readonly List<int> trace = new List<int>();

    private static int Main(string[] args)
    {
        if (args.Length < 3) return 2;
        managed=args[1]; core=args[2];
        AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
        try
        {
            Assembly.LoadFrom(Path.Combine(core,"BepInEx.dll")); Assembly.LoadFrom(Path.Combine(core,"0Harmony.dll"));
            Assembly.LoadFrom(Path.Combine(managed,"UnityEngine.CoreModule.dll")); Assembly.LoadFrom(Path.Combine(managed,"assembly_utils.dll"));
            Assembly.LoadFrom(Path.Combine(managed,"assembly_valheim.dll")); mod=Assembly.LoadFrom(Path.GetFullPath(args[0]));
            IdentityRotation.Register();
            int result = Run(args.Length>3);
            IdentityRotation.Verify();
            return result;
        }
        catch(Exception ex) { TextConsole.Error.WriteLine(ex); return 1; }
    }
    private static Assembly ResolveAssembly(object sender, ResolveEventArgs e)
    {
        string name=new AssemblyName(e.Name).Name+".dll";
        foreach(string dir in new[]{managed,core}){string path=Path.Combine(dir,name);if(File.Exists(path))return Assembly.LoadFrom(path);}
        return null;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(bool fingerprints)
    {
        Rotation=typeof(ZDO).GetField("m_rotation",All); Prefab=typeof(ZDO).GetField("m_prefab",All);
        ReaderField=typeof(ZPackage).GetField("m_reader",All); StreamField=typeof(ZPackage).GetField("m_stream",All);
        if(fingerprints)
        {
            TextConsole.WriteLine("ReadData="+Call(mod.GetType("SkadiNet.CandidateCacheContract"),"Fingerprint",typeof(ZDODataHelper).GetMethod("ReadData").MakeGenericMethod(typeof(float))));
            return 0;
        }
        string sandbox=Path.Combine(Path.GetTempPath(),"SkadiNet-deserialize-"+Guid.NewGuid());
        AccessTools.Method(typeof(BepInEx.Paths),"SetExecutablePath").Invoke(null,new object[]{
            Path.Combine(sandbox,"valheim.exe"),Path.Combine(sandbox,"BepInEx"),managed,new[]{core,managed}});
        var config=new ConfigFile(Path.Combine(sandbox,"SkadiNet.cfg"),false){SaveOnConfigSet=false};
        Call(mod.GetType("SkadiNet.ModConfig"),"Bind",config); Call(mod.GetType("SkadiNet.ReflectionCache"),"Initialize");
        feature=mod.GetType("SkadiNet.DeserializeReaderOptimization",true);
        var log=new BepInEx.Logging.ManualLogSource("ReaderTest");log.LogEvent+=(s,e)=>TextConsole.WriteLine("LOG: "+e.Data);
        mod.GetType("SkadiNet.Plugin").GetField("Log",All).SetValue(null,log);
        var payloads=new List<byte[]>();
        for(int mask=0;mask<256;mask++)payloads.Add(Payload(mask | ((mask%16)<<8)));
        foreach(int count in new[]{0,1,254,255,256,511})payloads.Add(Payload(0x10,count));
        payloads.Add(Payload(0xff,3,true)); payloads.Add(Payload(0xff,3,false));
        var original=payloads.Select(p=>Capture(p,true)).ToArray();
        try
        {
            Call(feature,"Install");Check(Enabled(),"original metadata/helper body installs actual Deserialize detour");
            for(int i=0;i<payloads.Count;i++)Same(Capture(payloads[i],true),original[i],"all field/header flags and counts "+i);
            byte[] all=Payload(0x1fff,3);
            for(int length=0;length<all.Length;length++)
            {
                byte[] partial=all.Take(length).ToArray();SetMaster(false);Outcome a=Capture(partial,true);
                SetMaster(true);Same(Capture(partial,true),a,"truncated packet "+length);
            }
            FaultsAndReentrancy(all);
            ForeignHooks(all);
            OuterHooks(all);
            Contracts();
            Measure(Payload(0),"empty",false); Measure(Payload(1),"connection-only",true);
            Measure(Payload(0x10),"one-int",true); Measure(Payload(0xfe),"all-seven",true); Measure(Payload(0x10,511),"511-ints",true);
            SetMaster(false);Check(!Enabled(),"master OFF restores original body");Same(Capture(all,true),Baseline(all,true),"master OFF result");
            SetMaster(true);Check(Enabled(),"master ON resumes optimized body");
            Call(feature,"Shutdown");Check(!Enabled(),"shutdown disables helper");Same(Capture(payloads[255],true),original[255],"shutdown restores original");
            var early=new Harmony("reader-test.early");
            try
            {
                early.Patch(typeof(ZDODataHelper).GetMethod("ReadData").MakeGenericMethod(typeof(float)),prefix:new HarmonyMethod(typeof(Program),nameof(HelperHook)));
                Call(feature,"Install");Check(!Enabled(),"existing helper hook prevents installation");
                helperCalls=0;Capture(all);Check(helperCalls>0,"existing helper hook remains active");
            }
            finally{early.UnpatchSelf();}
            Call(feature,"Install");Check(Enabled(),"explicit clean reinstall succeeds");Call(feature,"Shutdown");
            CheckIndependentReaderAndWriter();
            TextConsole.WriteLine("PASS: "+checks+" assertions; original MVID="+typeof(ZDO).Module.ModuleVersionId);
            TextConsole.WriteLine("Untouched original DLL/Harmony Deserialize execution. Identity rotation supplied by fixture; no Unity world/live networking.");
            return 0;
        }
        finally{Call(feature,"Shutdown");}
    }

    private static void CheckIndependentReaderAndWriter()
    {
        Type writer = mod.GetType("SkadiNet.SerializeWriterOptimization", true);
        var foreign = new Harmony("reader-test.separate-watches");
        try
        {
            Call(writer, "Install");
            Call(feature, "Install");
            bool usesLegacyWriter = typeof(ZDODataHelper).GetMethod("WriteData").GetParameters()[2]
                .ParameterType.GetGenericTypeDefinition() == typeof(Action<>);
            Check(Enabled() && (bool)Call(writer, "CanOptimize") == usesLegacyWriter, "reader installs alongside the active writer");

            MethodInfo readFloat = typeof(ZDODataHelper).GetMethod("ReadData").MakeGenericMethod(typeof(float));
            foreign.Patch(readFloat, prefix: new HarmonyMethod(typeof(Program), nameof(HelperHook)));
            Check(!Enabled() && (bool)Call(writer, "CanOptimize") == usesLegacyWriter, "late ReadData hook suspends only the reader");
            foreign.UnpatchSelf();
            Check(Enabled(), "removing the hook restores the reader");

            Call(writer, "Shutdown");
            Check(Enabled() && !(bool)Call(writer, "CanOptimize"), "stopping the writer preserves the reader");
        }
        finally
        {
            foreign.UnpatchSelf();
            Call(feature, "Shutdown");
            Call(writer, "Shutdown");
        }
    }

    private static byte[] Payload(int flags,int count=1,bool repeated=false)
    {
        var p=new ZPackage();p.Write((ushort)flags);p.Write(1234567);
        if((flags&0x1000)!=0)p.Write(new Vector3(-1.25f,12f,360f));
        if((flags&1)!=0){p.Write((byte)ZDOExtraData.ConnectionType.Portal);p.Write(new ZDOID(3456,789));}
        for(int type=0;type<7;type++)
        {
            if((flags&(2<<type))==0)continue;
            p.WriteNumItems(count);
            for(int n=0;n<count;n++)
            {
                p.Write(repeated?17:n*37-123);
                switch(type)
                {
                    case 0:p.Write(n%3==0?float.NaN:n%3==1?float.PositiveInfinity:-0.0f);break;
                    case 1:p.Write(new Vector3(float.NaN,-0.0f,float.NegativeInfinity));break;
                    case 2:p.Write(new Quaternion(-0.0f,1f,float.NaN,0.5f));break;
                    case 3:p.Write(n%2==0?int.MinValue:int.MaxValue);break;
                    case 4:p.Write(n%2==0?long.MinValue:long.MaxValue);break;
                    case 5:p.Write(n%2==0?"한글\0🧊":"");break;
                    case 6:p.Write(n%2==0?new byte[]{0,255,17}:new byte[0]);break;
                }
            }
        }
        return p.GetArray();
    }
    private static ZDO NewZdo(bool seeded=false)
    {
        var z=(ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO)); z.m_uid=new ZDOID(78912,++nextId);
        Rotation.SetValue(z,new Vector3(9,8,7));Prefab.SetValue(z,-1);
        if(seeded)
        {
            ZDOExtraData.Set(z.m_uid,-700,1.25f);ZDOExtraData.Set(z.m_uid,-700,new Vector3(2,3,4));
            ZDOExtraData.Set(z.m_uid,-700,new Quaternion(2,3,4,5));ZDOExtraData.Set(z.m_uid,-700,333);
            ZDOExtraData.Set(z.m_uid,-700,987654321L);ZDOExtraData.Set(z.m_uid,-700,"old");ZDOExtraData.Set(z.m_uid,-700,new byte[]{99});
            ZDOExtraData.SetConnection(z.m_uid,ZDOExtraData.ConnectionType.Spawned,new ZDOID(111,222));
        }
        return z;
    }
    [MethodImpl(MethodImplOptions.NoInlining)] private static void Deserialize(ZDO z,ZPackage p)=>z.Deserialize(p);
    private sealed class Outcome { internal string Error;internal int Position;internal byte[] Data; }
    private static Outcome Capture(byte[] bytes,bool seeded=false,int throwAt=0,Action callback=null)
    {
        var z=NewZdo(seeded);var p=bytes==null?null:new ZPackage(bytes);
        if(p!=null&&(throwAt!=0||callback!=null))ReaderField.SetValue(p,new FaultReader((Stream)StreamField.GetValue(p)){ThrowAt=throwAt,Callback=callback});
        string error="none";try{Deserialize(z,p);}catch(Exception ex){error=ex.GetType().FullName+":"+ex.Message;}
        return new Outcome{Error=error,Position=p?.GetPos()??-1,Data=Snapshot(z)};
    }
    private static Outcome Baseline(byte[] bytes,bool seeded=false)
    {
        SetMaster(false);Outcome result=Capture(bytes,seeded);SetMaster(true);return result;
    }
    private static byte[] Snapshot(ZDO z)
    {
        var p=new ZPackage();p.Write(z.Persistent);p.Write(z.Distant);p.Write((int)z.Type);
        p.Write((int)Prefab.GetValue(z));p.Write((Vector3)Rotation.GetValue(z));p.Write(z.DataRevision);p.Write(z.OwnerRevision);
        ZDOExtraData.GetData(z.m_uid,out var f,out var v,out var q,out var i,out var l,out var s,out var b,out var c);
        WriteGroup(f.Count, index => f[index], p.Write);
        WriteGroup(v.Count, index => v[index], p.Write);
        WriteGroup(q.Count, index => q[index], p.Write);
        WriteGroup(i.Count, index => i[index], p.Write);
        WriteGroup(l.Count, index => l[index], p.Write);
        WriteGroup(s.Count, index => s[index], p.Write);
        WriteGroup(b.Count, index => b[index], p.Write);
        p.Write(c!=null);if(c!=null){p.Write((byte)c.m_type);p.Write(c.m_target);}return p.GetArray();

        void WriteGroup<T>(int count, Func<int, KeyValuePair<int,T>> item, Action<T> write)
        {
            p.Write(count);
            for (int index = 0; index < count; index++)
            {
                var pair = item(index);
                p.Write(pair.Key);
                write(pair.Value);
            }
        }
    }
    private static void Same(Outcome a,Outcome b,string label)
    {
        Check(a.Error==b.Error,label+" exception");Check(a.Position==b.Position,label+" input position");
        Check(a.Data.SequenceEqual(b.Data),label+" exact resulting state");
    }
    private sealed class FaultReader:BinaryReader
    {
        internal int Calls,ThrowAt;internal Action Callback;
        internal FaultReader(Stream stream):base(stream){}
        public override int ReadInt32()
        {
            Calls++;Action callback=Callback;Callback=null;callback?.Invoke();
            if(Calls==ThrowAt)throw new InvalidDataException("fixture-read");return base.ReadInt32();
        }
    }
    private static void FaultsAndReentrancy(byte[] all)
    {
        foreach(int at in new[]{1,2,3,5,8,11,17})
        {
            SetMaster(false);Outcome a=Capture(all,true,at);SetMaster(true);Same(Capture(all,true,at),a,"failing reader "+at);
        }
        byte[] inner=Payload(0x10,2);Outcome expectedInner=Baseline(inner),expectedOuter=Baseline(all);
        foreach(bool on in new[]{false,true})
        {
            SetMaster(on);Outcome nested=null;Outcome result=Capture(all,false,0,()=>nested=Capture(inner));
            Same(nested,expectedInner,"nested read "+on);Same(result,expectedOuter,"outer read "+on);
        }
        SetMaster(false);Outcome missing=Capture(null,true);SetMaster(true);Same(Capture(null,true),missing,"null package");
    }
    private static bool skipBody;
    private static byte[] replacement;
    private static int beforeCount, afterCount;
    private static bool ReplaceOrSkip(ref ZPackage __0, out int __state)
    {
        __state = ++beforeCount;
        __0 = new ZPackage(replacement);
        return !skipBody;
    }
    private static void ObserveState(int __state)
    {
        if (__state != beforeCount) throw new InvalidOperationException("Lost outer Harmony state");
        afterCount++;
    }
    private static Exception KeepException(Exception __exception) => __exception;

    private static void OuterHooks(byte[] all)
    {
        var h = new Harmony("reader-test.unrelated-mod");
        MethodInfo target = typeof(ZDO).GetMethod("Deserialize");
        replacement = Payload(0x10);
        try
        {
            h.Patch(target, prefix: new HarmonyMethod(typeof(Program), nameof(ReplaceOrSkip)),
                postfix: new HarmonyMethod(typeof(Program), nameof(ObserveState)));
            Check(Enabled(), "unrecognized owner may wrap the verified reader");
            foreach (bool skip in new[]{false, true})
            {
                skipBody = skip;
                beforeCount = afterCount = 0;
                Outcome reference = Baseline(all);
                Same(Capture(all), reference, "wrapper preserves replaced input and skip decision " + skip);
                Check(beforeCount == 2 && afterCount == 2, "outer prefix and stateful postfix run once per invocation");
            }
            h.Patch(target, finalizer: new HarmonyMethod(typeof(Program), nameof(KeepException)));
            Check(!Enabled(), "exception-inspecting target finalizer selects original reader");
        }
        finally { h.UnpatchSelf(); }
        Check(Enabled(), "removing outer hooks restores typed reader");
    }

    private static void ForeignHooks(byte[] all)
    {
        var h=new Harmony("reader-test.foreign");Outcome before=Capture(all);
        try
        {
            h.Patch(typeof(ZDO).GetMethod("Deserialize"),transpiler:new HarmonyMethod(typeof(Program),nameof(FirstMatchHook)){priority=Priority.Last,after=new[]{"sighsorry.SkadiNet.deserialize-readers"}});
            Check(!Enabled(),"late target hook disables optimization");Check(!Capture(all).Data.SequenceEqual(before.Data),"first-match target hook remains effective");
            h.UnpatchSelf();Check(Enabled(),"target unpatch restores optimized body");Same(Capture(all),before,"target unpatch restores result");
            h.Patch(typeof(ZPackage).GetMethod("ReadInt"),postfix:new HarmonyMethod(typeof(Program),nameof(PackageHook)));
            Check(Enabled(),"package API hooks are still called directly");
            SetMaster(false);trace.Clear();Outcome a=Capture(all);int[] reference=trace.ToArray();
            SetMaster(true);trace.Clear();Outcome b=Capture(all);Same(b,a,"package hook effects");
            Check(trace.SequenceEqual(reference)&&packageCalls>4,"package hook call order retained");h.UnpatchSelf();
            h.Patch(typeof(ZDOExtraData).GetMethod("Add",new[]{typeof(ZDOID),typeof(int),typeof(int)}),prefix:new HarmonyMethod(typeof(Program),nameof(AddHook)));
            addCalls=0;Check(Enabled(),"Add API hook remains eligible");Capture(all);Check(addCalls==3,"late Add hook runs through typed reader");h.UnpatchSelf();
            foreach(Type type in new[]{typeof(float),typeof(string),typeof(object)})
            {
                MethodInfo method=typeof(ZDODataHelper).GetMethod("ReadData").MakeGenericMethod(type);
                HarmonyLib.Public.Patching.PatchManager.ToPatchInfo(method);Check(Enabled(),"empty helper record allowed "+type);
                h.Patch(method,prefix:new HarmonyMethod(typeof(Program),nameof(HelperHook)));
                Check(!Enabled(),"closed generic helper hook causes fallback "+type);
                helperCalls=0;Same(Capture(all),before,"helper fallback "+type);
                if(type!=typeof(object))Check(helperCalls>0,"original helper invoked "+type);
                h.UnpatchSelf();Check(Enabled(),"helper unpatch resumes optimized body "+type);
            }
        }
        finally{h.UnpatchSelf();SetMaster(true);}
    }
    private static IEnumerable<CodeInstruction> FirstMatchHook(IEnumerable<CodeInstruction> instructions)
    {
        var code=instructions.ToList();int at=code.FindIndex(c=>c.opcode==OpCodes.Stfld&&Equals(c.operand,Prefab));
        if(at<0)throw new Exception("prefab store absent");code.Insert(at,new CodeInstruction(OpCodes.Ldc_I4_1));code.Insert(at+1,new CodeInstruction(OpCodes.Add));return code;
    }
    private static void PackageHook(int __result){packageCalls++;trace.Add(__result);}
    private static void AddHook(){addCalls++;}
    private static void HelperHook(){helperCalls++;}
    private static void Contracts()
    {
        var helpers=(MethodInfo[])feature.GetField("_originalHelpers",All).GetValue(null);MethodInfo original=helpers[0];
        try
        {
            helpers[0]=typeof(Program).GetMethod(nameof(ChangedHelper),All);bool refused=false;
            try{Call(feature,"ValidateHelper");}catch(TargetInvocationException ex){refused=ex.InnerException is InvalidOperationException;}
            Check(refused,"modified helper semantics rejected");
        }
        finally{helpers[0]=original;}
        foreach(string damage in new[]{"callback","branch","partial","wrong-ctor","exception"})
        {
            var dm=new DynamicMethod("contract",typeof(void),Type.EmptyTypes);var il=dm.GetILGenerator();
            var code=PatchProcessor.GetOriginalInstructions(typeof(ZDO).GetMethod("Deserialize"),il);
            int at=code.FindIndex(c=>c.opcode==OpCodes.Ldftn);
            if(damage=="callback")code[at].opcode=OpCodes.Nop;
            else if(damage=="branch")code[at].labels.Add(il.DefineLabel());
            else if(damage=="wrong-ctor")code[at+1].operand=typeof(object).GetConstructor(Type.EmptyTypes);
            else if(damage=="exception")code[0].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
            else code.RemoveAt(code.FindLastIndex(c=>c.operand is MethodInfo m&&m.Name=="ReadData"));
            var output=((IEnumerable<CodeInstruction>)Call(feature,"Transpile",code,il)).ToList();
            Check(output.Count==code.Count&&output.Zip(code,(a,b)=>ReferenceEquals(a,b)).All(x=>x),"atomic contract rejection "+damage);
        }
    }
    private static void ChangedHelper(){}
    private static void Measure(byte[] payload,string label,bool expectsSaving)
    {
        var allocated=(Func<long>)Delegate.CreateDelegate(typeof(Func<long>),typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread"));
        ZDO z=NewZdo();var p=new ZPackage(payload);const int iterations=20000;
        long[] bytes=new long[2];var times=new[]{new List<double>(),new List<double>()};
        for(int round=0;round<3;round++)for(int pass=0;pass<2;pass++)
        {
            int mode=(pass+round)%2;SetMaster(mode==1);
            for(int i=0;i<300;i++){p.SetPos(0);Deserialize(z,p);}
            long start=allocated();var watch=Stopwatch.StartNew();
            for(int i=0;i<iterations;i++){p.SetPos(0);Deserialize(z,p);}
            watch.Stop();bytes[mode]=(allocated()-start)/iterations;times[mode].Add(watch.Elapsed.TotalMilliseconds);
        }
        times[0].Sort();times[1].Sort();SetMaster(true);
        TextConsole.WriteLine("MEASURE "+label+": "+bytes[0]+" -> "+bytes[1]+" bytes/call; "+times[0][1].ToString("F2")+" -> "+times[1][1].ToString("F2")+" ms / "+iterations+" calls");
        Check(expectsSaving?bytes[1]<bytes[0]:bytes[1]==bytes[0],"allocation expectation "+label);
    }
    private static void SetMaster(bool value)
    {
        object entry=mod.GetType("SkadiNet.ModConfig").GetField("Enabled",All).GetValue(null);entry.GetType().GetProperty("Value").SetValue(entry,value);
    }
    private static bool Enabled()=>(bool)Call(feature,"CanOptimize");
    private static object Call(Type type,string name,params object[] args)=>type.GetMethod(name,All).Invoke(null,args);
    private static void Check(bool value,string message){checks++;if(!value)throw new Exception("FAIL: "+message);}
}

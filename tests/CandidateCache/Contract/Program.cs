using System;
using System.IO;
using System.Reflection;
using System.Linq;
namespace SkadiNet { internal static class ReflectionCache { internal static Type ZDOManType; } }
class Program {
 static int Main(string[] args) { if(args[0]=="--variant") return Variant(args[1],args[2],args[3]);
 AppDomain.CurrentDomain.AssemblyResolve += (sender,e) => { string name=new AssemblyName(e.Name).Name+".dll"; foreach(string dir in new[]{args[0],args.Length > 1 ? args[1] : args[0],@"C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core"}) { string path=Path.Combine(dir,name); if(File.Exists(path)) return Assembly.LoadFrom(path); } return null; };
 try { SkadiNet.ReflectionCache.ZDOManType=Assembly.LoadFrom(Path.Combine(args[0],"assembly_valheim.dll")).GetType("ZDOMan",true);
 SkadiNet.CandidateCacheContract.Resolve(out var reads,out var ctors,out var mutations);
 foreach(MethodBase method in reads.Cast<MethodBase>().Concat(ctors)) Console.WriteLine("            { \""+SkadiNet.CandidateCacheContract.MemberSignature(method)+"\", \""+SkadiNet.CandidateCacheContract.Fingerprint(method)+"\" },");
 Console.Error.WriteLine("reads="+reads.Length+" ctors="+ctors.Length+" mutations="+mutations.Length+" valid="+SkadiNet.CandidateCacheContract.Validate()+" reason="+SkadiNet.CandidateCacheContract.FailureReason);
 return SkadiNet.CandidateCacheContract.Validate() ? 0 : 2; } catch(Exception ex) {Console.Error.WriteLine(ex);return 1;} }
 static int Variant(string source,string output,string kind) {
 var resolver=new Mono.Cecil.DefaultAssemblyResolver(); resolver.AddSearchDirectory(Path.GetDirectoryName(source));
 using(var a=Mono.Cecil.AssemblyDefinition.ReadAssembly(source,new Mono.Cecil.ReaderParameters{AssemblyResolver=resolver})) {
 a.Name.Version=new Version(91,2,3,4); a.MainModule.Mvid=Guid.NewGuid();
 var manager=a.MainModule.Types.Single(t=>t.Name=="ZDOMan");
 var extra=new Mono.Cecil.MethodDefinition("UnrelatedContractProbe",Mono.Cecil.MethodAttributes.Private,a.MainModule.TypeSystem.Void);
 extra.Body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ret)); manager.Methods.Insert(0,extra);
 if(kind=="equivalent") {
 var branchOps=typeof(Mono.Cecil.Cil.OpCodes).GetFields(BindingFlags.Public|BindingFlags.Static).Select(f=>(Mono.Cecil.Cil.OpCode)f.GetValue(null)).ToDictionary(o=>o.Name);
 foreach(var type in a.MainModule.Types) foreach(var method in type.Methods) if(method.HasBody) {
 var first=method.Body.Instructions.FirstOrDefault(); if(first!=null) method.Body.GetILProcessor().InsertBefore(first,Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Nop));
 foreach(var ins in method.Body.Instructions) if((ins.OpCode.OperandType==Mono.Cecil.Cil.OperandType.ShortInlineBrTarget)) ins.OpCode=branchOps[ins.OpCode.Name.Substring(0,ins.OpCode.Name.Length-2)]; }
 } else if(kind=="refpos") {
 var peer=a.MainModule.Types.Single(t=>t.Name=="ZNetPeer");
 var getter=peer.Methods.Single(m=>m.Name=="GetRefPos");
 var zero=peer.Methods.Where(m=>m.HasBody).SelectMany(m=>m.Body.Instructions).Select(i=>i.Operand as Mono.Cecil.MethodReference).First(m=>m!=null && m.Name=="get_zero" && m.DeclaringType.Name=="Vector3");
 getter.Body.Instructions.Clear(); getter.Body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Call,zero)); getter.Body.Instructions.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ret));
 } else if(kind=="gather") {
 var gather=manager.Methods.Single(m=>m.Name=="FindSectorObjects"); var one=gather.Body.Instructions.First(i=>i.OpCode==Mono.Cecil.Cil.OpCodes.Ldc_I4_1); one.OpCode=Mono.Cecil.Cil.OpCodes.Ldc_I4_2;
 } else if(kind=="helper") {
 var helper=manager.Methods.Single(m=>m.Name=="FindDistantObjects"); var called=helper.Body.Instructions.First(i=>i.Operand is Mono.Cecil.MethodReference mr && mr.Name=="get_Distant"); called.Operand=a.MainModule.Types.Single(t=>t.Name=="ZDO").Methods.Single(m=>m.Name=="get_Persistent");
 }
 Directory.CreateDirectory(Path.GetDirectoryName(output)); a.Write(output); } return 0;
 }}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;

namespace SkadiNet
{
    // Validates the raw gather contract, not a game/assembly version. Fingerprints contain
    // resolved member/type signatures, normalized opcodes and branch instruction ordinals;
    // metadata tokens, byte offsets, nops, assembly versions and MVIDs are excluded.
    // A changed implementation is conservatively skipped, not claimed to be incompatible.
    internal static class CandidateCacheContract
    {
        private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic |
                                                     BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        internal static MethodInfo[] ReadDependencies = Array.Empty<MethodInfo>();
        internal static ConstructorInfo[] ReadConstructors = Array.Empty<ConstructorInfo>();
        internal static MethodInfo[] MutationMethods = Array.Empty<MethodInfo>();
        internal static FieldInfo NearScratchField, DistantScratchField, VisitedField, ZoneSizeField;
        internal static FieldInfo PeerNetField, PeerPositionField, PeerSimulationField;
        internal static MethodInfo PeerGetRefPos, ZoneGetZone;
        internal static Type ZoneType, SimulationType, ZdoType, SectorIndexType;
        internal static string FailureReason { get; private set; }

        // Original Windows client 26249040 and dedicated server 26266951, Valheim 1.0.21.
        // Both were checked independently; this is a relevant-method contract, not a
        // whole DLL allowlist. Checked with an isolated original-metadata/mutation harness.
        private static readonly Dictionary<string, string> Expected = new Dictionary<string, string>
        {
            { "SimulationDistance::Equals(SimulationDistance):System.Boolean:instance", "2EB1B556271951DC725ECCCC7E536ED66C2CAB5CB6F836CE99B95FB3ABDF818C" },
            { "SimulationDistance::get_FarSimulationDistance():System.Int32:instance", "0E75FDF4E773A55D8DEFBB10F481BFB8294EC4914ECCFF901348180C6DF7C509" },
            { "SimulationDistance::get_IsClassic():System.Boolean:instance", "C6B14236AC0948EC3F06080C7722F6AF320A523A777B1978BC960BED95151995" },
            { "SimulationDistance::get_NearSimulationDistance():System.Int32:instance", "E10831CA8BCE93AA6D2B16B4A2261022D5A26FF8E33AAABDDD7A4ED04703AE85" },
            { "SimulationDistance::get_TotalSimulationDistance():System.Int32:instance", "21D8F4A2E129574AB25F33248455882C5FA09FECD585DD900E5E9AC98D9EDDA7" },
            { "UnityEngine.Vector3::get_sqrMagnitude():System.Single:instance", "C86A1F2457EEF11DE3FB9E500BF81CBF941AE18EBF0C3C21157D8341B5724656" },
            { "UnityEngine.Vector3::op_Subtraction(UnityEngine.Vector3,UnityEngine.Vector3):UnityEngine.Vector3:static", "F153E34DF71B2A5B2DFD6EB26623088964364C924C4B42CFEB631FB43CB6E2AF" },
            { "Utils::FloorToInt(System.Single):System.Int32:static", "8AFAA2B3301D5179E0919707F2718C5E9445B2050670B1205B949FACE3B5E564" },
            { "Vector2s::Equals(System.Object):System.Boolean:instance", "A1620634DD41EF20799137F7211DF5E6354D7303835EB00124E6278AA93DF1FA" },
            { "Vector2s::Equals(Vector2s):System.Boolean:instance", "4698AE0BBE64C80B9229421E02A20D3DA0685C17208CC4D7941B393D36CF382B" },
            { "Vector2s::GetHashCode():System.Int32:instance", "855F0D7F75E7378F2F9E373921BCE6D2BA1942D724F1DD6781DC4145E318566D" },
            { "ZDO::get_Distant():System.Boolean:instance", "A5A4B7B955F5770CD6336D72AD95971889E75EAE12332A35322AE561E39EF468" },
            { "ZDOMan::FindDistantObjects(Vector2s,System.Collections.Generic.List`1<ZDO>,System.Collections.Generic.HashSet`1<ZoneSystem+SectorIndex>):System.Void:instance", "61A984849C3146CE00DAFF7C04140323CB00C20D9544E8500DDAEF6D0E720149" },
            { "ZDOMan::FindObjects(Vector2s,System.Collections.Generic.List`1<ZDO>,System.Collections.Generic.HashSet`1<ZoneSystem+SectorIndex>):System.Void:instance", "9FCB790E1ADBE8CA2A65AC32ACD5B2DA351984D502BF9088916F4AA734084B94" },
            { "ZDOMan::FindSectorObjects(Vector2s,SimulationDistance,System.Collections.Generic.List`1<ZDO>,System.Collections.Generic.List`1<ZDO>):System.Void:instance", "8CC5893CBCB6159A01FF29F6B96B5B60B9A5D64BFBECDBF73B7F4AB3EFBDB09E" },
            { "ZNetPeer::GetRefPos():UnityEngine.Vector3:instance", "13EB5AA987969C95D28CDA9EC24BA914F943D19DD57E4AA685035F85F4493F82" },
            { "ZoneSystem+SectorIndex::GetHashCode():System.Int32:instance", "96207D91451817BB42334DDAA32B50031B57BA54B1E915191BC16882C9072136" },
            { "ZoneSystem::GetZone(UnityEngine.Vector3):Vector2s:static", "CE524EA98DD7B4B219F49F8CB813B916F6B7E619664D6F4B1FEAA055DCCD7D3D" },
            { "ZoneSystem::GetZonePos(Vector2s):UnityEngine.Vector3:static", "D09686B752A24DC5B92CA20A1EDB90DC262170F95D0E4F198CA11CFB337F5DFE" },
            { "ZoneSystem::SectorToIndex(System.Int32,System.Int32):ZoneSystem+SectorIndex:static", "D2320236FAD50E3C18771C0430BA23DA3AEE9C24AC8AF2A489FA6DCC966E338E" },
            { "ZoneSystem::SectorToIndex(Vector2s):ZoneSystem+SectorIndex:static", "BFAE14ECAF4727641EF8F3A8A64B0472019B04341BE07D6AB6BD6F705D818A81" },
            { "ZoneSystem::ZonesWithinRadius(Vector2s,Vector2s,System.Int32,System.Boolean):System.Boolean:instance", "4358BD658E66F438F31FEEFF9A5767CFE84C76AAFA690A0E8B9C2E84A7541D5B" },
            { "ZoneSystem::get_instance():ZoneSystem:static", "4EAEDB6D8C53C0563899758F40251D092EB4A01625114E67A4C061DA1DC5B722" },
            { "UnityEngine.Vector3::.ctor(System.Single,System.Single,System.Single):void:instance", "4BFE3926CAFCA4E91BD13FBAB8594FAFB13D6A39B8DC83E3B84D6ACE6F282BF0" },
            { "Vector2s::.ctor(System.Int32,System.Int32):void:instance", "99CACD678AFBC6F4C09C441BED77F3B6322467B80BC6A9A084610C23F6D4F56D" },
        };

        internal static bool Validate()
        {
            ReadDependencies = Array.Empty<MethodInfo>();
            ReadConstructors = Array.Empty<ConstructorInfo>();
            MutationMethods = Array.Empty<MethodInfo>();
            try
            {
                Resolve(out MethodInfo[] reads, out ConstructorInfo[] constructors, out MethodInfo[] mutations);
                foreach (MethodBase method in reads.Cast<MethodBase>().Concat(constructors))
                {
                    string key = MemberSignature(method);
                    if (!Expected.TryGetValue(key, out string expected) || Fingerprint(method) != expected)
                        throw new InvalidOperationException("Unrecognized raw candidate dependency: " + key);
                }
                ReadDependencies = reads;
                ReadConstructors = constructors;
                MutationMethods = mutations;
                FailureReason = null;
                return true;
            }
            catch (Exception ex)
            {
                FailureReason = ex.Message;
                return false;
            }
        }

        // Also used by the isolated original-metadata harness; does not execute game code.
        internal static void Resolve(out MethodInfo[] reads, out ConstructorInfo[] constructors, out MethodInfo[] mutations)
        {
            Type manager = ReflectionCache.ZDOManType ?? throw new InvalidOperationException("ZDOMan unavailable");
            MethodInfo gather = Unique(manager, "FindSectorObjects");
            ParameterInfo[] args = gather.GetParameters();
            if (gather.IsStatic || gather.ReturnType != typeof(void) || args.Length != 4)
                throw new InvalidOperationException("FindSectorObjects signature changed");
            ZoneType = args[0].ParameterType;
            SimulationType = args[1].ParameterType;
            Type list = args[2].ParameterType;
            if (ZoneType.FullName != "Vector2s" || SimulationType.FullName != "SimulationDistance" ||
                !ZoneType.IsValueType || !SimulationType.IsValueType || !list.IsGenericType ||
                list.GetGenericTypeDefinition() != typeof(List<>) || args[3].ParameterType != list)
                throw new InvalidOperationException("Candidate argument types changed");
            ZdoType = list.GetGenericArguments()[0];
            Type zones = manager.Assembly.GetType("ZoneSystem", true);
            Type netPeer = manager.Assembly.GetType("ZNetPeer", true);
            Type zdoPeer = manager.GetNestedType("ZDOPeer", BindingFlags.Public | BindingFlags.NonPublic);
            if (zdoPeer == null) throw new InvalidOperationException("ZDO peer type unavailable");
            PeerNetField = Field(zdoPeer, "m_peer", netPeer, false);
            PeerPositionField = Field(netPeer, "m_refPos", typeof(UnityEngine.Vector3), false);
            PeerSimulationField = Field(netPeer, "m_simulationDistance", SimulationType, false);
            PeerGetRefPos = Exact(netPeer, "GetRefPos");
            ZoneGetZone = Exact(zones, "GetZone", typeof(UnityEngine.Vector3));
            if (PeerGetRefPos.IsStatic || PeerGetRefPos.ReturnType != typeof(UnityEngine.Vector3) ||
                !ZoneGetZone.IsStatic || ZoneGetZone.ReturnType != ZoneType)
                throw new InvalidOperationException("Peer admission query signature changed");
            SectorIndexType = zones.GetNestedType("SectorIndex", BindingFlags.Public);
            if (ZdoType.FullName != "ZDO" || SectorIndexType == null || !SectorIndexType.IsValueType)
                throw new InvalidOperationException("Candidate element types changed");
            NearScratchField = Field(manager, "m_tempSectorObjects", list, true);
            DistantScratchField = Field(manager, "m_tempToSyncDistant", list, true);
            VisitedField = Field(manager, "m_visitedSectorIndices", typeof(HashSet<>).MakeGenericType(SectorIndexType), true);
            ZoneSizeField = Field(zones, "m_zoneSize", typeof(float), false);
            Field(manager, "m_objectsBySector", list.MakeArrayType(), true);
            Field(manager, "m_portalObjects", typeof(Dictionary<,>).MakeGenericType(SectorIndexType, list), true);
            Field(ZoneType, "x", typeof(short), false);
            Field(ZoneType, "y", typeof(short), false);
            Field(SectorIndexType, "Sector", typeof(uint), false);
            if (ZoneType.GetFields(Declared).Count(field => !field.IsStatic) != 2 ||
                SectorIndexType.GetFields(Declared).Count(field => !field.IsStatic) != 1 ||
                SimulationType.GetFields(Declared).Count(field => !field.IsStatic) != 3 ||
                !typeof(IEquatable<>).MakeGenericType(ZoneType).IsAssignableFrom(ZoneType) ||
                !typeof(IEquatable<>).MakeGenericType(SimulationType).IsAssignableFrom(SimulationType))
                throw new InvalidOperationException("Candidate key/value struct shape changed");
            Field(SimulationType, "m_nearSimulationDistance", typeof(int), true);
            Field(SimulationType, "m_farSimulationDistance", typeof(int), true);
            Field(SimulationType, "m_classic", typeof(bool), true);

            var roots = new List<MethodBase>
            {
                gather, PeerGetRefPos, ZoneGetZone,
                Exact(ZoneType, "Equals", ZoneType), Exact(ZoneType, "Equals", typeof(object)),
                Exact(ZoneType, "GetHashCode"), Exact(SimulationType, "Equals", SimulationType),
                Exact(SectorIndexType, "GetHashCode"), Exact(SimulationType, "get_FarSimulationDistance")
            };
            // Recursively includes FindObjects/FindDistantObjects, distance getters,
            // sector conversion, Distant getter, peer position getter and called
            // Vector2s/Vector3/Utils.FloorToInt helpers. Admission may read m_refPos
            // directly only while the original trivial getter remains unpatched.
            // BCL collection primitives are not game-specific compatibility contracts.
            var allowed = new HashSet<Type> { manager, zones, netPeer, ZdoType, ZoneType, SimulationType,
                                             SectorIndexType, typeof(UnityEngine.Vector3), ZoneType.Assembly.GetType("Utils", true) };
            var closure = new HashSet<MethodBase>();
            for (int index = 0; index < roots.Count; index++)
            {
                MethodBase method = roots[index];
                if (!closure.Add(method)) continue;
                if (method.GetMethodBody() == null) throw new InvalidOperationException("Dependency body unavailable: " + method);
                foreach (CodeInstruction instruction in PatchProcessor.GetOriginalInstructions(method))
                    if (instruction.operand is MethodBase called && allowed.Contains(called.DeclaringType)) roots.Add(called);
            }
            reads = closure.OfType<MethodInfo>().OrderBy(MemberSignature, StringComparer.Ordinal).ToArray();
            constructors = closure.OfType<ConstructorInfo>().OrderBy(MemberSignature, StringComparer.Ordinal).ToArray();
            var mutationNames = new[] { "AddToSector", "InitialAddToSector", "RemoveFromSector", "AddIfPortal",
                "HandleDestroyedZDO", "ResetSectorArray", "ResetBeforeLoad", "ShutDown", "Load", "LoadChunks", "GetPortals" };
            mutations = mutationNames.Select(name => Unique(manager, name)).Concat(new[]
            {
                Exact(ZdoType, "set_Distant", typeof(bool)), Exact(ZdoType, "Init"), Exact(ZdoType, "Reset"), Unique(ZdoType, "Initialize")
            }).ToArray();
            if (mutations.Any(method => method.IsStatic || method.GetMethodBody() == null))
                throw new InvalidOperationException("Mutation boundary changed");
            string[] expectedMutations =
            {
                "ZDOMan::AddToSector(ZDO,ZoneSystem+SectorIndex):System.Void:instance",
                "ZDOMan::InitialAddToSector(ZDO,ZoneSystem+SectorIndex):System.Void:instance",
                "ZDOMan::RemoveFromSector(ZDO,ZoneSystem+SectorIndex):System.Void:instance",
                "ZDOMan::AddIfPortal(ZDO,System.Int32):System.Void:instance",
                "ZDOMan::HandleDestroyedZDO(ZDOID):System.Void:instance",
                "ZDOMan::ResetSectorArray():System.Void:instance",
                "ZDOMan::ResetBeforeLoad():System.Void:instance",
                "ZDOMan::ShutDown():System.Void:instance",
                "ZDOMan::Load(System.IO.BinaryReader,Version+World):System.Void:instance",
                "ZDOMan::LoadChunks(System.String,FileHelpers+FileSource,Version+World):System.Void:instance",
                "ZDOMan::GetPortals():System.Collections.Generic.Dictionary`2<ZoneSystem+SectorIndex,System.Collections.Generic.List`1<ZDO>>:instance",
                "ZDO::set_Distant(System.Boolean):System.Void:instance",
                "ZDO::Init():System.Void:instance",
                "ZDO::Reset():System.Void:instance",
                "ZDO::Initialize(ZDOID,UnityEngine.Vector3):System.Void:instance"
            };
            if (!mutations.Select(MemberSignature).SequenceEqual(expectedMutations))
                throw new InvalidOperationException("Mutation signature contract changed");
            // Hooks surround the whole mutation body, including callbacks and exceptions;
            // unrelated load/save implementation changes do not require a new body hash.
        }

        private static FieldInfo Field(Type type, string name, Type fieldType, bool isPrivate)
        {
            FieldInfo field = type.GetField(name, Declared);
            if (field == null || field.IsStatic || field.FieldType != fieldType || field.IsPrivate != isPrivate)
                throw new InvalidOperationException("Field contract changed: " + type.FullName + "." + name);
            return field;
        }

        private static MethodInfo Unique(Type type, string name)
        {
            MethodInfo[] methods = type.GetMethods(Declared).Where(method => method.Name == name).ToArray();
            if (methods.Length != 1) throw new InvalidOperationException("Ambiguous/missing method: " + type.FullName + "." + name);
            return methods[0];
        }

        private static MethodInfo Exact(Type type, string name, params Type[] parameters) =>
            type.GetMethod(name, Declared, null, parameters, null) ??
            throw new InvalidOperationException("Missing method: " + type.FullName + "." + name);

        internal static string Fingerprint(MethodBase method)
        {
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(method);
            var labels = new Dictionary<Label, int>();
            int ordinal = 0;
            foreach (CodeInstruction instruction in code)
            {
                foreach (Label label in instruction.labels) labels[label] = ordinal;
                if (instruction.opcode != OpCodes.Nop) ordinal++;
            }
            var text = new StringBuilder(MemberSignature(method)).Append('\n');
            MethodBody body = method.GetMethodBody();
            foreach (LocalVariableInfo local in body.LocalVariables)
                text.Append("local:").Append(TypeSignature(local.LocalType)).Append(':').Append(local.IsPinned).Append('\n');
            foreach (CodeInstruction instruction in code)
            {
                foreach (ExceptionBlock block in instruction.blocks)
                    text.Append("block:").Append(block.blockType).Append(':').Append(TypeSignature(block.catchType)).Append('\n');
                if (instruction.opcode == OpCodes.Nop) continue;
                string op = instruction.opcode.Name;
                object operand = instruction.operand;
                if (operand is Label || operand is Label[])
                    op = op.EndsWith(".s", StringComparison.Ordinal) ? op.Substring(0, op.Length - 2) : op;
                if (op.StartsWith("ldc.i4.", StringComparison.Ordinal) && op != "ldc.i4.s")
                { operand = op == "ldc.i4.m1" ? -1 : int.Parse(op.Substring(7), CultureInfo.InvariantCulture); op = "ldc.i4"; }
                else if (op == "ldc.i4.s") op = "ldc.i4";
                foreach (string localOp in new[] { "ldarg", "ldarga", "starg", "ldloc", "ldloca", "stloc" })
                {
                    if (!op.StartsWith(localOp + ".", StringComparison.Ordinal)) continue;
                    string suffix = op.Substring(localOp.Length + 1);
                    if (suffix != "s") operand = int.Parse(suffix, CultureInfo.InvariantCulture);
                    op = localOp;
                    break;
                }
                text.Append(op).Append(':');
                if (operand is Label target) text.Append(labels[target]);
                else if (operand is Label[] targets) text.Append(string.Join(",", targets.Select(label => labels[label])));
                else if (operand is MemberInfo member) text.Append(MemberSignature(member));
                else if (operand is LocalVariableInfo local) text.Append(local.LocalIndex);
                else if (operand is ParameterInfo parameter) text.Append(parameter.Position + (method.IsStatic ? 0 : 1));
                else if (operand is string value) text.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(value)));
                else if (operand != null) text.Append(Convert.ToString(operand, CultureInfo.InvariantCulture));
                text.Append('\n');
            }
            using (SHA256 hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()))).Replace("-", "");
        }

        internal static string MemberSignature(MemberInfo member)
        {
            if (member is Type type) return TypeSignature(type);
            if (member is FieldInfo field) return TypeSignature(field.DeclaringType) + "::" + field.Name + ":" + TypeSignature(field.FieldType);
            if (member is MethodBase method)
            {
                string result = method is MethodInfo info ? TypeSignature(info.ReturnType) : "void";
                return TypeSignature(method.DeclaringType) + "::" + method.Name + "(" +
                       string.Join(",", method.GetParameters().Select(parameter => TypeSignature(parameter.ParameterType))) +
                       "):" + result + (method.IsStatic ? ":static" : ":instance");
            }
            throw new InvalidOperationException("Unsupported metadata operand: " + member);
        }

        private static string TypeSignature(Type type)
        {
            if (type == null) return "";
            if (type.IsByRef) return TypeSignature(type.GetElementType()) + "&";
            if (type.IsPointer) return TypeSignature(type.GetElementType()) + "*";
            if (type.IsArray) return TypeSignature(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            if (type.IsGenericParameter) return "!" + type.GenericParameterPosition;
            if (type.IsGenericType) return type.GetGenericTypeDefinition().FullName + "<" + string.Join(",", type.GetGenericArguments().Select(TypeSignature)) + ">";
            return type.FullName;
        }
    }
}

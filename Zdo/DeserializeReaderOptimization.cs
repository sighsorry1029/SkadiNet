using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using HarmonyLib.Public.Patching;

namespace SkadiNet
{
    /// <summary>Removes only Deserialize's fourteen per-call reader/setter delegates.</summary>
    internal static class DeserializeReaderOptimization
    {
        private const string Owner = Plugin.PluginGuid + ".deserialize-readers";
        private static readonly Type[] ValueTypes = { typeof(float), typeof(UnityEngine.Vector3), typeof(UnityEngine.Quaternion),
            typeof(int), typeof(long), typeof(string), typeof(byte[]) };
        private static readonly string[] ReaderNames = { "ReadSingle", "ReadVector3", "ReadQuaternion", "ReadInt", "ReadLong", "ReadString", "ReadByteArray" };
        private static readonly MethodInfo Rewrite = AccessTools.DeclaredMethod(typeof(DeserializeReaderOptimization), nameof(Transpile));
        private static readonly MethodInfo Gate = AccessTools.DeclaredMethod(typeof(DeserializeReaderOptimization), nameof(CanOptimize));
        private static readonly MethodInfo TypedRead = AccessTools.DeclaredMethod(typeof(DeserializeReaderOptimization), nameof(ReadData));
        private static Harmony _harmony;
        private static MethodInfo _deserialize, _readDefinition;
        private static Type _kind, _uid;
        private static MethodInfo[] _readers, _setters, _originalHelpers;
        private static SerializationPatchWatch _patchWatch;
        private static bool _installed, _rewritten;

        internal static void Install()
        {
            if (_installed) return;
            try
            {
                Resolve();
                Validate(PatchProcessor.GetOriginalInstructions(_deserialize));
                ValidateHelper();
                _patchWatch = new SerializationPatchWatch(_deserialize, _readDefinition, _originalHelpers);
                _harmony = new Harmony(Owner);
                _harmony.Patch(_deserialize, transpiler: new HarmonyMethod(Rewrite) { priority = Priority.Last });
                if (!_rewritten) throw new InvalidOperationException("Deserialize rewrite did not install.");
                _patchWatch.RecordTranspiler(Owner, Rewrite);
                _installed = true;
                Plugin.Log?.LogInfo("Installed allocation-reduced ZDO readers; field order and received package format remain unchanged.");
            }
            catch (Exception ex)
            {
                Shutdown();
                Plugin.Log?.LogWarning("Skipped ZDO reader optimization; original deserialization remains active: " + ex.Message);
            }
        }

        internal static void Shutdown()
        {
            _installed = false;
            try { _harmony?.UnpatchSelf(); _harmony = null; }
            catch (Exception ex) { Plugin.Log?.LogWarning("ZDO readers are inactive; cleanup failed: " + ex.Message); }
            _patchWatch = null;
        }

        internal static bool CanOptimize() =>
            _installed && ModConfig.Enabled?.Value == true && _patchWatch.AllowsOptimization();

        private static void Resolve()
        {
            Type package = ReflectionCache.ZPackageType, zdo = ReflectionCache.ZDOType;
            _deserialize = AccessTools.DeclaredMethod(zdo, "Deserialize", new[] { package });
            Type extra = zdo.Assembly.GetType("ZDOExtraData");
            _kind = extra?.GetNestedType("Type", BindingFlags.Public);
            _uid = zdo.Assembly.GetType("ZDOID");
            _readDefinition = zdo.Assembly.GetType("ZDODataHelper")?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SingleOrDefault(m => m.Name == "ReadData" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1);
            if (_deserialize == null || _deserialize.IsStatic || _deserialize.ReturnType != typeof(void) ||
                _kind == null || !_kind.IsEnum || _uid == null || !_uid.IsValueType || _readDefinition == null)
                throw new InvalidOperationException("Deserialize/helper signatures changed.");
            MethodInfo count = AccessTools.DeclaredMethod(zdo, "ReadNumItems", new[] { package });
            MethodInfo reserve = AccessTools.DeclaredMethod(extra, "Reserve", new[] { _uid, _kind, typeof(int) });
            if (count == null || !count.IsPublic || !count.IsStatic || count.ReturnType != typeof(int) ||
                reserve == null || !reserve.IsPublic || !reserve.IsStatic || reserve.ReturnType != typeof(void))
                throw new InvalidOperationException("Read count/reserve API changed.");
            _readers = new MethodInfo[ValueTypes.Length]; _setters = new MethodInfo[ValueTypes.Length];
            _originalHelpers = new MethodInfo[ValueTypes.Length];
            for (int i = 0; i < ValueTypes.Length; i++)
            {
                Type value = ValueTypes[i];
                _readers[i] = AccessTools.DeclaredMethod(package, ReaderNames[i], Type.EmptyTypes);
                _setters[i] = AccessTools.DeclaredMethod(extra, "Add", new[] { _uid, typeof(int), value });
                _originalHelpers[i] = _readDefinition.MakeGenericMethod(value);
                Type[] parameters = { typeof(bool), package, _kind, _uid, typeof(Func<>).MakeGenericType(value),
                    typeof(Action<,,>).MakeGenericType(_uid, typeof(int), value) };
                if (_readers[i] == null || !_readers[i].IsPublic || _readers[i].IsStatic || _readers[i].ReturnType != value ||
                    _setters[i] == null || !_setters[i].IsPublic || !_setters[i].IsStatic || _setters[i].ReturnType != typeof(void) ||
                    _originalHelpers[i].ReturnType != typeof(void) || !_originalHelpers[i].GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters))
                    throw new InvalidOperationException("Typed reader contract changed: " + value);
                AccessTools.DeclaredMethod(typeof(DeserializeReaderOptimization), nameof(InitializeReader))
                    .MakeGenericMethod(_kind, _uid, value).Invoke(null, new object[] { _readers[i], _setters[i], reserve, count });
            }
        }

        private static class Reader<TKind, TId, TValue> { internal static Action<bool, object, TKind, TId> Value; }
        private static void InitializeReader<TKind, TId, TValue>(MethodInfo readValue, MethodInfo addValue, MethodInfo reserve, MethodInfo readCount)
        {
            // Build complete typed loops once. Values and package state remain local
            // to each call, including reentrant reads and exceptions partway through.
            Type packageType = readValue.DeclaringType;
            var read = Expression.Parameter(typeof(bool)); var package = Expression.Parameter(typeof(object));
            var kind = Expression.Parameter(typeof(TKind)); var uid = Expression.Parameter(typeof(TId));
            var typed = Expression.Variable(packageType); var count = Expression.Variable(typeof(int));
            var index = Expression.Variable(typeof(int)); var key = Expression.Variable(typeof(int));
            var value = Expression.Variable(typeof(TValue));
            LabelTarget done = Expression.Label(), loopDone = Expression.Label();
            MethodInfo readKey = AccessTools.DeclaredMethod(packageType, "ReadInt", Type.EmptyTypes);
            Expression body = Expression.Block(new[] { typed, count, index, key, value },
                Expression.IfThen(Expression.Not(read), Expression.Return(done)),
                Expression.Assign(typed, Expression.Convert(package, packageType)),
                Expression.Assign(count, Expression.Call(readCount, typed)),
                Expression.Call(reserve, uid, kind, count),
                Expression.Assign(index, Expression.Constant(0)),
                Expression.Loop(Expression.IfThenElse(Expression.LessThan(index, count), Expression.Block(
                    Expression.Assign(key, Expression.Call(typed, readKey)),
                    Expression.Assign(value, Expression.Call(typed, readValue)),
                    Expression.Call(addValue, uid, key, value), Expression.PostIncrementAssign(index), Expression.Empty()),
                    Expression.Break(loopDone)), loopDone), Expression.Label(done));
            Reader<TKind, TId, TValue>.Value = Expression.Lambda<Action<bool, object, TKind, TId>>(body, read, package, kind, uid).Compile();
        }

        private static void ReadData<TKind, TId, TValue>(bool read, object package, TKind kind, TId uid) =>
            Reader<TKind, TId, TValue>.Value(read, package, kind, uid);

        private static void ValidateHelper()
        {
            // Relevant normalized method IL only; DLL version/MVID/hash is not an
            // execution gate. Package readers, Reserve and Add are still called.
            const string expected = "E0FFC907DB5F703418F04AE3B365666087582259C1D6699E8BBFB3D5152A6A8A";
            if (CandidateCacheContract.Fingerprint(_originalHelpers[0]) != expected)
                throw new InvalidOperationException("ReadData body changed.");
        }

        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var original = instructions.ToList(); _rewritten = false;
            try
            {
                // A later target patch must see a single original body. Otherwise a
                // first-match foreign transpiler could change only the inactive copy.
                PatchInfo current = PatchManager.GetPatchInfo(_deserialize);
                if (current != null && (current.prefixes.Length != 0 || current.postfixes.Length != 0 ||
                    current.finalizers.Length != 0 || current.ilmanipulators.Length != 0 ||
                    current.transpilers.Any(p => p.owner != Owner || p.PatchMethod != Rewrite))) return original;
                HashSet<int> removed = Validate(original);
                if (generator == null) throw new InvalidOperationException("No IL generator.");
                var optimized = Clone(original, generator);
                for (int i = 0; i < optimized.Count; i++)
                {
                    if (removed.Contains(i)) { optimized[i].opcode = OpCodes.Nop; optimized[i].operand = null; }
                    else if (original[i].operand is MethodInfo called && called.IsGenericMethod && called.GetGenericMethodDefinition() == _readDefinition)
                        optimized[i].operand = TypedRead.MakeGenericMethod(_kind, _uid, called.GetGenericArguments()[0]);
                }
                Label fallback = generator.DefineLabel();
                var untouched = Clone(original, generator); untouched[0].labels.Add(fallback);
                var result = new List<CodeInstruction> { new CodeInstruction(OpCodes.Call, Gate), new CodeInstruction(OpCodes.Brfalse, fallback) };
                result.AddRange(optimized); result.AddRange(untouched); _rewritten = true;
                return result;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("Deserialize allocation contract changed; original/current body retained: " + ex.Message);
                return original;
            }
        }

        internal static HashSet<int> Validate(List<CodeInstruction> code)
        {
            if (code.Count == 0 || code.Any(c => c.blocks.Count != 0) || code.Last().opcode != OpCodes.Ret)
                throw new InvalidOperationException("Deserialize body boundaries changed.");
            var removed = new HashSet<int>(); var seen = new HashSet<Type>();
            foreach (int i in Enumerable.Range(0, code.Count))
            {
                if (!(code[i].operand is MethodInfo called) || !called.IsGenericMethod || called.GetGenericMethodDefinition() != _readDefinition) continue;
                Type value = called.GetGenericArguments()[0]; int kind = Array.IndexOf(ValueTypes, value);
                if (i < 6 || kind < 0 || !seen.Add(value) || code[i].opcode != OpCodes.Call ||
                    code[i - 6].opcode != OpCodes.Ldarg_1 || code[i - 5].opcode != OpCodes.Ldftn || !Equals(code[i - 5].operand, _readers[kind]) ||
                    !DelegateConstructor(code[i - 4], typeof(Func<>).MakeGenericType(value)) ||
                    code[i - 3].opcode != OpCodes.Ldnull || code[i - 2].opcode != OpCodes.Ldftn || !Equals(code[i - 2].operand, _setters[kind]) ||
                    !DelegateConstructor(code[i - 1], typeof(Action<,,>).MakeGenericType(_uid, typeof(int), value)))
                    throw new InvalidOperationException("Reader/setter callback construction changed.");
                // The final instruction immediately before ReadData is part of the
                // setter construction; no branch may enter any removed stack region.
                for (int j = i - 6; j < i; j++)
                {
                    if (code[j].labels.Count != 0) throw new InvalidOperationException("Branch enters callback construction.");
                    removed.Add(j);
                }
            }
            if (seen.Count != ValueTypes.Length) throw new InvalidOperationException("Deserialize reader count changed.");
            return removed;
        }

        private static bool DelegateConstructor(CodeInstruction code, Type type) => code.opcode == OpCodes.Newobj &&
            code.operand is ConstructorInfo ctor && ctor.DeclaringType == type &&
            ctor.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(object), typeof(IntPtr) });

        private static List<CodeInstruction> Clone(List<CodeInstruction> source, ILGenerator generator)
        {
            var labels = source.SelectMany(c => c.labels).Distinct().ToDictionary(l => l, l => generator.DefineLabel());
            var result = new List<CodeInstruction>(source.Count);
            foreach (CodeInstruction instruction in source)
            {
                var copy = new CodeInstruction(instruction) { labels = instruction.labels.Select(l => labels[l]).ToList() };
                if (instruction.operand is Label label) copy.operand = labels[label];
                else if (instruction.operand is Label[] targets) copy.operand = targets.Select(l => labels[l]).ToArray();
                if (copy.opcode.OperandType == OperandType.ShortInlineBrTarget)
                    copy.opcode = (OpCode)typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
                        .Single(f => f.FieldType == typeof(OpCode) && ((OpCode)f.GetValue(null)).Name == copy.opcode.Name.Substring(0, copy.opcode.Name.Length - 2)).GetValue(null);
                result.Add(copy);
            }
            return result;
        }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using HarmonyLib.Public.Patching;

namespace SkadiNet
{
    /// <summary>Removes only Serialize's per-call closure and seven writer delegates.</summary>
    internal static class SerializeWriterOptimization
    {
        private const string Owner = Plugin.PluginGuid + ".serialize-writers";
        private static readonly Type[] ValueTypes = { typeof(float), typeof(UnityEngine.Vector3), typeof(UnityEngine.Quaternion),
            typeof(int), typeof(long), typeof(string), typeof(byte[]) };
        private static readonly MethodInfo Rewrite = AccessTools.DeclaredMethod(typeof(SerializeWriterOptimization), nameof(Transpile));
        private static readonly MethodInfo Gate = AccessTools.DeclaredMethod(typeof(SerializeWriterOptimization), nameof(CanOptimize));
        private static readonly MethodInfo TypedWrite = AccessTools.DeclaredMethod(typeof(SerializeWriterOptimization), nameof(WriteData));
        private static Harmony _harmony;
        private static MethodInfo _serialize, _writeDefinition;
        private static FieldInfo _packageField;
        private static ConstructorInfo _closureConstructor;
        private static MethodInfo[] _callbacks, _writes, _originalHelpers, _registryMethods;
        private static PatchInfo[] _states = Array.Empty<PatchInfo>();
        private static PatchInfo[] _genericStates = Array.Empty<PatchInfo>();
        private static IDictionary _registry;
        private static int _registryCount;
        private static Patch _ownPatch;
        private static bool _enabled, _installed, _rewritten;

        internal static void Install()
        {
            if (_installed) return;
            try
            {
                Resolve();
                var original = PatchProcessor.GetOriginalInstructions(_serialize);
                Validate(original);
                ValidateHelpers();
                var dependencies = new List<MethodBase> { _serialize, _closureConstructor, _writeDefinition };
                dependencies.AddRange(_callbacks); dependencies.AddRange(_registryMethods);
                foreach (MethodInfo helper in _originalHelpers) PatchManager.ToPatchInfo(helper);
                // Callback identity is observable by WriteData hooks; direct writers may
                // only replace that layer when the relevant original contracts are intact.
                _states = dependencies.Distinct().Select(PatchManager.ToPatchInfo).ToArray();
                RefreshGenericWatch();
                if (_states.Any(s => !Empty(s)) || _genericStates.Any(s => !Empty(s)))
                    throw new InvalidOperationException("Related serialization hooks are already installed.");
                _harmony = new Harmony(Owner);
                _harmony.Patch(_serialize, transpiler: new HarmonyMethod(Rewrite) { priority = Priority.Last });
                if (!_rewritten) throw new InvalidOperationException("Serialize rewrite did not install.");
                _ownPatch = _states[0].transpilers.Single(p => p.owner == Owner && p.PatchMethod == Rewrite);
                _installed = true; _enabled = true;
                Plugin.Log?.LogInfo("Installed allocation-reduced ZDO writers; per-call data snapshots and package bytes remain unchanged.");
            }
            catch (Exception ex)
            {
                Shutdown();
                Plugin.Log?.LogWarning("Skipped ZDO writer optimization; original serialization remains active: " + ex.Message);
            }
        }

        internal static void Shutdown()
        {
            _enabled = false; _installed = false;
            try { _harmony?.UnpatchSelf(); _harmony = null; }
            catch (Exception ex) { Plugin.Log?.LogWarning("ZDO writers are inactive; cleanup failed: " + ex.Message); }
            _states = Array.Empty<PatchInfo>(); _ownPatch = null;
            _genericStates = Array.Empty<PatchInfo>(); _registry = null;
        }

        private static bool Empty(PatchInfo info) => info.prefixes.Length == 0 && info.postfixes.Length == 0 &&
            info.transpilers.Length == 0 && info.finalizers.Length == 0 && info.ilmanipulators.Length == 0;

        internal static bool CanOptimize()
        {
            if (!_enabled || ModConfig.Enabled?.Value != true) return false;
            if (_registry.Count != _registryCount)
            {
                try { RefreshGenericWatch(); }
                catch { _enabled = false; return false; }
            }
            foreach (PatchInfo generic in _genericStates) if (!Empty(generic)) return false;
            for (int i = 0; i < _states.Length; i++)
            {
                PatchInfo s = _states[i];
                if (s.prefixes.Length != 0 || s.postfixes.Length != 0 || s.finalizers.Length != 0 || s.ilmanipulators.Length != 0)
                    return false;
                if (i == 0 ? s.transpilers.Length != 1 || !ReferenceEquals(s.transpilers[0], _ownPatch) : s.transpilers.Length != 0)
                    return false;
            }
            return true;
        }

        private static void Resolve()
        {
            Type package = ReflectionCache.ZPackageType, zdo = ReflectionCache.ZDOType;
            _serialize = AccessTools.DeclaredMethod(zdo, "Serialize", new[] { package });
            if (_serialize == null || _serialize.ReturnType != typeof(void) || _serialize.IsStatic)
                throw new InvalidOperationException("Serialize signature changed.");
            var code = PatchProcessor.GetOriginalInstructions(_serialize);
            _closureConstructor = code.FirstOrDefault()?.operand as ConstructorInfo;
            Type closure = _closureConstructor?.DeclaringType;
            _packageField = closure?.GetField("pkg", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (closure == null || closure.DeclaringType != zdo || _packageField?.FieldType != package ||
                _packageField.IsStatic || _closureConstructor.GetParameters().Length != 0 ||
                closure.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Length != 1)
                throw new InvalidOperationException("Serialize capture layout changed.");
            _writeDefinition = zdo.Assembly.GetType("ZDODataHelper")?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SingleOrDefault(m => m.Name == "WriteData" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1);
            if (_writeDefinition == null) throw new InvalidOperationException("WriteData unavailable.");
            _callbacks = new MethodInfo[ValueTypes.Length]; _writes = new MethodInfo[ValueTypes.Length + 1];
            _originalHelpers = new MethodInfo[ValueTypes.Length];
            for (int i = 0; i < ValueTypes.Length; i++)
            {
                Type value = ValueTypes[i];
                _callbacks[i] = closure.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .SingleOrDefault(m => m.ReturnType == typeof(void) && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == value);
                _writes[i] = AccessTools.DeclaredMethod(package, "Write", new[] { value });
                _originalHelpers[i] = _writeDefinition.MakeGenericMethod(value);
                if (_callbacks[i] == null || _writes[i] == null || _writes[i].IsStatic || _writes[i].ReturnType != typeof(void))
                    throw new InvalidOperationException("Writer contract changed: " + value);
                AccessTools.DeclaredMethod(typeof(SerializeWriterOptimization), nameof(InitializeWriter)).MakeGenericMethod(value)
                    .Invoke(null, new object[] { _writes[i] });
            }
            _writes[ValueTypes.Length] = AccessTools.DeclaredMethod(package, "WriteNumItems", new[] { typeof(int) });
            if (_writes[ValueTypes.Length] == null) throw new InvalidOperationException("Count writer unavailable.");
            // HarmonyX retains records after unpatching. Counting this validated
            // dictionary detects new generic instantiations without a global scan per
            // ZDO; live arrays catch later changes to records that already existed.
            FieldInfo registry = AccessTools.DeclaredField(typeof(PatchManager), "PatchInfos");
            if (registry == null || !registry.IsStatic || registry.FieldType != typeof(Dictionary<MethodBase, PatchInfo>))
                throw new InvalidOperationException("Harmony patch-record registry unavailable.");
            // The retained-record/count contract is private to HarmonyX: fail closed
            // on relevant method changes, not on unrelated versions or whole DLL IDs.
            string[] names = { "ToPatchInfo", "GetPatchInfo", "GetPatchedMethods" };
            string[] fingerprints = {
                "32D9B3EC206625D852211C32ADFB5FCEFCA4B984E981D11AD0A71E788BD18D73",
                "1ADBF6B5D169CCF2191B8E20EBA25F5E99AB83A901958D384E66214D50010C72",
                "41ED9AAC390F9E0472F70A1A29546B4C42778FABBA6D58053C2D1E3F117785DF" };
            _registryMethods = names.Select(name => AccessTools.DeclaredMethod(typeof(PatchManager), name)).ToArray();
            for (int i = 0; i < names.Length; i++)
                if (CandidateCacheContract.Fingerprint(_registryMethods[i]) != fingerprints[i])
                    throw new InvalidOperationException("Harmony patch-record behavior changed: " + names[i]);
            _registry = (IDictionary)registry.GetValue(null);
            _registryCount = -1;
        }

        private static void RefreshGenericWatch()
        {
            int count = _registry.Count;
            _genericStates = PatchManager.GetPatchedMethods().OfType<MethodInfo>()
                .Where(m => m.IsGenericMethod && !m.IsGenericMethodDefinition && m.GetGenericMethodDefinition() == _writeDefinition)
                .Select(PatchManager.ToPatchInfo).ToArray();
            _registryCount = count;
        }

        private static class Writer<T> { internal static Action<object, List<KeyValuePair<int, T>>> Value; }
        private static void InitializeWriter<T>(MethodInfo writeValue)
        {
            // Compile one complete typed writer at startup. Per-entry key/value writes
            // call the actual package methods directly instead of adding two delegates
            // to every item in a large list. This avoids game compile references.
            Type packageType = writeValue.DeclaringType;
            ParameterExpression package = Expression.Parameter(typeof(object)), data = Expression.Parameter(typeof(List<KeyValuePair<int, T>>));
            ParameterExpression typed = Expression.Variable(packageType), iterator = Expression.Variable(typeof(List<KeyValuePair<int, T>>.Enumerator));
            ParameterExpression item = Expression.Variable(typeof(KeyValuePair<int, T>));
            LabelTarget done = Expression.Label(), loopDone = Expression.Label();
            MethodInfo writeCount = AccessTools.DeclaredMethod(packageType, "WriteNumItems", new[] { typeof(int) });
            MethodInfo writeKey = AccessTools.DeclaredMethod(packageType, "Write", new[] { typeof(int) });
            Expression loop = Expression.Loop(Expression.IfThenElse(Expression.Call(iterator, "MoveNext", Type.EmptyTypes),
                Expression.Block(Expression.Assign(item, Expression.Property(iterator, "Current")),
                    Expression.Call(typed, writeKey, Expression.Property(item, "Key")),
                    Expression.Call(typed, writeValue, Expression.Property(item, "Value"))), Expression.Break(loopDone)), loopDone);
            Expression body = Expression.Block(new[] { typed, iterator, item },
                Expression.IfThen(Expression.Equal(Expression.Property(data, "Count"), Expression.Constant(0)), Expression.Return(done)),
                Expression.Assign(typed, Expression.Convert(package, packageType)),
                Expression.Call(typed, writeCount, Expression.Property(data, "Count")),
                Expression.Assign(iterator, Expression.Call(data, "GetEnumerator", Type.EmptyTypes)),
                Expression.TryFinally(loop, Expression.Call(iterator, "Dispose", Type.EmptyTypes)), Expression.Label(done));
            Writer<T>.Value = Expression.Lambda<Action<object, List<KeyValuePair<int, T>>>>(body, package, data).Compile();
        }

        // The original snapshots, enumeration checks and original Write overloads are
        // retained. Only the callback layer is removed; package state is never global.
        private static void WriteData<T>(object package, List<KeyValuePair<int, T>> data) => Writer<T>.Value(package, data);
        private static void ValidateHelpers()
        {
            // Relevant-method-only normalized IL; unrelated DLL versions/tokens/MVIDs
            // are not acceptance gates. Keep the existing shared normalization utility.
            const string expected = "5912C6595A87674063B519607CDD0C2C0618D541F7481F328BA5F5664E60DB46";
            if (CandidateCacheContract.Fingerprint(_originalHelpers[0]) != expected)
                throw new InvalidOperationException("WriteData body changed.");
            List<CodeInstruction> constructor = PatchProcessor.GetOriginalInstructions(_closureConstructor).Where(c => c.opcode != OpCodes.Nop).ToList();
            if (constructor.Count != 3 || constructor[0].opcode != OpCodes.Ldarg_0 ||
                !Equals(constructor[1].operand, typeof(object).GetConstructor(Type.EmptyTypes)) || constructor[2].opcode != OpCodes.Ret)
                throw new InvalidOperationException("Capture constructor changed.");
            for (int i = 0; i < _callbacks.Length; i++)
            {
                List<CodeInstruction> body = PatchProcessor.GetOriginalInstructions(_callbacks[i]).Where(c => c.opcode != OpCodes.Nop).ToList();
                if (body.Count != 5 || body[0].opcode != OpCodes.Ldarg_0 || !body[1].LoadsField(_packageField) ||
                    body[2].opcode != OpCodes.Ldarg_1 || !body[3].Calls(_writes[i]) || body[4].opcode != OpCodes.Ret)
                    throw new InvalidOperationException("Capture callback changed.");
            }
        }

        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var original = instructions.ToList(); _rewritten = false;
            try
            {
                // On a later Serialize patch Harmony rebuilds the whole chain. Leave
                // one original body for foreign transpilers, including first-match-only
                // edits; a duplicated fallback must not hide their work.
                PatchInfo current = PatchManager.GetPatchInfo(_serialize);
                if (current != null && (current.prefixes.Length != 0 || current.postfixes.Length != 0 ||
                    current.finalizers.Length != 0 || current.ilmanipulators.Length != 0 ||
                    current.transpilers.Any(p => p.owner != Owner || p.PatchMethod != Rewrite))) return original;
                HashSet<int> removed = Validate(original);
                if (generator == null) throw new InvalidOperationException("No IL generator.");
                var optimized = Clone(original, generator);
                for (int i = 0; i < optimized.Count; i++)
                {
                    if (removed.Contains(i)) { optimized[i].opcode = OpCodes.Nop; optimized[i].operand = null; }
                    else if (original[i].LoadsField(_packageField)) { optimized[i].opcode = OpCodes.Ldarg_1; optimized[i].operand = null; }
                    else if (original[i].operand is MethodInfo called && called.IsGenericMethod && called.GetGenericMethodDefinition() == _writeDefinition)
                        optimized[i].operand = TypedWrite.MakeGenericMethod(called.GetGenericArguments());
                }
                Label fallback = generator.DefineLabel();
                var untouched = Clone(original, generator); untouched[0].labels.Add(fallback);
                var result = new List<CodeInstruction> { new CodeInstruction(OpCodes.Call, Gate), new CodeInstruction(OpCodes.Brfalse, fallback) };
                result.AddRange(optimized); result.AddRange(untouched);
                _rewritten = true;
                return result;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("Serialize allocation contract changed; original/current body retained: " + ex.Message);
                return original;
            }
        }

        // Every removed capture use must belong to a checked stack-balanced region.
        internal static HashSet<int> Validate(List<CodeInstruction> code)
        {
            if (code.Count < 5 || code.Any(c => c.blocks.Count != 0) || code[0].opcode != OpCodes.Newobj ||
                !Equals(code[0].operand, _closureConstructor) || code[1].opcode != OpCodes.Stloc_0 ||
                code[2].opcode != OpCodes.Ldloc_0 || code[3].opcode != OpCodes.Ldarg_1 ||
                code[4].opcode != OpCodes.Stfld || !Equals(code[4].operand, _packageField))
                throw new InvalidOperationException("Capture entry changed.");
            var removed = new HashSet<int> { 0, 1, 2, 3, 4 };
            var packageLoads = new HashSet<int>();
            var seen = new HashSet<Type>();
            for (int i = 5; i < code.Count; i++)
            {
                if (code[i].LoadsField(_packageField))
                {
                    if (code[i - 1].opcode != OpCodes.Ldloc_0) throw new InvalidOperationException("Capture load changed.");
                    removed.Add(i - 1); packageLoads.Add(i);
                }
                if (!(code[i].operand is MethodInfo method) || !method.IsGenericMethod || method.GetGenericMethodDefinition() != _writeDefinition) continue;
                Type value = method.GetGenericArguments()[0]; int kind = Array.IndexOf(ValueTypes, value);
                if (code[i].opcode != OpCodes.Call || kind < 0 || !seen.Add(value) || i < 3 || code[i - 3].opcode != OpCodes.Ldloc_0 ||
                    code[i - 2].opcode != OpCodes.Ldftn || !Equals(code[i - 2].operand, _callbacks[kind]) ||
                    code[i - 1].opcode != OpCodes.Newobj || !(code[i - 1].operand is ConstructorInfo ctor) ||
                    ctor.DeclaringType != typeof(Action<>).MakeGenericType(value) ||
                    !ctor.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(object), typeof(IntPtr) }))
                    throw new InvalidOperationException("Writer callback construction changed.");
                removed.Add(i - 3); removed.Add(i - 2); removed.Add(i - 1);
            }
            if (seen.Count != ValueTypes.Length || packageLoads.Count != 12 || code.Last().opcode != OpCodes.Ret)
                throw new InvalidOperationException("Serialize capture count changed.");
            for (int i = 0; i < code.Count; i++)
            {
                if (i > 0 && removed.Contains(i) && !packageLoads.Contains(i + 1) && code[i].labels.Count != 0)
                    throw new InvalidOperationException("Branch enters capture construction.");
                if (!removed.Contains(i) && !packageLoads.Contains(i) &&
                    (UsesCaptureLocal(code[i]) ||
                     Equals(code[i].operand, _packageField) || code[i].operand is MethodBase m && m.DeclaringType == _closureConstructor.DeclaringType))
                    throw new InvalidOperationException("Unknown capture use.");
            }
            return removed;
        }

        private static bool UsesCaptureLocal(CodeInstruction instruction)
        {
            if (instruction.opcode == OpCodes.Ldloc_0 || instruction.opcode == OpCodes.Stloc_0) return true;
            string name = instruction.opcode.Name;
            if (name == null || !(name.StartsWith("ldloc", StringComparison.Ordinal) || name.StartsWith("stloc", StringComparison.Ordinal))) return false;
            if (instruction.operand is LocalBuilder builder) return builder.LocalIndex == 0;
            if (instruction.operand is LocalVariableInfo local) return local.LocalIndex == 0;
            return instruction.operand != null && Convert.ToInt32(instruction.operand) == 0;
        }
        private static List<CodeInstruction> Clone(List<CodeInstruction> source, ILGenerator generator)
        {
            var labels = source.SelectMany(c => c.labels).Distinct().ToDictionary(l => l, l => generator.DefineLabel());
            var result = new List<CodeInstruction>(source.Count);
            foreach (CodeInstruction c in source)
            {
                var copy = new CodeInstruction(c); copy.labels = c.labels.Select(l => labels[l]).ToList();
                if (c.operand is Label label) copy.operand = labels[label];
                else if (c.operand is Label[] targets) copy.operand = targets.Select(l => labels[l]).ToArray();
                // Duplicating a body can extend branch ranges; never preserve short jumps.
                if (copy.opcode.OperandType == OperandType.ShortInlineBrTarget)
                    copy.opcode = (OpCode)typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
                        .Single(f => f.FieldType == typeof(OpCode) && ((OpCode)f.GetValue(null)).Name == copy.opcode.Name.Substring(0, copy.opcode.Name.Length - 2)).GetValue(null);
                result.Add(copy);
            }
            return result;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using UnityEngine;

namespace SkadiNet
{
    // Only existing-key equality changes. Search, insertion, storage and the bool
    // result remain in the game's body, including retention of old NaN/zero bits.
    internal static class ValueComparisonOptimization
    {
        private const string Owner = Plugin.PluginGuid + ".value-comparison";
        private static readonly Type[] Types = { typeof(float), typeof(Vector3), typeof(Quaternion), typeof(int), typeof(long) };
        private static readonly string[] Helpers = { nameof(EqualFloat), nameof(EqualVector), nameof(EqualQuaternion), nameof(EqualInt), nameof(EqualLong) };
        // Relevant normalized methods only; no assembly version, MVID or DLL hash.
        // Valheim 1.0.21 client/server, original Unity and Unity Mono Equals bodies.
        private static readonly string[,] Contracts =
        {
            { "08ADEE71EC60556319E60CD199B6298D8293C303B29BD2536A01029B39FCDB71", "34F1D388FAF97EC80AAFAD26CA8CD3DE25AB7B7580E4B7EDF2D8811EB6BA85FF", "5DFA326B387C859ADC6FD6F88FD46770386880A304007C51B104C1752FB06B0A" },
            { "B6BD9AEEEF5967E7622EFD7EDC30059C82F0BF62152C654F0A8B1C5555C5819D", "99AC1A0203B773519F978CD39075D0AC3100C41FB9B7676C88B0265CC58FD321", "AE7F2CE2125E013F48D99826E5B6765C943E79559DF9A3283C916DAD0DBDCBC1" },
            { "346582D1507D88E682EEDDF05A48DEF5BD6B540B1D3A0B10E5A1FFD2A2E3F0C7", "31EA2132576D64E2BA96335BF734B5546372AC435A2E0D50E8C5D976294EF2D8", "B9156E8D096A9F8CE0B22EC766A8E7DBA15F08A3C51BE31DF82BDC745417FBF5" },
            { "205F34DD54E7C4F6A1E9E7F20DAA75C3DB3BB4FF648FF82522D84FAB06D376FE", "D91C86E2E8FB2668A77888B3491887472339E0968A76E7999A9AEF9051F74732", "4B7CA9D9293DA8EE769683C8B755C781E311A5564CCF5C22FACBBAD91AFFDDD2" },
            { "9ADD3672728A1F2D5A920535533A9B87444020F055180F10E60F5FA55EBD545E", "72436DD4275B475EE12010ED6066C9AB07E07894E21D25CACD393261108D0C43", "BE5A1D13E70DA42C474C058CCC3F9783F483F9571D5275CEEA43FF1A35451458" }
        };
        private static readonly MethodInfo Rewrite = AccessTools.DeclaredMethod(typeof(ValueComparisonOptimization), nameof(Transpile));
        private static readonly MethodInfo ObjectEquals = typeof(object).GetMethod(nameof(Equals), new[] { typeof(object) });
        private static readonly Dictionary<MethodBase, int> Targets = new Dictionary<MethodBase, int>();
        private static Harmony _harmony;
        private static bool _enabled;

        private delegate bool BoxedEquals<T>(ref T left, object right);
        private static class Comparison<T>
        {
            internal static PatchInfo ObjectHooks, TypedHooks;
            internal static BoxedEquals<T> Boxed;
        }

        internal static void Install()
        {
            if (_harmony != null) return;
            try
            {
                // Retained records let the hot path notice late Equals hooks with
                // array length reads only. Never enumerate the registry per value.
                if (CandidateCacheContract.Fingerprint(AccessTools.DeclaredMethod(typeof(PatchManager), "ToPatchInfo")) !=
                    "32D9B3EC206625D852211C32ADFB5FCEFCA4B984E981D11AD0A71E788BD18D73")
                    throw new InvalidOperationException("Harmony retained patch-record contract changed.");
                Type dictionary = ReflectionCache.ZPackageType?.Assembly.GetType("BinarySearchDictionary`2") ??
                                  AccessTools.TypeByName("BinarySearchDictionary`2");
                if (dictionary == null || !dictionary.IsGenericTypeDefinition || dictionary.GetGenericArguments().Length != 2)
                    throw new InvalidOperationException("Dictionary type unavailable.");
                if (!dictionary.GetMethods(AccessTools.allDeclared).Any(method => method.Name == "SetValue"))
                {
                    Plugin.Log?.LogInfo("Using game ZDO value comparisons; the legacy dictionary SetValue method is absent.");
                    return;
                }
                _harmony = new Harmony(Owner);
                for (int i = 0; i < Types.Length; i++)
                {
                    MethodInfo target = null;
                    try
                    {
                        Type value = Types[i], closed = dictionary.MakeGenericType(typeof(int), value);
                        target = AccessTools.DeclaredMethod(closed, "SetValue", new[] { typeof(int), value });
                        MethodInfo boxed = value.GetMethod(nameof(Equals), new[] { typeof(object) });
                        MethodInfo typed = value.GetMethod(nameof(Equals), new[] { value });
                        MethodInfo[] methods = { target, boxed, typed };
                        for (int k = 0; k < methods.Length; k++)
                            if (methods[k] == null || !methods[k].IsPublic || methods[k].IsStatic || methods[k].ReturnType != typeof(bool) ||
                                CandidateCacheContract.Fingerprint(methods[k]) != Contracts[i, k])
                                throw new InvalidOperationException("SetValue/Equals method contract changed.");
                        Validate(PatchProcessor.GetOriginalInstructions(target), value);
                        AccessTools.DeclaredMethod(typeof(ValueComparisonOptimization), nameof(InitializeComparison))
                            .MakeGenericMethod(value).Invoke(null, new object[] { boxed, typed });
                        Targets[target] = i;
                        _harmony.Patch(target, transpiler: new HarmonyMethod(Rewrite) { priority = Priority.Last });
                    }
                    catch (Exception ex)
                    {
                        if (target != null && Targets.ContainsKey(target))
                        {
                            _harmony.Unpatch(target, Rewrite); Targets.Remove(target);
                        }
                        Plugin.Log?.LogWarning("Skipped " + Types[i].Name + " value comparison optimization: " + ex.Message);
                    }
                }
                _enabled = Targets.Count != 0;
                if (_enabled) Plugin.Log?.LogInfo("Installed allocation-reduced value comparisons for " + Targets.Count + " dictionary types.");
            }
            catch (Exception ex)
            {
                Shutdown();
                Plugin.Log?.LogWarning("Skipped value comparison optimization; original dictionaries remain active: " + ex.Message);
            }
        }

        internal static void Shutdown()
        {
            _enabled = false;
            try { _harmony?.UnpatchSelf(); _harmony = null; Targets.Clear(); }
            catch (Exception ex) { Plugin.Log?.LogWarning("Value comparison optimization is inactive; cleanup failed: " + ex.Message); }
        }

        private static void InitializeComparison<T>(MethodInfo boxed, MethodInfo typed)
        {
            Comparison<T>.ObjectHooks = PatchManager.ToPatchInfo(boxed);
            Comparison<T>.TypedHooks = PatchManager.ToPatchInfo(typed);
            // An indirect call keeps a late object.Equals detour observable; an
            // ordinary call could already have been inlined before it was patched.
            Comparison<T>.Boxed = (BoxedEquals<T>)Delegate.CreateDelegate(typeof(BoxedEquals<T>), boxed);
        }

        private static bool Empty(PatchInfo state) => state != null && state.prefixes.Length == 0 && state.postfixes.Length == 0 &&
            state.transpilers.Length == 0 && state.finalizers.Length == 0 && state.ilmanipulators.Length == 0;

        private static bool CanOptimize<T>() => _enabled && ModConfig.Enabled?.Value == true &&
            Empty(Comparison<T>.ObjectHooks) && Empty(Comparison<T>.TypedHooks);

        private static bool EqualFloat(ref float left, float right) => CanOptimize<float>() ? left.Equals(right) : Comparison<float>.Boxed(ref left, right);
        private static bool EqualVector(ref Vector3 left, Vector3 right) => CanOptimize<Vector3>() ? left.Equals(right) : Comparison<Vector3>.Boxed(ref left, right);
        private static bool EqualQuaternion(ref Quaternion left, Quaternion right) => CanOptimize<Quaternion>() ? left.Equals(right) : Comparison<Quaternion>.Boxed(ref left, right);
        private static bool EqualInt(ref int left, int right) => CanOptimize<int>() ? left.Equals(right) : Comparison<int>.Boxed(ref left, right);
        private static bool EqualLong(ref long left, long right) => CanOptimize<long>() ? left.Equals(right) : Comparison<long>.Boxed(ref left, right);

        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var original = instructions.ToList();
            try
            {
                if (!Targets.TryGetValue(__originalMethod, out int kind)) return original;
                PatchInfo state = PatchManager.GetPatchInfo(__originalMethod);
                // Prefix/postfix/finalizer hooks still wrap the original method.
                // Other body writers receive a single untouched boxed comparison,
                // whether registered before or after us, in either priority order.
                if (state != null && (state.ilmanipulators.Length != 0 ||
                    state.transpilers.Any(p => p.owner != Owner || p.PatchMethod != Rewrite))) return original;
                int at = Validate(original, Types[kind]);
                var result = original.Select(c => new CodeInstruction(c)).ToList();
                result[at].opcode = OpCodes.Nop; result[at].operand = null;
                result[at + 1].opcode = OpCodes.Nop; result[at + 1].operand = null;
                result[at + 2].opcode = OpCodes.Call;
                result[at + 2].operand = AccessTools.DeclaredMethod(typeof(ValueComparisonOptimization), Helpers[kind]);
                return result;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("Value comparison body changed; retained original/current body: " + ex.Message);
                return original;
            }
        }

        internal static int Validate(List<CodeInstruction> code, Type value)
        {
            if (!Types.Contains(value) || code.Any(c => c.blocks.Count != 0))
                throw new InvalidOperationException("Unsupported value or exception region.");
            int[] sites = Enumerable.Range(0, Math.Max(0, code.Count - 2)).Where(i => code[i].opcode == OpCodes.Box &&
                Equals(code[i].operand, value) && code[i + 1].opcode == OpCodes.Constrained && Equals(code[i + 1].operand, value) &&
                code[i + 2].opcode == OpCodes.Callvirt && Equals(code[i + 2].operand, ObjectEquals)).ToArray();
            if (sites.Length != 1) throw new InvalidOperationException("Expected exactly one boxed equality site.");
            int at = sites[0];
            if (at < 4 || at + 5 >= code.Count || code[at - 1].opcode != OpCodes.Ldarg_2 ||
                code[at - 2].opcode != OpCodes.Ldelema || !Equals(code[at - 2].operand, value) ||
                code[at - 3].opcode != OpCodes.Readonly ||
                (code[at + 3].opcode != OpCodes.Brfalse && code[at + 3].opcode != OpCodes.Brfalse_S) ||
                code[at + 4].opcode != OpCodes.Ldc_I4_0 || code[at + 5].opcode != OpCodes.Ret ||
                Enumerable.Range(at - 2, 5).Any(i => code[i].labels.Count != 0))
                throw new InvalidOperationException("Equality stack, branch or label contract changed.");
            return at;
        }
    }
}

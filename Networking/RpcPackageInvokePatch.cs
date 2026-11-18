using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace SkadiNet
{
    [HarmonyPatch]
    internal static class RpcPackageInvokePatch
    {
        private sealed class Verdict
        {
            internal readonly bool Eligible;
            internal Verdict(bool eligible) { Eligible = eligible; }
        }

        // Key the verdict by the actual delegate, not its wrapper. Replacing m_action
        // immediately uses the new handler, and neither a peer nor a handler is retained.
        private static readonly ConditionalWeakTable<Delegate, Verdict> Verdicts = new ConditionalWeakTable<Delegate, Verdict>();
        private static readonly ConditionalWeakTable<Delegate, Verdict>.CreateValueCallback Classifier = Classify;
        private static readonly MethodInfo DynamicInvoke = typeof(Delegate).GetMethod(nameof(Delegate.DynamicInvoke), new[] { typeof(object[]) });
        private static Type _wrapperType, _rpcType, _packageType, _actionType;
        private static FieldInfo _actionField;
        private static MethodInfo _target, _deserialize;
        private static Action<Delegate, object, object> _invoke;

        private static MethodBase TargetMethod() => _target;

        private static bool Prepare()
        {
            try
            {
                Type rpc = ReflectionCache.ZRpcType, package = ReflectionCache.ZPackageType;
                Type definition = rpc?.GetNestedType("RpcMethod`1", BindingFlags.NonPublic | BindingFlags.Public);
                if (package == null || definition == null || !definition.IsGenericTypeDefinition) return false;
                Type wrapper = definition.MakeGenericType(package);
                Type action = typeof(Action<,>).MakeGenericType(rpc, package);
                FieldInfo field = AccessTools.DeclaredField(wrapper, "m_action");
                MethodInfo target = AccessTools.DeclaredMethod(wrapper, "Invoke", new[] { rpc, package });
                MethodInfo deserialize = AccessTools.DeclaredMethod(rpc, "Deserialize", new[] { rpc, typeof(ParameterInfo[]), package });
                if (field == null || field.IsStatic || field.FieldType != action ||
                    target == null || target.IsStatic || target.ReturnType != typeof(void) ||
                    deserialize == null || !deserialize.IsStatic || deserialize.ReturnType != typeof(object[])) return false;

                ParameterExpression callback = Expression.Parameter(typeof(Delegate), "callback");
                ParameterExpression connection = Expression.Parameter(typeof(object), "rpc");
                ParameterExpression payload = Expression.Parameter(typeof(object), "package");
                var invoke = Expression.Lambda<Action<Delegate, object, object>>(
                    Expression.Invoke(Expression.Convert(callback, action),
                        Expression.Convert(connection, rpc), Expression.Convert(payload, package)),
                    callback, connection, payload).Compile();

                _rpcType = rpc;
                _packageType = package;
                _wrapperType = wrapper;
                _actionType = action;
                _actionField = field;
                _target = target;
                _deserialize = deserialize;
                _invoke = invoke;
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"RPC invoke optimization unavailable; original dispatch remains active: {ex.Message}");
                return false;
            }
        }

        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var source = new List<CodeInstruction>(instructions);
            if (!HasExpectedBody(source))
            {
                Plugin.Log?.LogWarning("RPC invoke call contract changed; original/current dispatch remains active.");
                return source;
            }

            var output = new List<CodeInstruction>(source.Count + 1);
            foreach (CodeInstruction original in source)
            {
                if (original.Calls(DynamicInvoke))
                {
                    // Keep GetParameters and Deserialize, including their patches and errors.
                    // The original stack already holds the current delegate and object[].
                    output.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    output.Add(new CodeInstruction(OpCodes.Call,
                        AccessTools.DeclaredMethod(typeof(RpcPackageInvokePatch), nameof(Invoke))));
                }
                else output.Add(new CodeInstruction(original));
            }
            return output;
        }

        private static bool HasExpectedBody(List<CodeInstruction> source)
        {
            // Match the complete, straight-line delegate invocation. An earlier transpiler
            // that changes its data flow retains its own code; do not partially rewrite it.
            if (_invoke == null || source.Any(c => c.blocks.Count != 0 || c.labels.Count != 0)) return false;
            CodeInstruction[] code = source.Where(c => c.opcode != OpCodes.Nop).ToArray();
            return code.Length == 12 &&
                code[0].opcode == OpCodes.Ldarg_0 && code[1].LoadsField(_actionField) &&
                code[2].opcode == OpCodes.Ldarg_1 && code[3].opcode == OpCodes.Ldarg_0 && code[4].LoadsField(_actionField) &&
                code[5].Calls(AccessTools.PropertyGetter(typeof(Delegate), nameof(Delegate.Method))) &&
                code[6].Calls(AccessTools.DeclaredMethod(typeof(MethodBase), nameof(MethodBase.GetParameters), Type.EmptyTypes)) &&
                code[7].opcode == OpCodes.Ldarg_2 && code[8].Calls(_deserialize) &&
                code[9].opcode == OpCodes.Callvirt && code[9].Calls(DynamicInvoke) &&
                code[10].opcode == OpCodes.Pop && code[11].opcode == OpCodes.Ret;
        }

        internal static object Invoke(Delegate action, object[] arguments, object wrapper)
        {
            // Reference-type generic methods can share code under Mono. Never cast a
            // different RpcMethod<T> to the patched closed type, including on fallback.
            if (ModConfig.Enabled?.Value != true ||
                _invoke == null || wrapper?.GetType() != _wrapperType || action == null ||
                action.GetType() != _actionType || arguments == null || arguments.Length != 2 ||
                (arguments[0] != null && !_rpcType.IsInstanceOfType(arguments[0])) ||
                (arguments[1] != null && !_packageType.IsInstanceOfType(arguments[1])) ||
                !Verdicts.GetValue(action, Classifier).Eligible)
                return action.DynamicInvoke(arguments);

            // Deserialize ran before entering this helper. Wrap only handler exceptions,
            // just as DynamicInvoke does; malformed packet errors keep their original type.
            try { _invoke(action, arguments[0], arguments[1]); }
            catch (Exception ex) { throw new TargetInvocationException(ex); }
            return null;
        }

        private static Verdict Classify(Delegate action)
        {
            try
            {
                MethodInfo method = action.Method;
                ParameterInfo[] parameters = method.GetParameters();
                return new Verdict(action.GetInvocationList().Length == 1 &&
                    !method.ContainsGenericParameters && method.ReturnType == typeof(void) &&
                    parameters.Length == 2 && parameters[0].ParameterType == _rpcType && parameters[1].ParameterType == _packageType &&
                    (method.IsStatic ? action.Target == null : action.Target != null));
            }
            catch { return new Verdict(false); }
        }
    }
}

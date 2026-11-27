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
    /// <summary>Marks each successfully received persistent server ZDO for the next applicable save.</summary>
    internal static class ReceivedSaveDirtyPatch
    {
        private const string Owner = Plugin.PluginGuid + ".received-save-dirty";
        private static readonly MethodInfo Rewrite = AccessTools.DeclaredMethod(typeof(ReceivedSaveDirtyPatch), nameof(Transpile));
        private static readonly MethodInfo Mark = AccessTools.DeclaredMethod(typeof(ReceivedSaveDirtyPatch), nameof(AfterDeserialize));
        private static readonly MethodInfo StutterPrefix = AccessTools.DeclaredMethod(typeof(ClientStutterGuardZdoDataPatch), "Prefix", new[] { typeof(object[]) });
        private static Harmony _harmony;
        private static MethodInfo _receive, _deserialize, _getPrefab, _addIfPortal;
        private static PatchInfo _state;
        private static Patch _ownPatch;
        private static ReviewedZdoHooks _wrappers;
        private static Action<object, object> _mark;
        private static bool _enabled, _installed, _rewritten;

        // Shared by the 1.0.21 and 1.0.30 Windows client and dedicated server.
        // Fingerprints normalize tokens/offsets/MVID/version.
        private static readonly string[] Names = {
            "ZDOMan:RPC_ZDOData", "ZDOMan:SetDirtySector", "ZDOMan:SetDirtyPortals", "ZDOMan:SetDirtyChunks",
            "ZDOMan:get_DirtyChunks", "ZDOMan:set_DirtyPortalObjects", "ZDO:get_Persistent", "ZDO:GetPrefab",
            "ZNet:get_instance", "ZNet:IsServer", "Game:get_instance", "Game:get_PortalPrefabHash"
        };
        private static readonly string[] Expected = {
            "ACEC697B7FF8027BBBFDBFC64AE4819F64A66AF5B75AFA8610320AC345F4D551",
            "32AB9412DD8538ABA15440303DA9F415A781F13F662879CDE713FD08E4A1AC2E",
            "61FEFFFC881479F3A1D4062CEDD5189C3F9A6DA93417A7F400FF319F76F13A88",
            "F141AFBD45F96540A9B3E5C15448768D5E07295FEF6CC49EC0384012F4400085",
            "5A39D5C95B55568DF7A594AA6B5FDD44AA20CD3DF7D396C62B768E4917332334",
            "F34EA5A8F5526B3F512A7CB1EA0FE63BE9A1F5D2EA4509E313DB2BA2DA78A434",
            "B0E84E2ABD5C1E00EB70C090B57A3C622EABABD30AED05EC1F45195C6E3BC3B2",
            "5617B34E3B3108F67E9ADD5584774D8AE914E99258D4315764A9739BFBE5D64C",
            "0E59968ECCE834FDAA08BB0F4E4A05ED2A314F08A3B5771E81E1301712F24053",
            "7C3D4DF7A1D5C89F774C737BDA0A5556B5DE07C984A60B8E997022F073A1EE6E",
            "5E44D03F0FA8F1EDB605525985F50DCB41F3ABD85BA4B7C96F75D91A0FEDBFA7",
            "C37AFDED0E60459D2582C8F5003934B5C5856615CEF20831D2C9E7DEA7266FD4"
        };

        internal static void Install()
        {
            if (_installed) return;
            try
            {
                Resolve();
                _state = PatchManager.ToPatchInfo(_receive);
                _wrappers = new ReviewedZdoHooks(ReviewReceiveHooks);
                if (!CompatibleHooks()) throw new InvalidOperationException("Receive handler has an unrecognized hook.");
                _rewritten = false;
                _harmony = new Harmony(Owner);
                _harmony.Patch(_receive, transpiler: new HarmonyMethod(Rewrite) { priority = Priority.Last });
                if (!_rewritten) throw new InvalidOperationException("Successful per-object receive boundary was not recognized.");
                _ownPatch = _state.transpilers.Single(p => p.owner == Owner && p.PatchMethod == Rewrite);
                _installed = true; _enabled = true;
                Plugin.Log?.LogInfo("Installed server receive save marking for persistent ZDOs and portals.");
            }
            catch (Exception ex)
            {
                Shutdown();
                Plugin.Log?.LogWarning("Skipped received ZDO save marking; original receiving and saving remain active: " + ex.Message);
            }
        }

        internal static void Shutdown()
        {
            _enabled = false; _installed = false;
            try { _harmony?.UnpatchSelf(); _harmony = null; }
            catch (Exception ex) { Plugin.Log?.LogWarning("Received ZDO save marking is inactive; cleanup failed: " + ex.Message); }
            _state = null; _ownPatch = null; _mark = null; _wrappers = null;
        }

        private static bool ReviewReceiveHooks(Patch[] prefixes, Patch[] postfixes, Patch[] finalizers)
        {
            if (postfixes.Length != 0) return false;
            foreach (string owner in prefixes.Concat(finalizers).Select(p => p.owner).Distinct())
            {
                Patch prefix = prefixes.SingleOrDefault(p => p.owner == owner);
                Patch finalizer = finalizers.SingleOrDefault(p => p.owner == owner);
                if (owner == Plugin.PluginGuid)
                {
                    if (prefix?.PatchMethod != StutterPrefix || finalizer != null) return false;
                    continue;
                }
                Type type = prefix?.PatchMethod.DeclaringType;
                if (type == null || type != finalizer?.PatchMethod.DeclaringType) return false;
                if (owner == "sighsorry.CraftFrom")
                {
                    if (!ReviewedZdoHooks.Matches(prefix, "BeginReplication", "8EA9957C7F6867E3E4B774267E62DC9AEDAD8B8C33132120CBE02A8FFEBE99ED", "__state") ||
                        !ReviewedZdoHooks.Matches(finalizer, "EndReplication", "8003211729FC3B4D77489461429ACAB9017ED2ED3E328ED89F37EE4D64A23903", "__exception", "__state") ||
                        !ReviewedZdoHooks.ThreadLocal(type, "receivingData"))
                        return false;
                }
                else if (owner == "sighsorry.PortalRules")
                {
                    Type catalog = type.Assembly.GetType("PortalRules.PublicPortalCatalog");
                    Type rpc = prefix.PatchMethod.GetParameters()[0].ParameterType;
                    if (!ReviewedZdoHooks.Matches(prefix, "Prefix", "FB539A78F8B1AB2EF4EDBD47836E9BB077B06EC153CE1D20FAB877CF829F3F58", "rpc", "__state") ||
                        !ReviewedZdoHooks.Matches(finalizer, "Finalizer", "589756E5B48C5D50872E173E8FA1C7BD0151DBFB479B8649790256751AC83ED0", "__exception", "__state") ||
                        !ReviewedZdoHooks.ThreadLocal(catalog, "_activePortalSync") ||
                        !ReviewedZdoHooks.Helper(catalog, "BeginPortalSync", "5E48154358F200BD42FD763338C04AE2C7393261B63160C80AA25B9361C4B368", rpc) ||
                        !ReviewedZdoHooks.Helper(type.Assembly.GetType("PortalRules.PublicPortalData"), "FindPeer", "BC5204816ADE92CB1CD3F4DCC87188099F74B9E5C51F4A5AF37B325F3EA4CA70", _receive.DeclaringType.Assembly.GetType("ZNet"), rpc) ||
                        !ReviewedZdoHooks.Helper(catalog, "RestorePortalSync", "12BEA420608FB755C82AA07310CD0C9352BF95964918F6B61436F0951AF443B0", finalizer.PatchMethod.GetParameters()[1].ParameterType) ||
                        !ReviewedZdoHooks.Helper(catalog, "RefreshAndBroadcast", "8479F22BD6B49767F34A58FF36116B81C6FF039823A80CD3A835992BFF9C3C65"))
                        return false;
                }
                else return false;
            }
            return true;
        }

        private static bool CompatibleHooks() => _state != null && _wrappers.Allows(_state) &&
            (_ownPatch == null ? _state.transpilers.Length == 0 :
                _state.transpilers.Length == 1 && ReferenceEquals(_state.transpilers[0], _ownPatch));

        internal static bool CanMark() => _enabled && ModConfig.Enabled?.Value == true && CompatibleHooks();

        private static void AfterDeserialize(object manager, object zdo)
        {
            if (!CanMark()) return;
            try { _mark(manager, zdo); }
            catch (Exception ex)
            {
                // An unavailable/changed integration must not break ordinary packet handling.
                _enabled = false;
                Plugin.Log?.LogWarning("Disabled received ZDO save marking after an API failure: " + ex.Message);
            }
        }

        private static void Resolve()
        {
            Type manager = ReflectionCache.ZDOManType, zdo = ReflectionCache.ZDOType;
            if (manager == null || zdo == null) throw new InvalidOperationException("Game types unavailable.");
            Assembly gameAssembly = manager.Assembly;
            var methods = new MethodInfo[Names.Length];
            for (int i = 0; i < Names.Length; i++)
            {
                string[] name = Names[i].Split(':');
                MethodInfo method = AccessTools.DeclaredMethod(gameAssembly.GetType(name[0]), name[1]);
                if (method == null || CandidateCacheContract.Fingerprint(method) != Expected[i])
                    throw new InvalidOperationException("Unrecognized received-save contract: " + Names[i]);
                methods[i] = method;
            }
            _receive = methods[0];
            _deserialize = AccessTools.DeclaredMethod(zdo, "Deserialize", new[] { ReflectionCache.ZPackageType });
            _getPrefab = methods[7];
            _addIfPortal = AccessTools.DeclaredMethod(manager, "AddIfPortal", new[] { zdo, typeof(int) });
            if (_deserialize == null || _deserialize.IsStatic || _deserialize.ReturnType != typeof(void) || _addIfPortal == null)
                throw new InvalidOperationException("Receive call signatures changed.");
            // All emitted operations use public game APIs. Nonpublic receive/dirty
            // helpers are inspected only; no private game member is directly accessed.
            foreach (int index in new[] { 1, 2, 6, 7, 8, 9, 10, 11 })
                if (!methods[index].IsPublic) throw new InvalidOperationException("Required game API is not public: " + Names[index]);
            ParameterExpression managerArg = Expression.Parameter(typeof(object), "manager");
            ParameterExpression zdoArg = Expression.Parameter(typeof(object), "zdo");
            UnaryExpression typedManager = Expression.Convert(managerArg, manager), typedZdo = Expression.Convert(zdoArg, zdo);
            ParameterExpression net = Expression.Variable(methods[8].ReturnType, "net");
            ParameterExpression game = Expression.Variable(methods[10].ReturnType, "game");
            ParameterExpression portals = Expression.Variable(typeof(List<int>), "portals");
            if (methods[11].ReturnType != portals.Type) throw new InvalidOperationException("Portal prefab registry changed.");
            Expression markPortal = Expression.Block(new[] { game, portals },
                Expression.Assign(game, Expression.Call(methods[10])),
                Expression.IfThen(Expression.ReferenceNotEqual(game, Expression.Constant(null, game.Type)),
                    Expression.Block(Expression.Assign(portals, Expression.Call(game, methods[11])),
                        Expression.IfThen(Expression.AndAlso(Expression.ReferenceNotEqual(portals, Expression.Constant(null, portals.Type)),
                                Expression.Call(portals, typeof(List<int>).GetMethod("Contains"), Expression.Call(typedZdo, _getPrefab))),
                            Expression.Call(typedManager, methods[2])))));
            _mark = Expression.Lambda<Action<object, object>>(
                Expression.Block(new[] { net }, Expression.Assign(net, Expression.Call(methods[8])),
                    Expression.IfThen(Expression.AndAlso(Expression.ReferenceNotEqual(net, Expression.Constant(null, net.Type)),
                            Expression.AndAlso(Expression.Call(net, methods[9]), Expression.Call(typedZdo, methods[6]))),
                        Expression.Block(Expression.Call(typedManager, methods[1], typedZdo), markPortal))), managerArg, zdoArg).Compile();
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            _rewritten = false;
            int index = code.FindIndex(c => c.Calls(_deserialize));
            // Only the reviewed successful Deserialize -> AddIfPortal sequence qualifies.
            // Keep the original labels on the following instruction: jumps to it must
            // not run our marker without completing Deserialize.
            if (index < 2 || index + 5 >= code.Count || code.Count(c => c.Calls(_deserialize)) != 1 ||
                !code[index - 2].IsLdloc() || !code[index - 1].IsLdloc() ||
                code[index + 1].opcode != OpCodes.Ldarg_0 || !SameLoad(code[index - 2], code[index + 2]) ||
                !SameLoad(code[index - 2], code[index + 3]) || !code[index + 4].Calls(_getPrefab) ||
                !code[index + 5].Calls(_addIfPortal) ||
                code.Skip(index - 2).Take(8).Any(c => c.blocks.Count != 0)) return code;
            code.InsertRange(index + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(code[index - 2].opcode, code[index - 2].operand), new CodeInstruction(OpCodes.Call, Mark) });
            _rewritten = true;
            return code;
        }

        private static bool SameLoad(CodeInstruction a, CodeInstruction b) =>
            a.opcode == b.opcode && Equals(a.operand, b.operand);
    }
}

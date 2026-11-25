using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace SkadiNet
{
    internal static class DungeonLayerFilter
    {
        private const string DungeonSplitterGuid = "dungeon_splitter";
        private const double TeleportFloorWaitSeconds = 8d;
        private static readonly int LocationProxyHash = StableHash("LocationProxy");
        private static readonly DungeonSnowAreas SnowAreas = new DungeonSnowAreas();
        private static HashSet<int> _alwaysLoad = new HashSet<int>();
        private static HashSet<int> _alwaysSend = new HashSet<int>();
        private static HashSet<int> _customAlwaysSend = new HashSet<int>();

        private static MethodInfo _playerIsTeleportingMethod;
        private static FieldInfo _playerTeleportFromPositionField;
        private static FieldInfo _playerTeleportTargetPositionField;
        private static FieldInfo _playerDistantTeleportField;
        private static MethodInfo _zoneSystemInstanceGetter;
        private static MethodInfo _zoneSystemFindFloorMethod;

        private static bool _serverPatchReady;
        private static bool _clientPatchReady;
        private static bool _areaReadyPatchReady;
        private static bool _ownershipPatchReady;
        private static bool _prefabPatchReady;
        private static bool _prefabPoliciesReady;
        private static bool _dungeonSplitterInstalled;
        private static bool _active;

        private static bool _hasClientLayer;
        private static bool _clientDungeon;
        private static bool _previousDungeon;
        private static double _previousLayerUntil;
        private static bool _floorWaitTracking;
        private static object _floorWaitPlayer;
        private static Vector3 _floorWaitTarget;
        private static double _floorWaitUntil;
        [ThreadStatic] private static bool _ownershipCheckActive;
        [ThreadStatic] private static List<object> _priorityObjects;
        [ThreadStatic] private static List<object> _remainingObjects;

        internal static void Initialize()
        {
            _serverPatchReady = false;
            _clientPatchReady = false;
            _areaReadyPatchReady = false;
            _ownershipPatchReady = false;
            _prefabPatchReady = false;
            _prefabPoliciesReady = false;
            _active = false;
            ResetClientLayerState();

            _playerIsTeleportingMethod = AccessTools.Method(ReflectionCache.PlayerType, "IsTeleporting", Type.EmptyTypes);
            _playerTeleportFromPositionField = AccessTools.Field(ReflectionCache.PlayerType, "m_teleportFromPos");
            _playerTeleportTargetPositionField = AccessTools.Field(ReflectionCache.PlayerType, "m_teleportTargetPos");
            _playerDistantTeleportField = AccessTools.Field(ReflectionCache.PlayerType, "m_distantTeleport");
            _zoneSystemInstanceGetter = AccessTools.PropertyGetter(ReflectionCache.ZoneSystemType, "instance");
            _zoneSystemFindFloorMethod = AccessTools.Method(
                ReflectionCache.ZoneSystemType,
                "FindFloor",
                new[] { typeof(Vector3), typeof(float).MakeByRefType() });

            _dungeonSplitterInstalled = Chainloader.PluginInfos.ContainsKey(DungeonSplitterGuid);
            _alwaysLoad = CreateBaseAlwaysLoad();
            _alwaysSend = CreateBaseAlwaysSend();
            RebuildCustomAlwaysSend();

            ModConfig.DungeonLayerFiltering.SettingChanged += OnLayerSettingChanged;
            ModConfig.Enabled.SettingChanged += OnLayerSettingChanged;
            ModConfig.DungeonLayerAlwaysSendPrefabs.SettingChanged += OnCustomPrefabsChanged;
        }

        internal static void Shutdown()
        {
            SnowAreas.Clear();
            _active = false;
            if (ModConfig.DungeonLayerFiltering != null)
                ModConfig.DungeonLayerFiltering.SettingChanged -= OnLayerSettingChanged;
            if (ModConfig.Enabled != null)
                ModConfig.Enabled.SettingChanged -= OnLayerSettingChanged;
            if (ModConfig.DungeonLayerAlwaysSendPrefabs != null)
                ModConfig.DungeonLayerAlwaysSendPrefabs.SettingChanged -= OnCustomPrefabsChanged;

            ResetClientLayerState();
        }

        internal static void LogStartupStatus()
        {
            if (!EffectiveConfig.DungeonLayerFilteringEnabled) return;

            if (_dungeonSplitterInstalled)
            {
                Plugin.Log.LogWarning("Dungeon layer filtering disabled because Dungeon Splitter is installed. Use only one layer filter.");
                return;
            }

            if (!PatchTargetsReady)
            {
                Plugin.Log.LogWarning("Dungeon layer filtering disabled because required Valheim methods, fields, or IL anchors did not match the dungeon-layer patch contract.");
                return;
            }

            Plugin.Log.LogInfo("Dungeon layer filtering is enabled; prefab policies will activate when the world scene is ready.");
        }

        internal static bool HasPatchableBody(MethodBase target, Type expectedDeclaringType, Type expectedReturnType)
        {
            if (!(target is MethodInfo method) || expectedDeclaringType == null || expectedReturnType == null ||
                method.DeclaringType != expectedDeclaringType || method.IsStatic || method.ReturnType != expectedReturnType)
                return false;

            try
            {
                return target.GetMethodBody() != null;
            }
            catch
            {
                return false;
            }
        }

        internal static void MarkServerPatch(bool ready)
        {
            _serverPatchReady = ready;
            RefreshActive();
        }

        internal static void MarkClientPatch(bool ready)
        {
            _clientPatchReady = ready;
            RefreshActive();
        }

        internal static void MarkAreaReadyPatch(bool ready)
        {
            _areaReadyPatchReady = ready;
            RefreshActive();
        }

        internal static void MarkOwnershipPatch(bool ready)
        {
            _ownershipPatchReady = ready;
            RefreshActive();
        }

        internal static void MarkPrefabPatch(bool ready)
        {
            _prefabPatchReady = ready;
            RefreshActive();
        }

        private static bool PatchTargetsReady =>
            _serverPatchReady && _clientPatchReady && _areaReadyPatchReady && _ownershipPatchReady && _prefabPatchReady;

        private static bool Active => _active;
        internal static bool CanNegotiate =>
            FeatureNegotiation.Ready &&
            !_dungeonSplitterInstalled &&
            PatchTargetsReady &&
            _prefabPoliciesReady;
        private static bool ClientSessionActive =>
            Active && (FeatureNegotiation.HasNegotiatedDungeonLayerPeer() || NetReflection.IsServer());

        internal static void RefreshPrefabPolicies()
        {
            SnowAreas.Clear();
            var alwaysLoad = CreateBaseAlwaysLoad();
            var alwaysSend = CreateBaseAlwaysSend();

            try
            {
                object scene = ReflectionCache.ZNetSceneInstanceField?.GetValue(null);
                var prefabs = scene == null ? null : ReflectionCache.ZNetSceneNamedPrefabsField?.GetValue(scene) as IDictionary;
                if (prefabs == null)
                {
                    _prefabPoliciesReady = false;
                    RefreshActive();
                    FeatureNegotiation.RefreshLocalCapabilities();
                    Plugin.Log?.LogWarning("Dungeon layer filtering is waiting for ZNetScene prefab data.");
                    return;
                }

                foreach (DictionaryEntry entry in prefabs)
                {
                    if (!(entry.Value is GameObject prefab)) continue;
                    int hash = entry.Key is int key ? key : StableHash(prefab.name);

                    try
                    {
                        if (ReflectionCache.TeleportType != null && prefab.GetComponentInChildren(ReflectionCache.TeleportType, true) != null)
                            alwaysLoad.Add(hash);
                        if (ReflectionCache.DungeonGeneratorType != null && prefab.GetComponentInChildren(ReflectionCache.DungeonGeneratorType, true) != null)
                            alwaysSend.Add(hash);
                    }
                    catch { }
                }

                _alwaysLoad = alwaysLoad;
                _alwaysSend = alwaysSend;
                _prefabPoliciesReady = true;
                RefreshActive();
                FeatureNegotiation.RefreshLocalCapabilities();
            }
            catch (Exception ex)
            {
                _prefabPoliciesReady = false;
                RefreshActive();
                FeatureNegotiation.RefreshLocalCapabilities();
                Plugin.Log?.LogWarning($"Dungeon layer prefab policy initialization failed; vanilla behavior retained: {ex.Message}");
            }
        }

        internal static void FilterServerCandidates(object peer, IList nearObjects, IList distantObjects)
        {
            if (!Active ||
                !FeatureNegotiation.IsDungeonLayerNegotiatedForPeer(peer) ||
                !TryGetPeerPosition(peer, out Vector3 peerPosition))
                return;

            bool dungeon = IsDungeon(peerPosition);
            FilterCandidates(nearObjects, dungeon, allowPrevious: false, previousDungeon: false, allowAlwaysLoad: true, allowAlwaysSend: true);
            FilterCandidates(distantObjects, dungeon, allowPrevious: false, previousDungeon: false, allowAlwaysLoad: false, allowAlwaysSend: false);
        }

        internal static void FilterClientCandidates(IList nearObjects, IList distantObjects)
        {
            if (!ClientSessionActive || !HasLocalPlayer() || !NetReflection.TryGetReferencePosition(out Vector3 referencePosition)) return;

            UpdateClientLayer(referencePosition, out bool dungeon, out bool allowPrevious, out bool previousDungeon);
            FilterCandidates(nearObjects, dungeon, allowPrevious, previousDungeon, allowAlwaysLoad: true, allowAlwaysSend: false);
            FilterCandidates(distantObjects, dungeon, allowPrevious, previousDungeon, allowAlwaysLoad: false, allowAlwaysSend: false);
        }

        internal static void FilterAreaReadyCandidates(Vector3 point, IList objects)
        {
            if (!ClientSessionActive) return;
            FilterCandidates(objects, IsDungeon(point), allowPrevious: false, previousDungeon: false, allowAlwaysLoad: true, allowAlwaysSend: false);
        }

        internal static void ApplyTeleportFloorReadinessGuard(Vector3 point, ref bool ready)
        {
            if (!ClientSessionActive)
            {
                ResetTeleportFloorWait();
                return;
            }

            if (!TryGetActiveCrossLayerTeleport(out object player, out Vector3 target))
            {
                ResetTeleportFloorWait();
                return;
            }

            // Other readiness probes must not restart or cancel the active entry wait.
            if ((point - target).sqrMagnitude > 0.01f || !ready) return;

            if (!_floorWaitTracking ||
                !ReferenceEquals(_floorWaitPlayer, player) ||
                (target - _floorWaitTarget).sqrMagnitude > 0.01f)
            {
                _floorWaitTracking = true;
                _floorWaitPlayer = player;
                _floorWaitTarget = target;
                _floorWaitUntil = 0d;
            }

            if (!TryFindFloor(point, out bool floorFound))
            {
                ResetTeleportFloorWait();
                return;
            }

            if (floorFound)
            {
                ResetTeleportFloorWait();
                return;
            }

            double now = Time.realtimeSinceStartupAsDouble;
            if (_floorWaitUntil <= 0d)
                _floorWaitUntil = now + TeleportFloorWaitSeconds;

            if (now < _floorWaitUntil)
            {
                ready = false;
                return;
            }

            // Let the original non-distant teleport report a genuinely missing floor.
            ResetTeleportFloorWait();
        }

        internal static bool TeleportFloorGuardTargetsReady =>
            ReflectionCache.PlayerLocalPlayerField != null &&
            ReflectionCache.PlayerLocalPlayerField.IsStatic &&
            ReflectionCache.PlayerLocalPlayerField.FieldType == ReflectionCache.PlayerType &&
            _playerIsTeleportingMethod != null &&
            !_playerIsTeleportingMethod.IsStatic &&
            _playerIsTeleportingMethod.ReturnType == typeof(bool) &&
            _playerTeleportFromPositionField != null &&
            !_playerTeleportFromPositionField.IsStatic &&
            _playerTeleportFromPositionField.FieldType == typeof(Vector3) &&
            _playerTeleportTargetPositionField != null &&
            !_playerTeleportTargetPositionField.IsStatic &&
            _playerTeleportTargetPositionField.FieldType == typeof(Vector3) &&
            _playerDistantTeleportField != null &&
            !_playerDistantTeleportField.IsStatic &&
            _playerDistantTeleportField.FieldType == typeof(bool) &&
            _zoneSystemInstanceGetter != null &&
            _zoneSystemInstanceGetter.IsStatic &&
            _zoneSystemInstanceGetter.ReturnType == ReflectionCache.ZoneSystemType &&
            _zoneSystemFindFloorMethod != null &&
            !_zoneSystemFindFloorMethod.IsStatic &&
            _zoneSystemFindFloorMethod.ReturnType == typeof(bool);

        internal static void PrioritizeAlwaysSend(object peer, IList objects)
        {
            if (!Active || objects == null ||
                !FeatureNegotiation.IsDungeonLayerNegotiatedForPeer(peer) ||
                !TryGetPeerPosition(peer, out Vector3 peerPosition))
                return;

            bool peerDungeon = IsDungeon(peerPosition);
            List<object> priority = _priorityObjects ?? (_priorityObjects = new List<object>());
            List<object> remaining = _remainingObjects ?? (_remainingObjects = new List<object>());
            priority.Clear();
            remaining.Clear();

            for (int i = 0; i < objects.Count; i++)
            {
                object zdo = objects[i];
                (IsCrossLayerAlwaysSend(zdo, peerDungeon) ? priority : remaining).Add(zdo);
            }

            if (priority.Count == 0)
            {
                remaining.Clear();
                return;
            }

            int write = 0;
            for (int i = 0; i < priority.Count; i++) objects[write++] = priority[i];
            for (int i = 0; i < remaining.Count; i++) objects[write++] = remaining[i];
            priority.Clear();
            remaining.Clear();
        }

        internal static void RefreshOwnershipReferencePosition(object zdoMan, ref Vector3 referencePosition, long uid)
        {
            _ownershipCheckActive = false;
            if (!Active || uid == 0) return;

            if (ZdoReflection.TryGetServerSessionId(out long serverUid) && uid == serverUid)
            {
                _ownershipCheckActive = true;
                if (NetReflection.TryGetReferencePosition(out Vector3 serverPosition))
                    referencePosition = serverPosition;
                return;
            }

            foreach (object peer in ZdoReflection.EnumeratePeers(zdoMan))
            {
                if (!NetReflection.TryGetPeerUid(peer, out long peerUid) || peerUid != uid) continue;
                _ownershipCheckActive = true;
                if (TryGetPeerPosition(peer, out Vector3 peerPosition))
                    referencePosition = peerPosition;
                return;
            }
        }

        internal static bool IsSameOwnershipLayer(object zdo, Vector3 referencePosition, long uid)
        {
            if (!_ownershipCheckActive || uid == 0 || zdo == null) return true;
            if (!ZdoReflection.TryGetPosition(zdo, out Vector3 position) ||
                IsDungeon(position) == IsDungeon(referencePosition))
                return true;

            return IsLocationProxyOrUnknown(zdo);
        }

        internal static bool IsOwnershipCandidateAllowed(Vector3 zdoPosition, Vector3 peerPosition)
        {
            return !Active || IsDungeon(zdoPosition) == IsDungeon(peerPosition);
        }

        internal static bool TryGetPeerPosition(object peer, out Vector3 position)
        {
            position = Vector3.zero;
            if (peer == null) return false;

            // Match vanilla streaming and ownership, which use the peer reference position.
            if (NetReflection.TryGetPeerRefPos(peer, out position)) return true;
            if (!Active) return false;

            if (NetReflection.TryGetPeerCharacterId(peer, out object characterId) &&
                ZdoReflection.TryGetZdo(characterId, out object characterZdo) &&
                ZdoReflection.TryGetPosition(characterZdo, out position))
                return true;

            return false;
        }

        internal static int FindUniqueCall(IList<CodeInstruction> codes, MethodInfo method)
        {
            if (codes == null || method == null) return -1;
            int found = -1;
            for (int i = 0; i < codes.Count; i++)
            {
                if (!Calls(codes[i], method)) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        internal static int FindCall(IList<CodeInstruction> codes, MethodInfo method, int startIndex)
        {
            if (codes == null || method == null) return -1;
            for (int i = Math.Max(0, startIndex); i < codes.Count; i++)
            {
                if (Calls(codes[i], method))
                    return i;
            }
            return -1;
        }

        internal static bool Calls(CodeInstruction code, MethodInfo method)
        {
            return code != null && method != null && code.operand is MethodInfo called && called == method;
        }

        internal static bool LoadsInstanceListFieldBefore(IList<CodeInstruction> codes, int callIndex, FieldInfo field, Type expectedDeclaringType)
        {
            if (codes == null || callIndex < 0 || field == null || field.IsStatic ||
                field.DeclaringType != expectedDeclaringType || !typeof(IList).IsAssignableFrom(field.FieldType))
                return false;

            for (int i = Math.Max(0, callIndex - 12); i < callIndex; i++)
                if (codes[i].opcode == OpCodes.Ldfld && codes[i].operand is FieldInfo loaded && loaded == field)
                    return true;

            return false;
        }

        internal static bool SafeToInsertAfter(IList<CodeInstruction> codes, int index)
        {
            if (codes == null || index < 0 || index + 1 >= codes.Count) return false;
            CodeInstruction next = codes[index + 1];
            return next.labels.Count == 0 && next.blocks.Count == 0;
        }

        private static void FilterCandidates(
            IList objects,
            bool dungeon,
            bool allowPrevious,
            bool previousDungeon,
            bool allowAlwaysLoad,
            bool allowAlwaysSend)
        {
            if (objects == null || objects.Count == 0) return;
            object world = SnowAreas.BeginBatch();

            int originalCount = objects.Count;
            int keptCount = 0;
            for (int i = 0; i < originalCount; i++)
            {
                object zdo = objects[i];
                if (!ShouldKeep(zdo, world, dungeon, allowPrevious, previousDungeon, allowAlwaysLoad, allowAlwaysSend)) continue;
                if (keptCount != i) objects[keptCount] = zdo;
                keptCount++;
            }

            for (int i = originalCount - 1; i >= keptCount; i--)
                objects.RemoveAt(i);
        }

        private static bool ShouldKeep(
            object zdo,
            object world,
            bool dungeon,
            bool allowPrevious,
            bool previousDungeon,
            bool allowAlwaysLoad,
            bool allowAlwaysSend)
        {
            if (zdo == null || !ZdoReflection.TryGetPosition(zdo, out Vector3 position)) return true;

            bool zdoDungeon = IsDungeon(position);
            if (zdoDungeon == dungeon || (allowPrevious && zdoDungeon == previousDungeon)) return true;
            if (SnowAreas.RequiresBothLayers(world, position)) return true;
            if (!allowAlwaysLoad && !allowAlwaysSend) return false;
            if (!ZdoReflection.TryGetPrefabHash(zdo, out int prefabHash)) return true;
            if (allowAlwaysLoad && _alwaysLoad.Contains(prefabHash)) return true;
            return allowAlwaysSend && (_alwaysSend.Contains(prefabHash) || _customAlwaysSend.Contains(prefabHash));
        }

        private static void UpdateClientLayer(Vector3 referencePosition, out bool dungeon, out bool allowPrevious, out bool previousDungeon)
        {
            dungeon = IsDungeon(referencePosition);
            double now = Time.realtimeSinceStartupAsDouble;

            if (!_hasClientLayer)
            {
                _hasClientLayer = true;
                _clientDungeon = dungeon;
                _previousLayerUntil = 0;
            }
            else if (_clientDungeon != dungeon)
            {
                _previousDungeon = _clientDungeon;
                _clientDungeon = dungeon;
                _previousLayerUntil = now + EffectiveConfig.DungeonLayerTransitionGraceSeconds;
            }

            allowPrevious = now < _previousLayerUntil;
            previousDungeon = _previousDungeon;
        }

        private static bool HasLocalPlayer()
        {
            try { return ReflectionCache.PlayerLocalPlayerField?.GetValue(null) != null; }
            catch { return false; }
        }

        private static bool IsCrossLayerAlwaysSend(object zdo, bool peerDungeon)
        {
            return ZdoReflection.TryGetPosition(zdo, out Vector3 position) &&
                   IsDungeon(position) != peerDungeon &&
                   ZdoReflection.TryGetPrefabHash(zdo, out int prefabHash) &&
                   (_alwaysSend.Contains(prefabHash) || _customAlwaysSend.Contains(prefabHash));
        }

        private static bool TryGetActiveCrossLayerTeleport(out object player, out Vector3 target)
        {
            player = null;
            target = Vector3.zero;
            try
            {
                player = ReflectionCache.PlayerLocalPlayerField?.GetValue(null);
                if (player == null || !(bool)_playerIsTeleportingMethod.Invoke(player, null)) return false;
                if ((bool)_playerDistantTeleportField.GetValue(player)) return false;

                Vector3 from = (Vector3)_playerTeleportFromPositionField.GetValue(player);
                target = (Vector3)_playerTeleportTargetPositionField.GetValue(player);
                return IsDungeon(from) != IsDungeon(target);
            }
            catch
            {
                player = null;
                target = Vector3.zero;
                return false;
            }
        }

        private static bool TryFindFloor(Vector3 point, out bool found)
        {
            found = false;
            try
            {
                object zoneSystem = _zoneSystemInstanceGetter.Invoke(null, null);
                if (zoneSystem == null) return false;

                object[] args = { point, 0f };
                object result = _zoneSystemFindFloorMethod.Invoke(zoneSystem, args);
                if (!(result is bool value)) return false;
                found = value;
                return true;
            }
            catch { return false; }
        }

        private static void ResetTeleportFloorWait()
        {
            _floorWaitTracking = false;
            _floorWaitPlayer = null;
            _floorWaitTarget = Vector3.zero;
            _floorWaitUntil = 0d;
        }

        private static bool IsDungeon(Vector3 position)
        {
            return position.y >= EffectiveConfig.DungeonLayerHeight;
        }

        private static bool IsLocationProxyOrUnknown(object zdo)
        {
            return !ZdoReflection.TryGetPrefabHash(zdo, out int prefabHash) || prefabHash == LocationProxyHash;
        }

        private static HashSet<int> CreateBaseAlwaysLoad()
        {
            return new HashSet<int>
            {
                LocationProxyHash,
                StableHash("_ZoneCtrl"),
                StableHash("_TerrainCompiler")
            };
        }

        private static HashSet<int> CreateBaseAlwaysSend()
        {
            return new HashSet<int> { StableHash("Player") };
        }

        private static void RebuildCustomAlwaysSend()
        {
            var hashes = new HashSet<int>();
            string value = ModConfig.DungeonLayerAlwaysSendPrefabs?.Value ?? string.Empty;
            string[] names = value.Split(',');
            foreach (string raw in names)
            {
                string name = raw.Trim();
                if (name.Length > 0) hashes.Add(StableHash(name));
            }
            _customAlwaysSend = hashes;
        }

        private static int StableHash(string value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            unchecked
            {
                int hash1 = 5381;
                int hash2 = hash1;
                for (int i = 0; i < value.Length && value[i] != '\0'; i += 2)
                {
                    hash1 = ((hash1 << 5) + hash1) ^ value[i];
                    if (i == value.Length - 1 || value[i + 1] == '\0') break;
                    hash2 = ((hash2 << 5) + hash2) ^ value[i + 1];
                }
                return hash1 + hash2 * 1566083941;
            }
        }

        private static void ResetClientLayerState()
        {
            _hasClientLayer = false;
            _previousLayerUntil = 0;
            ResetTeleportFloorWait();
        }

        private static void OnLayerSettingChanged(object sender, EventArgs args)
        {
            SnowAreas.Clear();
            ResetClientLayerState();
            RefreshActive();
        }

        private static void OnCustomPrefabsChanged(object sender, EventArgs args)
        {
            RebuildCustomAlwaysSend();
        }

        private static void RefreshActive()
        {
            _active = EffectiveConfig.DungeonLayerFilteringEnabled &&
                      FeatureNegotiation.Ready &&
                      !_dungeonSplitterInstalled &&
                      PatchTargetsReady &&
                      _prefabPoliciesReady;
            if (!_active) ResetTeleportFloorWait();
        }
    }

    [HarmonyPatch]
    internal static class DungeonLayerCreateSyncListPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            DungeonLayerFilter.MarkServerPatch(false);
            MethodBase target = TargetMethod();
            return DungeonLayerFilter.HasPatchableBody(target, ReflectionCache.ZDOManType, typeof(void)) &&
                   ReflectionCache.ZDOManTempSectorObjectsField != null &&
                   ReflectionCache.ZDOManTempToSyncDistantField != null &&
                   ReflectionCache.ZDOManServerSortSendZdosMethod != null &&
                   ReflectionCache.ZDOManAddForceSendZdosMethod != null;
        }

        private static MethodBase TargetMethod() => ReflectionCache.ZDOManCreateSyncListMethod;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            var codes = new List<CodeInstruction>(original);
            try
            {
                int find = DungeonLayerFilter.FindUniqueCall(codes, ReflectionCache.ZDOManFindSectorObjectsMethod);
                int sort = DungeonLayerFilter.FindCall(codes, ReflectionCache.ZDOManServerSortSendZdosMethod, find + 1);
                // Keep vanilla's later ForceSendZDO path as an explicit priority/safety override.
                int force = DungeonLayerFilter.FindCall(codes, ReflectionCache.ZDOManAddForceSendZdosMethod, sort + 1);
                MethodInfo filter = AccessTools.Method(typeof(DungeonLayerFilter), nameof(DungeonLayerFilter.FilterServerCandidates));
                MethodInfo prioritize = AccessTools.Method(typeof(DungeonLayerFilter), nameof(DungeonLayerFilter.PrioritizeAlwaysSend));

                if (find < 0 || sort <= find || force <= sort || filter == null || prioritize == null ||
                    !DungeonLayerFilter.SafeToInsertAfter(codes, find) ||
                    !DungeonLayerFilter.SafeToInsertAfter(codes, sort) ||
                    !DungeonLayerFilter.LoadsInstanceListFieldBefore(codes, find, ReflectionCache.ZDOManTempSectorObjectsField, ReflectionCache.ZDOManType) ||
                    !DungeonLayerFilter.LoadsInstanceListFieldBefore(codes, find, ReflectionCache.ZDOManTempToSyncDistantField, ReflectionCache.ZDOManType))
                    return Skip(original, "CreateSyncList anchors changed");

                codes.InsertRange(sort + 1, new[]
                {
                    new CodeInstruction(OpCodes.Ldarg_1),
                    new CodeInstruction(OpCodes.Ldarg_2),
                    new CodeInstruction(OpCodes.Call, prioritize)
                });
                codes.InsertRange(find + 1, new[]
                {
                    new CodeInstruction(OpCodes.Ldarg_1),
                    new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Ldfld, ReflectionCache.ZDOManTempSectorObjectsField),
                    new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Ldfld, ReflectionCache.ZDOManTempToSyncDistantField),
                    new CodeInstruction(OpCodes.Call, filter)
                });
                DungeonLayerFilter.MarkServerPatch(true);
                return codes;
            }
            catch (Exception ex)
            {
                return Skip(original, ex.Message);
            }
        }

        private static IEnumerable<CodeInstruction> Skip(List<CodeInstruction> original, string reason)
        {
            DungeonLayerFilter.MarkServerPatch(false);
            Plugin.Log?.LogWarning($"Skipped dungeon server-layer patch: {reason}.");
            return original;
        }
    }

    [HarmonyPatch]
    internal static class DungeonLayerCreateDestroyObjectsPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            DungeonLayerFilter.MarkClientPatch(false);
            MethodBase target = TargetMethod();
            return DungeonLayerFilter.HasPatchableBody(target, ReflectionCache.ZNetSceneType, typeof(void)) &&
                   ReflectionCache.PlayerLocalPlayerField != null &&
                   ReflectionCache.PlayerLocalPlayerField.IsStatic &&
                   ReflectionCache.PlayerLocalPlayerField.FieldType == ReflectionCache.PlayerType &&
                   ReflectionCache.ZNetSceneTempCurrentObjectsField != null &&
                   ReflectionCache.ZNetSceneTempCurrentDistantObjectsField != null &&
                   ReflectionCache.ZNetSceneCreateObjectsMethod != null &&
                   ReflectionCache.ZNetSceneRemoveObjectsMethod != null;
        }

        private static MethodBase TargetMethod() => ReflectionCache.ZNetSceneCreateDestroyObjectsMethod;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            var codes = new List<CodeInstruction>(original);
            try
            {
                int find = DungeonLayerFilter.FindUniqueCall(codes, ReflectionCache.ZDOManFindSectorObjectsMethod);
                int create = DungeonLayerFilter.FindCall(codes, ReflectionCache.ZNetSceneCreateObjectsMethod, find + 1);
                int remove = DungeonLayerFilter.FindCall(codes, ReflectionCache.ZNetSceneRemoveObjectsMethod, create + 1);
                MethodInfo filter = AccessTools.Method(typeof(DungeonLayerFilter), nameof(DungeonLayerFilter.FilterClientCandidates));

                if (find < 0 || create <= find || remove <= create || filter == null ||
                    !DungeonLayerFilter.SafeToInsertAfter(codes, find) ||
                    !DungeonLayerFilter.LoadsInstanceListFieldBefore(codes, find, ReflectionCache.ZNetSceneTempCurrentObjectsField, ReflectionCache.ZNetSceneType) ||
                    !DungeonLayerFilter.LoadsInstanceListFieldBefore(codes, find, ReflectionCache.ZNetSceneTempCurrentDistantObjectsField, ReflectionCache.ZNetSceneType))
                    return Skip(original, "CreateDestroyObjects anchors changed");

                codes.InsertRange(find + 1, new[]
                {
                    new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Ldfld, ReflectionCache.ZNetSceneTempCurrentObjectsField),
                    new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Ldfld, ReflectionCache.ZNetSceneTempCurrentDistantObjectsField),
                    new CodeInstruction(OpCodes.Call, filter)
                });
                DungeonLayerFilter.MarkClientPatch(true);
                return codes;
            }
            catch (Exception ex)
            {
                return Skip(original, ex.Message);
            }
        }

        private static IEnumerable<CodeInstruction> Skip(List<CodeInstruction> original, string reason)
        {
            DungeonLayerFilter.MarkClientPatch(false);
            Plugin.Log?.LogWarning($"Skipped dungeon client-layer patch: {reason}.");
            return original;
        }
    }

    [HarmonyPatch]
    internal static class DungeonLayerIsAreaReadyPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            DungeonLayerFilter.MarkAreaReadyPatch(false);
            return DungeonLayerFilter.HasPatchableBody(TargetMethod(), ReflectionCache.ZNetSceneType, typeof(bool)) &&
                   ReflectionCache.ZNetSceneTempCurrentObjectsField != null &&
                   ReflectionCache.ZdoListGetEnumeratorMethod != null &&
                   DungeonLayerFilter.TeleportFloorGuardTargetsReady;
        }

        private static MethodBase TargetMethod() => ReflectionCache.ZNetSceneIsAreaReadyMethod;

        private static void Postfix(Vector3 __0, ref bool __result)
        {
            DungeonLayerFilter.ApplyTeleportFloorReadinessGuard(__0, ref __result);
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            var codes = new List<CodeInstruction>(original);
            try
            {
                int find = DungeonLayerFilter.FindUniqueCall(codes, ReflectionCache.ZDOManFindSectorObjectsMethod);
                int enumerate = DungeonLayerFilter.FindCall(codes, ReflectionCache.ZdoListGetEnumeratorMethod, find + 1);
                MethodInfo filter = AccessTools.Method(typeof(DungeonLayerFilter), nameof(DungeonLayerFilter.FilterAreaReadyCandidates));

                if (find < 0 || enumerate <= find || filter == null || !DungeonLayerFilter.SafeToInsertAfter(codes, find) ||
                    !DungeonLayerFilter.LoadsInstanceListFieldBefore(codes, find, ReflectionCache.ZNetSceneTempCurrentObjectsField, ReflectionCache.ZNetSceneType))
                    return Skip(original, "IsAreaReady anchors changed");

                codes.InsertRange(find + 1, new[]
                {
                    new CodeInstruction(OpCodes.Ldarg_1),
                    new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Ldfld, ReflectionCache.ZNetSceneTempCurrentObjectsField),
                    new CodeInstruction(OpCodes.Call, filter)
                });
                DungeonLayerFilter.MarkAreaReadyPatch(true);
                return codes;
            }
            catch (Exception ex)
            {
                return Skip(original, ex.Message);
            }
        }

        private static IEnumerable<CodeInstruction> Skip(List<CodeInstruction> original, string reason)
        {
            DungeonLayerFilter.MarkAreaReadyPatch(false);
            Plugin.Log?.LogWarning($"Skipped dungeon area-ready patch: {reason}.");
            return original;
        }
    }

    [HarmonyPatch]
    internal static class DungeonLayerReleaseNearbyZdosPatch
    {
        // The contract check below requires the current ZDO in slot 4; slot 3 is the enumerator.
        private const int CurrentZdoLocal = 4;

        [HarmonyPrepare]
        private static bool Prepare()
        {
            DungeonLayerFilter.MarkOwnershipPatch(false);
            MethodBase target = TargetMethod();
            if (!DungeonLayerFilter.HasPatchableBody(target, ReflectionCache.ZDOManType, typeof(void)) ||
                ReflectionCache.ZNetSceneInActiveAreaMethod == null)
                return false;

            try
            {
                MethodBody body = target.GetMethodBody();
                return body != null && body.LocalVariables.Count > CurrentZdoLocal &&
                       body.LocalVariables[CurrentZdoLocal].LocalType == ReflectionCache.ZDOType;
            }
            catch
            {
                return false;
            }
        }

        private static MethodBase TargetMethod() => ReflectionCache.ZDOManReleaseNearbyZdosMethod;

        private static void Prefix(object __instance, ref Vector3 __0, long __1)
        {
            DungeonLayerFilter.RefreshOwnershipReferencePosition(__instance, ref __0, __1);
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            var codes = new List<CodeInstruction>(original);
            try
            {
                var calls = new List<int>(2);
                for (int i = 0; i < codes.Count; i++)
                {
                    if (DungeonLayerFilter.Calls(codes[i], ReflectionCache.ZNetSceneInActiveAreaMethod))
                        calls.Add(i);
                }

                MethodInfo sameLayer = AccessTools.Method(typeof(DungeonLayerFilter), nameof(DungeonLayerFilter.IsSameOwnershipLayer));
                if (calls.Count != 2 || sameLayer == null ||
                    !DungeonLayerFilter.SafeToInsertAfter(codes, calls[0]) ||
                    !DungeonLayerFilter.SafeToInsertAfter(codes, calls[1]) ||
                    !IsBrtrue(codes[calls[0] + 1].opcode) ||
                    !IsBrfalse(codes[calls[1] + 1].opcode))
                    return Skip(original, "ReleaseNearbyZDOS anchors changed");

                for (int i = calls.Count - 1; i >= 0; i--)
                {
                    codes.InsertRange(calls[i] + 1, new[]
                    {
                        new CodeInstruction(OpCodes.Ldloc_S, (byte)CurrentZdoLocal),
                        new CodeInstruction(OpCodes.Ldarg_1),
                        new CodeInstruction(OpCodes.Ldarg_2),
                        new CodeInstruction(OpCodes.Call, sameLayer),
                        new CodeInstruction(OpCodes.And)
                    });
                }

                DungeonLayerFilter.MarkOwnershipPatch(true);
                return codes;
            }
            catch (Exception ex)
            {
                return Skip(original, ex.Message);
            }
        }

        private static bool IsBrtrue(OpCode opcode) => opcode == OpCodes.Brtrue || opcode == OpCodes.Brtrue_S;
        private static bool IsBrfalse(OpCode opcode) => opcode == OpCodes.Brfalse || opcode == OpCodes.Brfalse_S;

        private static IEnumerable<CodeInstruction> Skip(List<CodeInstruction> original, string reason)
        {
            DungeonLayerFilter.MarkOwnershipPatch(false);
            Plugin.Log?.LogWarning($"Skipped dungeon ownership-layer patch: {reason}.");
            return original;
        }
    }

    [HarmonyPatch]
    internal static class DungeonLayerPrefabPolicyPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            bool ready = DungeonLayerFilter.HasPatchableBody(TargetMethod(), ReflectionCache.ZoneSystemType, typeof(void)) &&
                         ReflectionCache.ZNetSceneInstanceField != null &&
                         ReflectionCache.ZNetSceneInstanceField.IsStatic &&
                         ReflectionCache.ZNetSceneInstanceField.FieldType == ReflectionCache.ZNetSceneType &&
                         ReflectionCache.ZNetSceneNamedPrefabsField != null &&
                         !ReflectionCache.ZNetSceneNamedPrefabsField.IsStatic &&
                         typeof(IDictionary).IsAssignableFrom(ReflectionCache.ZNetSceneNamedPrefabsField.FieldType) &&
                         ReflectionCache.TeleportType != null &&
                         ReflectionCache.DungeonGeneratorType != null;
            DungeonLayerFilter.MarkPrefabPatch(ready);
            return ready;
        }

        private static MethodBase TargetMethod() => ReflectionCache.ZoneSystemStartMethod;

        private static void Postfix()
        {
            DungeonLayerFilter.RefreshPrefabPolicies();
        }
    }
}

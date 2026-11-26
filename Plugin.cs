using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace SkadiNet
{
    [BepInPlugin(PluginGuid, PluginName, ModVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "sighsorry.SkadiNet";
        public const string PluginName = "SkadiNet";
        public const string ModVersion = "1.1.7";

        internal static ManualLogSource Log;
        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;
            ConfigSyncManager.Initialize();
            ModConfig.Bind(Config);
            ReflectionCache.Initialize();
            SchedulerDiagnostics.Initialize();
            AdaptiveSendWindow.Initialize();
            CreatureSyncReduction.Initialize();
            ZSteamSocketRegisterGlobalCallbacksTransportPolicyPatch.Initialize();
            FeatureNegotiation.Initialize();
            PeerQualityMeter.Initialize();
            ZdoKeyPolicy.Initialize();
            DungeonLayerFilter.Initialize();
            OwnershipManager.Initialize();
            ClientStutterGuard.Initialize(this);

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(Plugin).Assembly);
            RawCandidateCache.Install();
            SerializeWriterOptimization.Install();
            DeserializeReaderOptimization.Install();
            ReceivedSaveDirtyPatch.Install();
            ValueComparisonOptimization.Install();
            DungeonLayerFilter.LogStartupStatus();

            Log.LogInfo($"{PluginName} {ModVersion} loaded. Master switch={(ModConfig.Enabled.Value ? "on" : "off")}. Stable core: throughput-based ZDO scheduling, Steam transport policy, micro-update reducer, peer quality, adaptive client ownership, optional dungeon layers, optional client stutter guard. Slider-gated features: scheduler={(EffectiveConfig.SchedulerEnabled ? "on" : "off")}, payload reducer={(EffectiveConfig.PayloadReducerEnabled ? "on" : "off")}, compression={(EffectiveConfig.CompressionEnabled ? "on" : "off")}, ClientStutterGuard={(EffectiveConfig.ClientStutterGuardEnabled ? "on" : "off")}.");
        }

        private void Update()
        {
            ZSteamSocketRegisterGlobalCallbacksTransportPolicyPatch.ApplyPendingPolicy();
            OwnershipManager.TickLightweight();
        }

        private void OnDestroy()
        {
            try
            {
                RawCandidateCache.Shutdown();
                ValueComparisonOptimization.Shutdown();
                ReceivedSaveDirtyPatch.Shutdown();
                SerializeWriterOptimization.Shutdown();
                DeserializeReaderOptimization.Shutdown();
                AdaptiveSendWindow.Shutdown();
                SchedulerDiagnostics.Shutdown();
                CreatureSyncReduction.Shutdown();
                ClientStutterGuard.Shutdown();
                DungeonLayerFilter.Shutdown();
                ZSteamSocketRegisterGlobalCallbacksTransportPolicyPatch.Shutdown();
                _harmony?.UnpatchSelf();
            }
            catch (Exception ex)
            {
                Log?.LogWarning($"Failed to unpatch cleanly: {ex}");
            }
        }
    }
}

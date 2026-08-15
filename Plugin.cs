using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace SkadiNet
{
    [BepInPlugin(PluginGuid, PluginName, ModVersion)]
    [BepInDependency(ServerCharactersCompatibility.PluginGuid, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "sighsorry.SkadiNet";
        public const string PluginName = "SkadiNet";
        public const string ModVersion = "1.0.8";

        internal static ManualLogSource Log;
        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;
            ConfigSyncManager.Initialize();
            ModConfig.Bind(Config);
            ReflectionCache.Initialize();
            TransportBackpressure.Initialize();
            ZSteamSocketRegisterGlobalCallbacksRatePatch.Initialize();
            FeatureNegotiation.Initialize();
            PeerQualityMeter.Initialize();
            ZdoKeyPolicy.Initialize();
            DungeonLayerFilter.Initialize();
            OwnershipManager.Initialize();
            ClientStutterGuard.Initialize(this);

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(Plugin).Assembly);
            DungeonLayerFilter.LogStartupStatus();

            bool sharedDrainActive = ModConfig.Enabled.Value && TransportBackpressure.SharedDrainEnabled;
            Log.LogInfo($"{PluginName} {ModVersion} loaded. Master switch={(ModConfig.Enabled.Value ? "on" : "off")}. Stable core: peer-aware ZDO scheduling, Steam overload backoff={(sharedDrainActive ? "on" : "off")}, ServerCharacters compatibility={(ServerCharactersCompatibility.PatchActive ? "installed" : "off")}, micro-update reducer, peer quality, adaptive client ownership, optional dungeon layers, optional client stutter guard. Slider-gated features: scheduler={(EffectiveConfig.SchedulerEnabled ? "on" : "off")}, payload reducer={(EffectiveConfig.PayloadReducerEnabled ? "on" : "off")}, compression={(EffectiveConfig.CompressionEnabled ? "on" : "off")}, ClientStutterGuard={(EffectiveConfig.ClientStutterGuardEnabled ? "on" : "off")}.");
        }

        private void Update()
        {
            ZSteamSocketRegisterGlobalCallbacksRatePatch.ApplyPendingRate();
            OwnershipManager.TickLightweight();
        }

        private void OnDestroy()
        {
            try
            {
                ClientStutterGuard.Shutdown();
                DungeonLayerFilter.Shutdown();
                TransportBackpressure.Shutdown();
                ZSteamSocketRegisterGlobalCallbacksRatePatch.Shutdown();
                _harmony?.UnpatchSelf();
            }
            catch (Exception ex)
            {
                Log?.LogWarning($"Failed to unpatch cleanly: {ex}");
            }
        }
    }
}

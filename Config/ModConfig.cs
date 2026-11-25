using BepInEx.Configuration;

namespace SkadiNet
{
    internal static class ModConfig
    {
        private const string GeneralSection = "General";

        internal static ConfigEntry<bool> Enabled;

        internal static ConfigEntry<bool> DungeonLayerFiltering;
        internal static ConfigEntry<string> DungeonLayerAlwaysSendPrefabs;

        internal static ConfigEntry<int> SchedulerThroughput;
        internal static ConfigEntry<bool> SchedulerDiagnostics;
        internal static ConfigEntry<bool> ExperimentalAdaptiveSendWindow;

        internal static ConfigEntry<int> PayloadReducerStrength;

        internal static ConfigEntry<int> OwnershipIntensity;

        internal static ConfigEntry<int> CompressionAggression;

        internal static ConfigEntry<int> ClientStutterGuardStrength;

        internal static void Bind(ConfigFile config)
        {
            Enabled = ConfigSyncManager.Bind(config, GeneralSection, "Enabled", true, Description("Master switch.", 100), ConfigSyncScope.ServerSynced);

            DungeonLayerFiltering = ConfigSyncManager.Bind(config, GeneralSection, "DungeonLayerFiltering", false, Description("Limit routine ZDO sending and loading to the player's current world layer while preserving essential and explicit priority updates. Enable this only on servers that benefit from separating surface and dungeon objects. On games with snow recovery, Deep North zones and their immediate neighbors retain both layers.", 65), ConfigSyncScope.ServerSynced);
            DungeonLayerAlwaysSendPrefabs = ConfigSyncManager.Bind(config, GeneralSection, "DungeonLayerAlwaysSendPrefabs", string.Empty, Description("Comma-separated ZDO prefab names for entrance floors or other essential pieces in custom dungeons that SkadiNet cannot detect automatically. Leave empty unless a custom dungeon fails to load its entrance or start area. Data is sent ahead on both layers. Local objects follow the usual layer and snow-loading rules.", 64), ConfigSyncScope.ServerSynced);

            SchedulerThroughput = ConfigSyncManager.Bind(config, GeneralSection, "SchedulerThroughput", 35, FeatureSliderDescription("Controls world-update frequency, players served per batch, a fixed per-player queue limit and the server's send time budget together. Each send checks the player's current queue and uses only the remaining allowance. 0 uses Valheim's normal queue and scheduler; 1 is conservative; 35 is recommended (4 ms per batch); 100 allows more work (8 ms). One complete send can exceed the time budget. Normal operation needs no diagnostic command or transport-history sampling.", 63), ConfigSyncScope.ServerSynced);
            SchedulerDiagnostics = ConfigSyncManager.Bind(config, "Experimental", "SchedulerDiagnostics", false, Description("Log 60-second server scheduler measurements: peer service wait, fresh admission queue, candidate/gather/sort/package/RPC time, sent ZDOs and package bytes, deferral reasons, and available Steam transport samples. Observes fixed sending independently of AdaptiveSendWindow and records its decisions when that experiment is enabled. Server/host only; clients do not need this enabled. No diagnostic network packets.", 20), ConfigSyncScope.Local);
            ExperimentalAdaptiveSendWindow = ConfigSyncManager.Bind(config, "Experimental", "AdaptiveSendWindow", false, Description("Experimental server/host-only automatic per-peer send window. SchedulerThroughput remains the upper limit and controls the unchanged batch time budget. Uses shared Steam transport samples at most once per second; unsupported or unavailable observations use the fixed window. Leave OFF for the fixed policy. SchedulerDiagnostics can observe either policy independently. This setting is local and is not sent to clients.", 10), ConfigSyncScope.Local);

            PayloadReducerStrength = ConfigSyncManager.Bind(config, GeneralSection, "PayloadReducerStrength", 30, FeatureSliderDescription("Reduce repeated small position and rotation updates. Higher values reduce more traffic but may make small movements less smooth. 0 disables this filter; 30 is the default. Built-in idle-creature reduction is controlled separately by the master switch.", 60), ConfigSyncScope.ServerSynced);

            CompressionAggression = ConfigSyncManager.Bind(config, GeneralSection, "CompressionAggression", 50, FeatureSliderDescription("Compress packets when both ends support it. Higher values also consider smaller packets and smaller bandwidth savings, which can increase CPU work. 0 disables compression; 50 is the default.", 50), ConfigSyncScope.ServerSynced);

            OwnershipIntensity = ConfigSyncManager.Bind(config, GeneralSection, "OwnershipIntensity", 45, FeatureSliderDescription("Choose which player simulates world objects using distance, connection quality and combat activity. Higher values check more often and over a wider area, favor stable connections more strongly and use more CPU. Ownership-switch safeguards stay unchanged. 0 disables this feature group; 45 is the default.", 40), ConfigSyncScope.ServerSynced);

            ClientStutterGuardStrength = ConfigSyncManager.Bind(config, GeneralSection, "ClientStutterGuardStrength", 50, FeatureSliderDescription("Delay forced memory cleanup during loading, teleporting, combat and ship travel. Higher values defer cleanup longer and retain unused memory longer. Memory pressure and a maximum delay still limit deferral. 0 disables this guard; 50 is the default.", 30), ConfigSyncScope.ClientLocal);
        }

        private static ConfigDescription Description(string description, int order)
        {
            return new ConfigDescription(description, null, new ConfigurationManagerAttributes { Order = order });
        }

        private static ConfigDescription FeatureSliderDescription(string description, int order)
        {
            return new ConfigDescription(description, new AcceptableValueRange<int>(0, 100), new ConfigurationManagerAttributes { Order = order });
        }
    }

    internal sealed class ConfigurationManagerAttributes
    {
        public int? Order;
    }
}

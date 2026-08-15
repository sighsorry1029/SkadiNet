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

        internal static ConfigEntry<int> PayloadReducerStrength;

        internal static ConfigEntry<int> OwnershipIntensity;

        internal static ConfigEntry<int> CompressionAggression;

        internal static ConfigEntry<int> ClientStutterGuardStrength;

        internal static void Bind(ConfigFile config)
        {
            Enabled = ConfigSyncManager.Bind(config, GeneralSection, "Enabled", true, Description("Master switch.", 100), ConfigSyncScope.ServerSynced);

            DungeonLayerFiltering = ConfigSyncManager.Bind(config, GeneralSection, "DungeonLayerFiltering", false, Description("Limit routine ZDO sending and loading to the player's current world layer while preserving essential and explicit priority updates. Enable this only on servers that benefit from separating surface and dungeon objects.", 65), ConfigSyncScope.ServerSynced);
            DungeonLayerAlwaysSendPrefabs = ConfigSyncManager.Bind(config, GeneralSection, "DungeonLayerAlwaysSendPrefabs", string.Empty, Description("Comma-separated ZDO prefab names for entrance floors or other essential pieces in custom dungeons that SkadiNet cannot detect automatically. Leave empty unless a custom dungeon fails to load its entrance or start area. Data is sent ahead on both layers, but objects are shown only on the current layer.", 64), ConfigSyncScope.ServerSynced);

            SchedulerThroughput = ConfigSyncManager.Bind(config, GeneralSection, "SchedulerThroughput", 35, FeatureSliderDescription("0 disables the adaptive ZDO scheduler. 1 is conservative; 35 is recommended; 50 is balanced; 100 checks and serves more peers per tick. Fixed backpressure limits still protect slow connections at every value.", 63), ConfigSyncScope.ServerSynced);

            PayloadReducerStrength = ConfigSyncManager.Bind(config, GeneralSection, "PayloadReducerStrength", 30, FeatureSliderDescription("0 disables the payload reducer. 1 favors sync fidelity; 50 is balanced; 100 applies stronger Vector3/Quaternion micro-update reduction.", 60), ConfigSyncScope.ServerSynced);

            CompressionAggression = ConfigSyncManager.Bind(config, GeneralSection, "CompressionAggression", 50, FeatureSliderDescription("0 disables negotiated package compression. 1 compresses only large/high-value packets; 50 is balanced; 100 considers smaller packets and smaller savings.", 50), ConfigSyncScope.ServerSynced);

            OwnershipIntensity = ConfigSyncManager.Bind(config, GeneralSection, "OwnershipIntensity", 45, FeatureSliderDescription("0 disables Profile A adaptive ownership, peer-quality gates, and combat owner hints. 1 is very conservative with low CPU, narrow candidate reach, weak hints, and forgiving peer quality; 45 is recommended; 50 is balanced; 100 scans farther/faster within fixed ownership-switch safety guards, uses stronger hints, and rejects poor ping/jitter candidates more aggressively.", 40), ConfigSyncScope.ServerSynced);

            ClientStutterGuardStrength = ConfigSyncManager.Bind(config, GeneralSection, "ClientStutterGuardStrength", 50, FeatureSliderDescription("0 disables the client stutter guard. 50 is the balanced default. 1 runs cleanup sooner under pressure; 100 protects longer against cleanup stutter.", 30), ConfigSyncScope.ClientLocal);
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

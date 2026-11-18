using System;
using BepInEx.Configuration;
using ServerSync;

namespace SkadiNet
{
    internal enum ConfigSyncScope
    {
        ServerSynced,
        ClientLocal,
        Local
    }

    internal static class ConfigSyncManager
    {
        private static ConfigSync Sync { get; set; }

        internal static void Initialize()
        {
            Sync = new ConfigSync(Plugin.PluginGuid)
            {
                DisplayName = Plugin.PluginName,
                CurrentVersion = Plugin.ModVersion,
                MinimumRequiredVersion = Plugin.ModVersion,
                ModRequired = true,
                IsLocked = true
            };
        }

        internal static ConfigEntry<T> Bind<T>(ConfigFile config, string group, string name, T value, ConfigDescription description, ConfigSyncScope scope)
        {
            string syncSuffix = SuffixFor(scope);
            var extendedDescription = new ConfigDescription(
                description.Description + syncSuffix,
                description.AcceptableValues,
                description.Tags
            );

            ConfigEntry<T> entry = config.Bind(group, name, value, extendedDescription);
            SyncedConfigEntry<T> synced = Sync?.AddConfigEntry(entry);
            if (synced != null)
                synced.SynchronizedConfig = scope == ConfigSyncScope.ServerSynced;
            return entry;
        }

        private static string SuffixFor(ConfigSyncScope scope)
        {
            switch (scope)
            {
                case ConfigSyncScope.ServerSynced:
                    return " [Synced with Server]";
                case ConfigSyncScope.ClientLocal:
                    return " [Client Local; Not Synced with Server]";
                case ConfigSyncScope.Local:
                    return " [Local; Not Synced with Server]";
                default:
                    throw new ArgumentOutOfRangeException(nameof(scope), scope, null);
            }
        }

    }
}

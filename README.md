# SkadiNet

![SkadiNet](https://github.com/sighsorry1029/SkadiNet/blob/main/Images/SkadiNet.png?raw=true)

SkadiNet helps Valheim multiplayer feel smoother by reducing unnecessary network traffic and preventing one slow connection from flooding the server's send queue.

Install it on the server and clients, then play normally. The default settings are recommended for most servers.
The server and every player must use the same SkadiNet version.

## What it does

- Sends world updates at a steady rate for each player.
- Slows an individual connection when its queue fills without holding back everyone else.
- Reduces tiny repeated movement and rotation updates.
- Compresses network data when both sides support it.
- Recovers object ownership when a player disconnects.
- Delays forced cleanup during loading, teleporting, combat, and ship travel to reduce client stutter.
- Can keep surface and dungeon objects in separate network layers, reducing unnecessary world updates on large dungeon servers.

When an optimization cannot be used safely, SkadiNet falls back to normal Valheim behavior.

## Settings

Most tuning features use one `0-100` slider. `0` turns that feature off, while higher values make it more aggressive. Dungeon layers use a simple on/off setting.

| Setting | What it changes |
|---|---|
| `SchedulerThroughput` | Checks and serves more players per tick. Higher values may reduce delay but use more CPU; fixed safety limits still protect slow connections. |
| `DungeonLayerFiltering` | Separates surface and dungeon objects. It is off by default; enable it only when your server benefits from large or custom dungeons. |
| `DungeonLayerAlwaysSendPrefabs` | Extra prefab names whose data should be sent ahead of time on both layers, separated by commas. They are still only shown on the player's current layer. Standard dungeons normally need no entries. |
| `PayloadReducerStrength` | Filters more tiny repeated updates. Higher values save traffic but may make unimportant motion slightly less smooth. |
| `CompressionAggression` | Compresses more packets. Higher values save more bandwidth but use more CPU. |
| `OwnershipIntensity` | Checks and repairs object ownership more actively. Higher values can improve responsiveness but perform more checks. |
| `ClientStutterGuardStrength` | Protects busy moments from forced cleanup for longer. Cleanup may happen later instead. |

The server controls the networking settings. `DungeonLayerFiltering` and its prefab list are shared with every player. `ClientStutterGuardStrength` is personal to each player.

When dungeon layers are enabled, SkadiNet keeps essential terrain and teleport objects loaded on both layers, sends player and dungeon-generator data ahead of time, and keeps the previous layer for 2.5 seconds during a transition. Object ownership is only assigned to players on the same layer.
Valheim's explicit priority updates can still cross layers for safety, but off-layer objects are not shown.

If Dungeon Splitter is installed, SkadiNet automatically leaves its own dungeon-layer filter off to avoid both mods changing the same world lists.

Use `Enabled` as the master switch.

## Links

[GitHub](https://github.com/sighsorry1029/SkadiNet)

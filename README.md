# SkadiNet

SkadiNet spreads world updates across players on a Valheim server. It cuts traffic from small, repeated movements and idle creatures. On Steam connections, it also increases the send buffer and compresses packets when both ends support it.

![SkadiNet network and client settings in Configuration Manager](https://github.com/sighsorry1029/SkadiNet/blob/main/Images/SkadiNet.png?raw=true)

*Network settings in SkadiNet 1.0.0.*

## Getting started

Install the same version of SkadiNet on the host or dedicated server and on every player's client. The defaults take effect on startup. SkadiNet uses player distance and connection quality to choose who simulates each world object it manages. When a player updates a building piece or portal, the server marks the accepted change for its next save.

## Settings

After the first launch, open `BepInEx/config/sighsorry.SkadiNet.cfg` to see all options. The host or server sets the multiplayer options.

These server sliders range from 0 to 100. Set a slider to 0 to turn off that feature.

| Setting (default) | Raise it | Lower it |
| --- | --- | --- |
| `SchedulerThroughput` (35) | The server sends updates more often and can reach more players at once. This can help when several players are building and new pieces take a while to appear. It uses more server time. | The server spends less time sending updates, leaving more time to run the world. On a busy server, players may see each other's changes later. |
| `PayloadReducerStrength` (30) | Skips more small position and rotation changes to save bandwidth. Fine movement may look choppy to other players. | Sends finer movement updates for smoother motion, at the cost of more traffic. |
| `CompressionAggression` (50) | Tries compression on smaller packets and accepts smaller savings. This can save bandwidth at the cost of more CPU time. | Tries fewer packets and requires a larger size reduction. This saves CPU time but can use more bandwidth. |
| `OwnershipIntensity` (45) | Checks more often and over a wider area for a player with a stable connection to simulate an object. This takes more server CPU time. | Shorter, less frequent scans reduce server work. A better owner may take longer to find. |

**Dungeons.** `DungeonLayerFiltering` is off by default. Enable it to limit routine updates to the player's current layer, either the surface or a dungeon.

### Client stutter

`ClientStutterGuardStrength` defaults to `50`. Each player sets it on their own PC. Cleaning up unused memory can briefly pause the game, sometimes just as you step through a portal or enter a fight.

- **Raise it** to let cleanup wait longer during loading, teleporting, combat or sailing. This can mean fewer pauses at those moments, but the game may use more RAM while it waits.
- **Lower it** if your PC is short on RAM. The game can free memory sooner, but you may notice a pause during play. At `0`, Valheim handles cleanup as usual.

## Compatibility

If another mod changes how Valheim reads, sends or saves world objects, SkadiNet can skip the affected optimization and leave the existing game and mod behavior in place. The BepInEx log names the feature it skipped.

[How SkadiNet handles world-object saves](https://github.com/sighsorry1029/SkadiNet/blob/main/docs/received-save-dirty.md)

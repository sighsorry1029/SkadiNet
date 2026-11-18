# Batch-local raw candidate reuse checks

## Recorded results — 2026-11-07

Final merged and deployed DLL SHA-256: `37A554F0C2F2D011F411959FE129289FB167ED4F85041CC7D37C4019FE0F4707`.
Original client b26249040 and dedicated server b26266951 each passed **62 assertions** with normal x64 Unity Mono cleanup and `NativeHostExit=0`. The normalized-contract equivalent-copy check passed; all three relevant-change copies (`gather`, `helper`, `refpos`) were rejected with the expected exit 2. Local run logs are under `bin/Debug/net48/client-result.txt` and `server-result.txt`.

Advisory elapsed milliseconds for 1,000 four-query batches, median of five warmed runs:

| Input / queries | Client unpatched → active | Server unpatched → active |
| --- | --- | --- |
| 512 candidates, repeated zone | 15.20 → 12.42 | 13.26 → 10.62 |
| 512 candidates, unique zones | 11.73 → 14.43 | 10.33 → 12.51 |
| 4,096 candidates, repeated zone | 56.73 → 29.46 | 54.43 → 29.27 |
| 4,096 candidates, unique zones | 37.03 → 39.23 | 37.87 → 37.62 |

This run leaves roughly 0–3 microseconds per four-query distributed batch of admission/hook overhead; small variations include measurement noise. The initial unconditional-snapshot implementation had substantially worse unique-zone results and was replaced by repeated-key admission. These figures cover the fixture described below, not total networking or server frame time.

## Reproduction and scope

`CandidateCache` loads the **final merged SkadiNet DLL**, original game DLLs, and installed HarmonyX in the normal-cleanup x64 Mono host. It does not reference publicized assemblies or start a Unity world. The fixture sets private fields explicitly through reflection and executes the original `FindSectorObjects` and relevant mutation bodies with the installed cache hooks.

```powershell
dotnet build tests/CandidateCache/CandidateCache.csproj -c Debug
& C:/Users/blizz/RiderProjects/OverallPerformance/tools/MonoShutdownProbe/Invoke-Mono.ps1 `
  -Executable C:/Users/blizz/RiderProjects/SkadiNet/tests/CandidateCache/bin/Debug/net48/CandidateCache.exe `
  -ManagedArguments @(
    'C:/Users/blizz/RiderProjects/SkadiNet/bin/Debug/net48/SkadiNet.dll',
    '<original client or dedicated-server Managed directory>',
    'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core'
  )
```

Coverage includes raw near/distant ordering and duplicate preservation, portal candidates, original visited-set contents, independent per-peer revision decisions, live revisions, sector add/remove/reset, the actual `Distant` setter and `Init` direct flag reset, exposed portal-map invalidation, mutation callbacks/finalizers, batch and query exception boundaries, reentrant batches, single-peer and unique-only admission, exact zone/simulation keys, ZoneSystem identity/zone-size changes, original append semantics, oversized results, bounded entries, cleanup, and preexisting/late foreign Harmony hooks (including `GetRefPos`).

Two deliberate fixture techniques are limited to this isolated process:

- `UnityEngine.Application.persistentDataPath` returns a temporary directory so the original `Utils` static initializer can run. No gather, sector mutation, or access restriction is replaced.
- A cache-hit probe temporarily sets the fixture's sector array to null and restores it in `finally`. A hit succeeds; an original traversal throws. Behavioral mutation checks use valid original collections. This probe is not a supported way for mods to mutate game state.

Harmony may print unresolved Unity native-call diagnostics while generating the `Application` and `ZDO.Reset` wrappers. The fixture does not execute Quaternion's native conversion, catches no native failure as success, and exits through normal Mono cleanup. A passing isolated check does not establish live-game or server performance/compatibility.

Advisory micro-timings compare 1,000 batches of four queries with the cache uninstalled, installed but inactive, and active. Candidate sets contain 512 or 4,096 references split between near and distant sectors. Repeated and unique planned zones are tested separately; five measured runs follow warmup and the median is reported. Peer fixtures are built before timing, and no Unity rendering, transport, serialization, per-peer sort, or frame scheduling is measured. Reflection invocation contributes overhead. These measurements have **no pass/fail threshold** and do not predict a live server's percentage improvement.

## Contract normalization and rejection

`Contract/ContractHarness.csproj` links the production contract validator and uses Mono.Cecil only to generate isolated test copies. Originals are never modified. Run it as a separate process for each DLL variant to avoid assembly identity caching.

```powershell
dotnet build tests/CandidateCache/Contract/ContractHarness.csproj -c Debug
$probe = 'C:/Users/blizz/RiderProjects/SkadiNet/tests/CandidateCache/Contract/bin/Debug/net48/ContractHarness.exe'
& $probe '<original Managed directory>'
# Output lists normalized fingerprints; success exits 0.

& $probe --variant '<original Managed>/assembly_valheim.dll' '<temporary variant directory>/assembly_valheim.dll' equivalent
& $probe '<temporary variant directory>' '<original Managed directory>'
```

`equivalent` changes assembly version, MVID, metadata token ordering, NOP placement and short/long branch encodings: validation must still succeed. `gather` changes a sector-ring constant, `helper` changes distant filtering from `Distant` to `Persistent`, and `refpos` changes `GetRefPos` semantics: each must exit 2 with `valid=False`. The validator conservatively rejects the optimization, not the normal game path. These copies are static validation inputs, not publicized runtime compatibility evidence.

# Valheim compatibility and scheduler checks

The product remains net48. This net48 console harness loads an existing merged SkadiNet
DLL, original game managed assemblies, and the installed BepInEx/Harmony dependencies.
It does not invoke Plugin.Awake, install Harmony detours, launch Unity, or connect peers.
Run a fresh process for each target. Test configuration lives under a unique temporary
directory; the installed mod configuration is never read or changed.

The harness also checks the nested-package write optimization against the original
ZPackage serializer for empty, small and large payloads and nonzero stream positions.
It checks self-writes, aliased streams, custom writers and non-exposable buffers taking
the normal path. Scheduler checks cover slider-derived batch/time limits, a slow indivisible send,
round-robin fairness under the time budget, cursor preservation after a send throws,
diagnostic attempt/send distinction and session cleanup. These checks exercise the
production helpers with original private-field metadata and simulated send calls.
They also verify the original queue/flush/package-budget IL contract, one shared
window local, atomic rollback for altered anchors, master/slider-zero fallback, and the
default-off, local experimental adaptive option. Original Steam socket fields and status
reader delegates are used with injected status values to test server/client role guards,
diagnostic-only fixed sending, shared transport samples, controller opt-out cleanup,
disconnect/session cleanup and fixed fallback. These injected samples do not call Steam
native APIs or measure a real connection. The checks do not
establish network throughput or Unity Mono detour behavior.

From the repository root:

```powershell
dotnet build SkadiNet.sln -c Debug -p:DeployToGame=true
dotnet build tests/Compatibility/Compatibility.csproj -c Debug
$refs = 'C:\Users\blizz\.codex\references\valheim\snapshots'
$core = 'C:\Program Files (x86)\Steam\steamapps\common\Valheim\BepInEx\core'
$client107 = "$refs\client-b25185596-windows-x64-20260909T131109Z"
$server107 = "$refs\dedicated-server-b25185644-windows-x64-20260909T131109Z"
$client1012 = "$refs\client-b25253764-windows-x64-20260911T154617Z"
$server1012 = "$refs\dedicated-server-b25253791-windows-x64-20260912T115223Z"
$client1014 = "$refs\client-b25364265-windows-x64-20260917T122143Z"
$server1014 = "$refs\dedicated-server-b25364309-windows-x64-20260917T122143Z-depot-restored"
$client1015 = "$refs\client-b25390630-windows-x64-20260918T131715Z"
& tests/Compatibility/bin/Debug/net48/Compatibility.exe bin/Debug/net48/SkadiNet.dll "$client107\original\valheim_Data\Managed" $core
& tests/Compatibility/bin/Debug/net48/Compatibility.exe bin/Debug/net48/SkadiNet.dll "$server107\original\valheim_server_Data\Managed" $core
& tests/Compatibility/bin/Debug/net48/Compatibility.exe bin/Debug/net48/SkadiNet.dll "$client1012\original\valheim_Data\Managed" $core
& tests/Compatibility/bin/Debug/net48/Compatibility.exe bin/Debug/net48/SkadiNet.dll "$server1012\original\valheim_server_Data\Managed" $core
& tests/Compatibility/bin/Debug/net48/Compatibility.exe bin/Debug/net48/SkadiNet.dll "$client1014\original\valheim_Data\Managed" $core
& tests/Compatibility/bin/Debug/net48/Compatibility.exe bin/Debug/net48/SkadiNet.dll "$server1014\original\valheim_server_Data\Managed" $core
& tests/Compatibility/bin/Debug/net48/Compatibility.exe bin/Debug/net48/SkadiNet.dll "$client1015\original\valheim_Data\Managed" $core
& tests/Compatibility/Verify-OriginalMetadata.ps1 "$client107\derived\ilspy-9.1.0.7988-r1\assemblies\assembly_valheim\metadata.jsonl"
& tests/Compatibility/Verify-OriginalMetadata.ps1 "$server107\derived\ilspy-9.1.0.7988-r1\assemblies\assembly_valheim\metadata.jsonl"
& tests/Compatibility/Verify-OriginalMetadata.ps1 "$client1012\derived\ilspy-9.1.0.7988-r1\assemblies\assembly_valheim\metadata.jsonl"
& tests/Compatibility/Verify-OriginalMetadata.ps1 "$server1012\derived\ilspy-9.1.0.7988-r1\assemblies\assembly_valheim\metadata.jsonl"
& tests/Compatibility/Verify-OriginalMetadata.ps1 "$client1014\derived\ilspy-9.1.0.7988-r1\assemblies\assembly_valheim\metadata.jsonl"
& tests/Compatibility/Verify-OriginalMetadata.ps1 "$server1014\derived\ilspy-9.1.0.7988-r1\assemblies\assembly_valheim\metadata.jsonl"
& tests/Compatibility/Verify-OriginalMetadata.ps1 "$client1015\derived\ilspy-9.1.0.7988-r1\assemblies\assembly_valheim\metadata.jsonl"
```

Coverage: seven actual GetData groups, player/ship/ordinary keys, empty and invalid data,
lost-reader fail-closed behavior, critical/unknown payload keys, four actual offline
transpilers with missing-anchor rollback, force-send ordering, current ZDO local index,
target declaration/body checks, missing-field rollback, three executable Prepare paths,
shutdown, compression roundtrip,
small/duplicate/uncompressed packets, invalid headers and position restoration.

The reported MVID identifies the loaded original assembly. It is diagnostic output and
is not an allowlist: patch eligibility is decided by the per-target structural checks.

Data fixtures are inserted into isolated original ZDOExtraData storage, bypassing game
constructors and Pool<T>.Create. The original public GetData and actual mod classifier
execute unchanged. This is not a test of gameplay creation or ownership transfer.

Desktop CLR cannot load the original Player classes because their interfaces use default
implementations. Consequently CreateDestroyObjects/IsAreaReady Prepare are explicitly
reported as NOT EXECUTED. Their original fields, methods and access levels are covered
by the 12-contract metadata check, not by an equivalent runtime substitute. On desktop
CLR, AccessTools can fall back to Version.Player after failing to load Player; its
implementation prefers a full-name match first, so that observation is not evidence
of the same failure in Unity Mono. No product Player lookup change was made.

The dedicated original Pool<T> also depends on a Mono netstandard facade that desktop
CLR cannot execute. Loading these originals under desktop CLR or passing an IL test
does not establish Unity/Mono runtime compatibility. No game DLL was publicized,
rewritten, or replaced to make the harness pass.

## Current main result, 2026-11-07: optional adaptive window and detailed diagnostics

- Updated Compatibility and Scheduler harness builds: 0 warnings/errors.
- Original 1.0.21 client b26249040 and dedicated server b26266951:
  **356 Compatibility assertions passed per target**, desktop CLR exit 0.
  The two Player Prepare limitations above remain.
- Tested merged DLL SHA-256:
  `459E1299DF8F2EE4475E0A96B3954F88F53D8F5233420B22A43238F4ACC43605`.
- The three removed optimization settings stay absent. `SchedulerDiagnostics` and
  `Experimental / AdaptiveSendWindow` both default off and use local scope.
  Master-off and slider-zero preserve original queue limits. The adaptive option
  cannot sample or control a client sender; diagnostic-only operation stays fixed.
- Injected observations using the original Steam socket metadata verify native-reader
  call counts, fresh diagnostic/controller sample sharing, isolated per-peer backoff,
  opt-out preserving diagnostic samples, immediate fixed fallback, slider upper bound,
  connection replacement, peer disconnect and session/master/slider cleanup.
- Detailed diagnostic event checks cover queue/work counters, send outcomes separately
  from controller decisions, time-budget versus peer-count deferral, and 60-second
  interval reset without losing last-service timestamps.
- Repeated reads of one cached native observation contribute once to interval means
  and extrema. Actual captured log output marks a missing queue/window hook unavailable;
  missing observations report their reason without a fabricated or previous RTT.
  Interval reset clears failures and aggregates while preserving sample identity, so
  an old cached observation is not counted again in the following interval.
- [Scheduler](../Scheduler/README.md): **289 assertions per original target** under
  x64 Unity Mono. Its actual original early-return execution validates both transpilers,
  current admission values and branch reasons. No live server, native Steam traffic,
  Unity scene synchronization or throughput benchmark was run.

## Historical main result, 2026-11-07: built-in optimizations without individual options

- Updated harness build: 0 warnings/errors. Original 1.0.21 client b26249040 and
  dedicated server b26266951: **263 assertions passed per target**, desktop CLR exit 0.
  The two Player Prepare limitations above remain.
- Tested merged DLL SHA-256:
  `A2A5F8043DD43E70A200A616A02AE9F8C1FAF9BD0E4D5D21AC50F4BCF47F036A`.
- A temporary cfg containing all three former optimization options set to false is
  loaded before binding. The setting fields and bound entries are absent. Ordinary
  nested-package writes remain optimized with all network sliders at zero, and master
  off leaves the write to the original without modifying the destination.
- `SchedulerDiagnostics` is still bound and false by default. Existing diagnostic
  enabled/disabled and fixed-queue independence checks remain. Adaptive send-window
  types and its setting are still absent from main.
- [Scheduler](../Scheduler/README.md): **37 assertions per target**, x64 Unity Mono
  normal cleanup and native host exit 0. Separate [creature](../CreatureSync/README.md)
  and [RPC](../RpcInvoke/README.md) checks cover the other fixed-on paths and their
  master-switch fallback. No live transport or gameplay was run.

## Historical result, 2026-11-07: RPC invocation optimization added

The existing Compatibility and Scheduler executables were rerun against the merged
main DLL after adding the local, default-enabled `RpcInvokeOptimization` setting.
Tested DLL SHA-256:
`D928F7518315D2AA64A5C17348567C99E9D26B6C427C70F9F963B4620C0D6AB0`.

- Original 1.0.21 client b26249040 and dedicated server b26266951: **255 Compatibility
  assertions passed per target**, desktop CLR exit 0. The two Player Prepare limitations
  above remain. Existing checks still confirm that adaptive send-window types and their
  experimental setting are absent from the main DLL.
- [Original scheduler Harmony execution](../Scheduler/README.md): **37 assertions
  passed per target**, x64 Unity Mono normal runtime cleanup and native host exit 0.
- The experimental branch remains at `339f604966d0281073ce37955ceb179c0e023e67`.
  These regression checks do not install or exercise the new RPC patch; its dedicated
  tests are separate. No live transport, Unity gameplay, or performance measurement was run.

## Historical main result, 2026-11-07: fixed policy, experiment moved to a side branch

- Product Debug build with `DeployToGame=true`: 0 warnings/errors. Final merged DLL and
  installed Steam Valheim plugin SHA-256 both
  `BDE48F7D7CA6DE8BF1CED9941E53EE9A227551B5810898B6631D794CEA347D20`.
- Original 1.0.21 client b26249040 and dedicated server b26266951: **255 assertions
  passed per target**, desktop CLR exit 0. The two Player Prepare limitations above remain.
- The main DLL has no `AdaptiveSendWindow`, `AdaptiveWindowPolicy` or
  `TransportTelemetry` type and binds no experimental adaptive-window setting.
  Queue admission and package allowance read one fixed slider limit per invocation.
  Round-robin fairness, the slider's soft elapsed-time budget, and optional diagnostic
  gating remain covered. Diagnostics do not alter the fixed queue limit.
- [Actual original scheduler Harmony execution](../Scheduler/README.md): **37 assertions
  per target**, x64 Unity Mono normal cleanup and exit 0. Native transport, the later
  Unity-dependent send body, and gameplay performance were not run.
- Experimental source and its development baseline are preserved in the local branch
  `codex/experimental-adaptive-send-window`, commit
  `339f604966d0281073ce37955ceb179c0e023e67`. Main remains the working branch.
  No Release, version bump, ZIP or remote push. See the [separation and candidate
  review](../../docs/fixed-scheduler-review.md).

Current-target commands after building this harness:

```powershell
$refs = 'C:/Users/blizz/.codex/references/valheim/snapshots'
$core = 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core'
& tests/Compatibility/bin/Debug/net48/Compatibility.exe bin/Debug/net48/SkadiNet.dll "$refs/client-b26249040-windows-x64-20261029T094619Z-depot-restored/original/valheim_Data/Managed" $core
& tests/Compatibility/bin/Debug/net48/Compatibility.exe bin/Debug/net48/SkadiNet.dll "$refs/dedicated-server-b26266951-windows-x64-20261029T094713Z-depot-restored/original/valheim_server_Data/Managed" $core
```

## Historical result, 2026-11-07: fixed default, opt-in experiment

This result describes the saved experimental branch, not the current main DLL.

- Product Debug build with `DeployToGame=true`: 0 warnings/errors. Final merged DLL and
  installed Steam Valheim plugin SHA-256 both
  `18E987FCDA0122BFD3FFF563B2CD89AC64062690CBEBFAA047A60108B1017271`.
- Original 1.0.21 client b26249040 and dedicated server b26266951: **275 assertions
  passed per target**, desktop CLR exit 0. The two Player Prepare limitations remain.
- The normal scheduler uses the fixed slider queue limit and original current-queue
  admission checks. Round-robin fairness and the slider's soft elapsed-time budget remain.
- `[Experimental] AdaptiveSendWindow` is an advanced server-synced setting, default false.
  Disabled calls return before the added socket/timing/telemetry/controller work.
  Tests inject throwing transport readers and assert zero private-handle/native-reader
  calls and no state creation for fixed sliders 1/35/100, with diagnostics both off/on.
  Turning the experiment off clears both state stores; enabling it starts fresh.
- `SchedulerDiagnostics` remains default false and independent. Per-send diagnostic
  queue reads and start/end timestamps are skipped while off. Enabled fake-send batches
  still record attempts/timestamps/cost, and disabling clears their state on the next batch.
- Actual original scheduler Harmony execution (`tests/AdaptiveScheduler/README.md`
  on the experimental branch): **37 assertions per target**, x64 Unity Mono normal cleanup and exit 0. Native Steam and
  gameplay performance were not run. No Release, version bump or ZIP.

## Earlier result, 2026-11-07: initial automatic policy

- Product Debug build with `DeployToGame=true`: 0 warnings/errors. Final merged DLL and
  installed Steam Valheim plugin SHA-256 both
  `B1384AB107770407476962EC19835F85FF7742DB3203AC975139D9EE7D604E47`.
- Original 1.0.21 client b26249040 and dedicated server b26266951: **257 assertions
  passed per target**, desktop CLR exit 0. The two Player Prepare limitations below
  remain; native Steam traffic and gameplay were not run.
- `SchedulerThroughput` now includes the soft time budget: 35 retains 4 ms, 100 permits
  8 ms, and 0 restores vanilla scheduling/queue limits. The separate config entry is
  no longer bound; any old file entry is ignored. There is no count-only mode above 0.
- Steam telemetry and conservative per-peer queue adaptation operate with diagnostics
  disabled. Unsupported transports and stale observations retain the slider's static
  queue limit. Flush does not train adaptation. Disconnect, native handle replacement,
  session end, master off and slider 0 clear the relevant state.
- Standalone checks are retained on the experimental branch under
  `tests/TransportTelemetry`, `tests/AdaptiveWindowPolicy` and `tests/AdaptiveScheduler`.
  No Release, version bump or ZIP.

## Recorded result, 2026-11-05

Follow-up on 2026-11-06: the added compression/creature implementation built in Debug
with zero warnings/errors and was deployed using `DeployToGame=true`. The existing
109 assertions per original 1.0.21 target were rerun successfully. The newly introduced
features have separate [compression](../CompressionBuffers/README.md) and
[creature](../CreatureSync/README.md) checks, with their own execution limitations.
2026-11-06 build/deployed DLL SHA-256:
`CC0E506881CEAC7AA5C71FB46DD1F9058CE0BFB03E861DA62F87999AED91AA88`.
The 2026-11-05 hash below identifies the earlier build.

- Product 1.1.6 Debug build with `DeployToGame=true`: 0 warnings/errors; final merged
  DLL copied to the Steam Valheim `BepInEx/plugins` folder. No Release ZIP/version bump.
- Original Valheim 1.0.21 client build 26249040 and dedicated-server build 26266951:
  **109 assertions passed per target**. The desktop CLR Prepare limitations above remain.
- Added a default 4ms soft elapsed-time budget to each eligible round-robin send batch
  (`0` disables the time limit), peer diagnostics and nested-package write allocation reduction.
  Original `ZNet.Update` calls the scheduler once per frame; one indivisible peer send
  can exceed the time limit. This does not limit unrelated RPC, socket or save work.
- Queue diagnostics report the socket provider's value: Steam includes pending/unacked
  data, whereas PlayFab reports an inflight-derived estimate. `sends` counts successful
  `SendZDOs=true` results and does not acknowledge remote receipt.
- Both build output and deployed DLL SHA-256:
  `4D5667E585437A3F45507D3F79275C0958F0033F86591B0E4449573B234FE0D9`.
- Actual Unity Mono detours, live peers and measured multiplayer performance were not run.

Reproduce the latest target checks with the same executable syntax above and these
original Managed folders, using a separate process for each:

```text
C:/Users/blizz/.codex/references/valheim/snapshots/client-b26249040-windows-x64-20261029T094619Z-depot-restored/original/valheim_Data/Managed
C:/Users/blizz/.codex/references/valheim/snapshots/dedicated-server-b26266951-windows-x64-20261029T094713Z-depot-restored/original/valheim_server_Data/Managed
```

## Recorded result, 2026-09-18

- Product 1.1.6 Release build: 0 warnings/errors; final ILRepack output packaged.
- The original 1.0.7 and 1.0.12 client/server, 1.0.14 client/server, and 1.0.15
  client targets passed 77 assertions and 12 original metadata contracts each.
- The installed dedicated server remains build 25364309 (1.0.14), with target build
  25390671 pending, so a 1.0.15 dedicated-server original was not available to test.
- The MVID allowlist was replaced with exact target, return type, field, called-method,
  branch, local-variable, and IL-anchor checks. A failed contract retains vanilla IL
  and disables dungeon-layer negotiation.
- Final Release mod SHA-256:
  `7A419144FD8FC38CFB521D0479628236BA9D847D708F3EAE94632CF8F579EAD9`.

## Recorded result, 2026-09-15

- Product 1.1.5 Release build: 0 warnings/errors; final ILRepack output packaged.
- The original 1.0.7 and 1.0.12 client and dedicated-server targets passed 74
  assertions and 12 original metadata contracts per target. The two Prepare
  limitations above remain.
- The 1.0.12 MVID approval is limited to the reviewed dungeon-layer Harmony targets
  and supporting fields. It does not extend the ServerSync 1.0.7 baseline or prove
  complete 1.0.12 game/runtime compatibility.
- Final Release mod SHA-256:
  `9318328FE8294E8498916C8046673F1E9EDF3DB7FE95AB66FE236A6F697D92CE`.

## Recorded result, 2026-09-10

- Product 1.1.3 Release build: 0 warnings/errors; final ILRepack output packaged.
- Both original targets: 68 assertions passed per target; 11 original metadata
  contracts passed per target. The two Prepare limitations above remain.
- [Vendored ServerSync](../../Libs/ServerSync.md): exact 73-entry public/protected API;
  verifier passed against both original targets. Final merged IL contains no Everybody
  storage access, contains three public IsAdmin calls and the updated buffering messages.
- Final Release mod SHA-256:
  `D68AEF5C14B7664CEC7D536A2E851756103FD72352B84EFE4EF680107D119969`.
- Reports: `artifacts/build/compatibility/` (generated, ignored by git).
- Release ZIP `Thunderstore/SkadiNet_v1.1.3.zip` was produced by the normal project
  package target. This Release build does not replace the locally deployed Debug DLL.

Build resolution initially selected an old DLL from `artifacts/reference-dlls` through
MSBuild CandidateAssemblyFiles, ahead of the declared HintPath. The project now excludes
artifacts from default items. Verified final reference paths select this repository's
Libs/ServerSync.dll and the installed BepInEx/Harmony/Unity DLLs. Reference snapshots
remain on disk and are not build inputs.

## Still required in the game

Use BepInExPack 5.4.2360 (the manifest now requires it; the installed runtime was not
upgraded by this patch). Verify complete Plugin.Awake/Harmony installation and teardown,
then client/host/dedicated and Steam/PlayFab paths. Check server settings and permissions,
login buffering, disconnect/reconnect, different embedded ServerSync copies, dungeon
transitions/teleport floor readiness/force-send, Dungeon Splitter exclusion, and saves.
Check player and ship ownership protection, disconnected-owner recovery, container/drop
item counts and duplicate processing. Profile the seven-list GetData copy and sparse
sector scanning; no frame-time improvement is claimed. Candidate-radius policy,
GC policy, and game saving/migration behavior were not changed.

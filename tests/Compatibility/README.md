# Valheim dungeon-layer contract compatibility checks

The product remains net48. This net48 console harness loads an existing merged SkadiNet
DLL, original game managed assemblies, and the installed BepInEx/Harmony dependencies.
It does not invoke Plugin.Awake, install Harmony detours, launch Unity, or connect peers.
Run a fresh process for each target. Test configuration lives under a unique temporary
directory; the installed mod configuration is never read or changed.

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

Use BepInExPack 5.4.2350 (the manifest now requires it; the installed runtime was not
upgraded by this patch). Verify complete Plugin.Awake/Harmony installation and teardown,
then client/host/dedicated and Steam/PlayFab paths. Check server settings and permissions,
login buffering, disconnect/reconnect, different embedded ServerSync copies, dungeon
transitions/teleport floor readiness/force-send, Dungeon Splitter exclusion, and saves.
Check player and ship ownership protection, disconnected-owner recovery, container/drop
item counts and duplicate processing. Profile the seven-list GetData copy and sparse
sector scanning; no frame-time improvement is claimed. Candidate-radius policy,
GC policy, and game saving/migration behavior were not changed.

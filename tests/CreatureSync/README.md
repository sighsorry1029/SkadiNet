# Creature-only synchronization regression checks

Build the mod using its normal Debug deployment target, then compile the harness:

```powershell
dotnet build tests/CreatureSync/CreatureSync.csproj -c Debug
# Pure policy/state checks, desktop .NET Framework:
& tests/CreatureSync/bin/Debug/net48/CreatureSync.exe bin/Debug/net48/SkadiNet.dll '<original 1.0.21 Managed directory>' 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core' policy
# Full original-type/IL/accessor checks, isolated x64 Unity Mono host:
& 'C:/Users/blizz/RiderProjects/OverallPerformance/tools/MonoShutdownProbe/Invoke-Mono.ps1' -Executable 'tests/CreatureSync/bin/Debug/net48/CreatureSync.exe' -ManagedArguments @('bin/Debug/net48/SkadiNet.dll', '<original 1.0.21 Managed directory>', 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core')
Write-Output "MonoExitCode=$LASTEXITCODE"
```

Repeat with the preserved original client and dedicated-server Managed directories.
The harness reads unchanged game assemblies. It checks the actual three caller IL bodies,
all-or-nothing callsite substitution, branch labels, rejection of unknown exception regions,
original accessors, independent channel state, UID/owner/revision invalidation, exact stops,
small restarts, movement intent, teleports by distance, finite data, master-switch reset and refresh.
It also checks the original private comparison-cache setters, exact-settle pending delivery,
parent-sync opt-out/re-entry, generic quaternion bypass scope, and single-attempt setter failure
with tentative state removal. Deliberately modified IL cases emit expected contract warnings.
The input IL is retained on a mismatch and the harness does not install Harmony patches.

The shared x64 runner uses the unmodified Unity 6000.0.46f1 Mono runtime by default.
The earlier Unity `bin/mono.exe` reports x86 and is no longer the default full-test host.

## Latest scheduler integration regression — 2026-11-07

The unchanged full suite passed **167 assertions per original 1.0.21 client/server
target** against the final Debug DLL after the optional adaptive-window and detailed
scheduler-diagnostics integration. Both x64 Unity Mono processes completed normal
runtime cleanup and native exit **0**. Tested merged mod SHA-256:
`459E1299DF8F2EE4475E0A96B3954F88F53D8F5233420B22A43238F4ACC43605`.

This repeats the original metadata/IL, accessor, state and fixed-on-option checks;
it does not add a live creature/Unity multiplayer validation. Test sources were unchanged.

## Historical built-in optimization result — 2026-11-07

The updated harness built with 0 warnings/errors and completed **167 assertions per
original 1.0.21 client/server target**, with normal x64 Unity Mono cleanup and exit 0.
Tested merged mod SHA-256:
`A2A5F8043DD43E70A200A616A02AE9F8C1FAF9BD0E4D5D21AC50F4BCF47F036A`.

The fixture loads an old `CreatureSyncReduction = false` cfg entry before binding and
verifies that its field/bound setting no longer exists. Original cache accessors still
retain pending values with the payload and scheduler sliders both at zero. Master off
and re-enable clear the weak state; setter failures still propagate exactly once and
discard tentative state. The existing caller IL, identity, stop/restart, refresh and
parent/Quaternion-scope checks remain unchanged. Expected contract warnings come from
deliberately altered IL cases. This is not an actual creature/Unity multiplayer run.

## Historical resolved host result — 2026-11-06

The unchanged full harness completed **164 assertions and exited with code 0 for each original client and dedicated-server input** on the x64 host. All original IL, private-accessor, state and failure-boundary checks remained in place and in their original order. This resolves the earlier process-termination failure for the tested configuration without treating a crash exit as success.

A separate mod-free probe reproduced the x86 shutdown failure from Harmony/MonoMod initialization without loading a game or mod DLL. Installed MonoMod's `SetMonoCorlibInternal` writes to an outdated native structure offset on newer x86 Mono, corrupting an adjacent pointer; the x64 layout does not have that mismatch. The issue is covered by [MonoMod PR #330](https://github.com/MonoMod/MonoMod/pull/330). See the [local diagnosis and control results](../../../OverallPerformance/refer/mono-shutdown-diagnosis.md) for normal runtime cleanup and preservation of nonzero managed exit codes.

Game, Harmony/MonoMod and mod DLLs were not modified or publicized to resolve the failure. Only the standalone host changed. This is a clean isolated process result, not a Valheim initialization, gameplay or shutdown test.

## Historical x86 result — 2026-11-06

The test project compiled with zero warnings/errors. Both preserved 1.0.21 inputs were checked:

| Original input | Desktop CLR policy checks | Standalone x86 Mono full test body | x86 Mono process termination |
| --- | --- | --- | --- |
| Client build 26249040 | 90 assertions, exit 0 | 164 assertions completed | `0xC0000005` / `-1073741819` after results |
| Dedicated server build 26266951 | 90 assertions, exit 0 | 164 assertions completed | `0xC0000005` / `-1073741819` after results |

The earlier full test **was not a clean process-level pass**: the isolated Unity 6000.0.46f1 x86 Mono host
crashed during termination after all managed assertions printed success. No assertion failure
or managed exception preceded that crash, and its exit status is not converted to success.
The parent PowerShell command's status is not the Mono process status; use the explicit value above.
The standalone host executes original private cache accessors on uninitialized managed fixtures.
This establishes those isolated accessor paths, not initialization/native behavior inside Valheim.

Desktop .NET Framework rejects the actual Character/ZSyncTransform default interface methods,
so only the policy mode runs there. A .NET 8 trial failed in the installed HarmonyX 2.9.0
`AccessTools` initializer and is not reported as a successful alternative. Original game DLLs
and the installed Harmony DLL were not modified. The Mono loader uses disk assemblies;
the existing desktop fixture pattern reads their original bytes without changing files.

These checks do not establish successful Harmony detours in Unity, actual creature physics,
multiplayer visual quality, lifecycle behavior or measured bandwidth savings.
In-game follow-up should cover idle slopes, moving/stopping creatures, parent/ship attachment,
teleport state, ownership transfer, config disable/enable, and other mods targeting these callers.
The one-second pending refresh requires the original caller to keep executing. For example,
`Character.UpdateGroundTilt` returns early during AI sleep, so its pending small tilt resumes
when that original update resumes. The feature does not wake creatures or add a separate tick.

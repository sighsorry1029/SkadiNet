# Scheduler diagnostic contracts

Build:

```powershell
dotnet build tests/SchedulerDiagnostics/SchedulerDiagnostics.csproj -c Debug
```

Run `SchedulerDiagnostics.exe <SkadiNet.dll> <original Managed directory> <BepInEx core directory>`. For target-runtime coverage, use the isolated x64 Unity Mono host at `C:\Users\blizz\RiderProjects\OverallPerformance\tools\MonoShutdownProbe\Invoke-Mono.ps1` with absolute arguments.

The harness reads unmodified Valheim assemblies. It checks:

- Atomic sender instrumentation: candidate/no-change control flow, existing serialized-ZDO counter, final package sentinel and ZDOData RPC shape.
- Unchanged input instruction metadata, preserved original calls and branch labels, and no added queue read or per-ZDO timing call.
- Coexistence of queue-cap and detail transpilers in either transform order.
- Candidate gathering and sorting boundaries with the existing dungeon filter/prioritizer; their work remains outside raw gathering/sorting.
- Changed/missing/ambiguous contracts reject the affected instrumentation without rewriting the original method.
- Original `ZPackage.Size` access, counter-delta wraparound, remaining-candidate accounting, invalid-data containment and inactive-helper fast paths.

On 2026-11-07, **42 assertions passed for each original Valheim 1.0.21 client/server assembly**, both on desktop CLR and x64 Unity Mono. Tested mod DLL SHA-256: `459E1299DF8F2EE4475E0A96B3954F88F53D8F5233420B22A43238F4ACC43605`. Mono completed normal runtime cleanup with `NativeHostExit=0`. The byte-array assembly-loading harness emits the known `gpath.c` filename warning; it did not prevent the checks or normal exit.

Original client MVID: `7ac23c58-e834-4776-b9c1-ae8a703440f1` (Steam build 26249040). Original server MVID: `0c8e996c-a46e-4ffe-a553-04d51c157a54` (Steam build 26266951). MVID identifies tested inputs and is not a runtime acceptance gate.

This harness does not run a Unity world or real network traffic. `tests/Scheduler` separately installs the sender patches with Harmony and executes original queue-admission early exits under Mono. In-game candidate selection, serialization, transport behavior and performance still require an actual server session.

`packageAssembly` is inclusive elapsed time for package construction, serialization and revision bookkeeping, not pure `ZDO.Serialize` CPU time. `packageBytes` is the built ZDOData package size before compression/transport framing; successful RPC handoff and send outcomes are reported separately. Remaining candidates are unsent entries in that attempt's final candidate list, not a count of unique world objects over time.

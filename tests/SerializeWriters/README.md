# Original ZDO writer checks

2026-11-07: **81 assertions passed per target**, untouched Valheim 1.0.21 client b26249040 and dedicated server b26266951, in the isolated x64 Unity Mono host. Both completed normal cleanup with `NativeHostExit=0`.

Final merged and installed SkadiNet SHA-256:
`8E83D8C8E794A3F947471738CA658D9BC50FF2DC4F6C973440F9308CC7E6AF76`.

Client MVID `7ac23c58-e834-4776-b9c1-ae8a703440f1`; server MVID `0c8e996c-a46e-4ffe-a553-04d51c157a54`. These identify tested originals, not runtime allowlists. The harness compiles against untouched original client references and loads the selected original target in a fresh process. The product uses reflection rather than publicized references.

## Coverage

- Execute unpatched original Serialize and compare exact optimized bytes across flags/rotation, all seven types, connections, UTF-8 strings and counts 1/254/255/256/511.
- Match exception type/message, position and partial bytes from failing writers; retain null-package behavior.
- Reenter a different package with the same value type; mutate source data after snapshot capture; mutate an active snapshot and retain enumerator exceptions and partial bytes.
- After generated writers have run, add a late `ZPackage.Write(int)` hook and compare the complete OFF/ON argument trace, including extra-data key/value sentinels. A header-only observation cannot pass.
- Preserve a first-match foreign Serialize transpiler; resume optimization after unpatch. Reject preexisting helper hooks and late float/string/unknown-object generic hooks, including previously empty records. Preserve original captured callback identity and callback hooks.
- Reject a changed helper body and malformed capture/callback/local/branch rewrites atomically. Check master OFF/ON, shutdown and explicit clean reinstall.

The host lacks Unity native functions. Fixture patches supply identity Euler output and compare rotation against its known zero vector; the comparison also avoids undefined struct-return ABI from detouring a Unity getter outside its engine. These fixtures do not replace Serialize, GetData, WriteData, package writers, access restrictions or snapshots. Harmony preparation emits an unresolved quaternion internal-call warning and Unity's generic out-of-sync text. The checks execute and Mono then cleans up normally. This is not a Unity world, live transport, mixed-mod session or server-load test.

## Measurements

Median elapsed milliseconds for **50,000 calls**, five paired runs, 500 warmups per mode, reused package with Clear. Master OFF takes the original body through the same installed patch; ON takes the optimized branch. Alternating mode order reduces CPU-state/order bias. Allocation and stopwatch reads are outside the hot call. The identity-Euler fixture adds a common 280 bytes per call to both modes: absolute totals include fixture overhead, while differences are the product's removed capture/delegates.

| Shape | Bytes/call OFF → ON | Client ms OFF → ON | Server ms OFF → ON |
| --- | --- | --- | --- |
| Empty | 304 → 280 | 9.32 → 10.28 | 9.02 → 10.04 |
| One integer | 1,240 → 320 | 16.66 → 15.35 | 16.31 → 15.22 |
| One string | 1,248 → 328 | 19.96 → 18.41 | 19.78 → 18.14 |
| All seven types | 1,968 → 1,048 | 55.99 → 54.67 | 58.91 → 56.66 |
| 511 integers | 5,320 → 4,400 | 662.31 → 578.76 | 657.91 → 578.90 |

Empty calls pay about 20 ns for compatibility checks while saving 24 bytes. Extra-data calls remove 920 bytes and complete typed loops avoid per-item delegate cost. Timing is advisory without a pass/fail threshold; allocation reduction is asserted. These figures do not establish whole-game frame time or bandwidth improvement. Local logs: `bin/Debug/net48/client-result.txt` and `server-result.txt`.

Related regression checks per target: Scheduler 289, SchedulerDiagnostics 42, RpcInvoke 479 and CandidateCache 62 assertions on x64 Mono with normal cleanup; Compatibility 356 on desktop CLR. Their established fixture limits remain in their respective READMEs.

## Reproduce

```powershell
dotnet build SkadiNet.sln -c Debug -p:DeployToGame=true
dotnet build tests/SerializeWriters/SerializeWriters.csproj -c Debug
& C:/Users/blizz/RiderProjects/OverallPerformance/tools/MonoShutdownProbe/Invoke-Mono.ps1 `
  -Executable C:/Users/blizz/RiderProjects/SkadiNet/tests/SerializeWriters/bin/Debug/net48/SerializeWriters.exe `
  -ManagedArguments @(
    'C:/Users/blizz/RiderProjects/SkadiNet/bin/Debug/net48/SkadiNet.dll',
    '<original client or dedicated-server Managed directory>',
    'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core'
  )
```

An additional `fingerprints` argument prints the four relevant fingerprints without running fixtures. Inputs are the existing 2026-10-29 depot-restored originals; no game DLL is rewritten and no Release ZIP is produced.

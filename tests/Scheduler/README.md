# Original scheduler Harmony execution check

This isolated net48 harness loads the final merged SkadiNet DLL, untouched Valheim
managed assemblies, and the installed Harmony/BepInEx core. It installs only the
actual `SendZDOs` queue-window and detailed-diagnostic transpilers, then executes the original private method
through both queue and minimum-package early returns. It unpatches and checks the
original queue guard afterward.

The original `ZDOMan.ZDOPeer`, `ZNetPeer`, `ZRpc` and their private/public field layouts
are used. A generated `ISocket` supplies controlled queue values. Slider 0, 1, 35 and
100 are tested with ordinary and flush calls, client/server roles, and all four combinations
of diagnostics and the experimental adaptive option. The fake transport is unsupported
by Steam telemetry and must keep the fixed cap; every attempt still reads the original
admission queue exactly once. Both transpiler registration orders and master-off fallback
are checked. Neither `Plugin.Awake` nor Unity world
initialization, serialization, live peers or Steam native transport is invoked.

2026-11-07, optional adaptive window and detailed diagnostics: both updated harnesses
built with 0 warnings/errors. **289 Scheduler assertions passed per original 1.0.21
target** (client b26249040 and dedicated server b26266951), with normal x64 Unity Mono
cleanup and native host exit 0. Active diagnostic cases also verify the exact observed
admission queue and `queue-full` versus `min-budget` reasons, including flush behavior.
The corresponding Compatibility run passed **356 assertions per target**. Tested
merged mod SHA-256:
`459E1299DF8F2EE4475E0A96B3954F88F53D8F5233420B22A43238F4ACC43605`.
The queue remains fresh even when shared transport telemetry is enabled; these checks
do not execute candidate gathering or serialize a world update.

Historical 2026-11-07, built-in optimization follow-up: the unchanged Scheduler executable was
rerun against the merged DLL with the three individual optimization settings removed.
**37 assertions passed per original 1.0.21 target** (client b26249040, dedicated server
b26266951), normal Mono cleanup and native host exit 0. The updated Compatibility
harness passed **263 assertions per target**, including diagnostics default-off and
the absence of adaptive-window and removed optimization settings. Tested mod SHA-256:
`A2A5F8043DD43E70A200A616A02AE9F8C1FAF9BD0E4D5D21AC50F4BCF47F036A`.
The diagnostic implementation and experimental branch were not changed by this step.

Earlier 2026-11-07, RPC invocation optimization follow-up: the existing Scheduler executable
was rerun against the merged main DLL with the local `RpcInvokeOptimization` setting.
**37 assertions passed per original 1.0.21 target** (client b26249040, dedicated server
b26266951), with normal runtime cleanup and native host exit code 0. Compatibility also
passed **255 assertions per target**, including adaptive-type/setting absence checks.
Tested mod SHA-256:
`D928F7518315D2AA64A5C17348567C99E9D26B6C427C70F9F963B4620C0D6AB0`.
This harness installs only the scheduler transpiler; it does not test the new RPC patch.
The experimental branch remains at `339f604966d0281073ce37955ceb179c0e023e67`.

Earlier 2026-11-07 main DLL without adaptive send windows: Debug test build had 0 warnings/errors;
**37 assertions passed per original 1.0.21 target** (client b26249040, dedicated server
b26266951). Both x64 Unity Mono processes completed normal runtime cleanup with exit
code 0. The Compatibility harness passed **255 assertions per target**. Tested mod SHA-256:
`BDE48F7D7CA6DE8BF1CED9941E53EE9A227551B5810898B6631D794CEA347D20`.

The host prints a missing `UnityEngine.Time::get_time` internal-call warning while
JIT-compiling the untouched method, and may print a missing-filename assertion for
byte-array-loaded assemblies. The tested early returns do not execute that Unity
call. Those diagnostics are retained; neither normal exit nor a passing early-return
check proves that the later Unity-dependent body or live multiplayer has run.

```powershell
dotnet build tests/Scheduler/Scheduler.csproj -c Debug
$runner = 'C:/Users/blizz/RiderProjects/OverallPerformance/tools/MonoShutdownProbe/Invoke-Mono.ps1'
$test = 'C:/Users/blizz/RiderProjects/SkadiNet/tests/Scheduler/bin/Debug/net48/Scheduler.exe'
$dll = 'C:/Users/blizz/RiderProjects/SkadiNet/bin/Debug/net48/SkadiNet.dll'
$core = 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core'
$client = 'C:/Users/blizz/.codex/references/valheim/snapshots/client-b26249040-windows-x64-20261029T094619Z-depot-restored/original/valheim_Data/Managed'
$server = 'C:/Users/blizz/.codex/references/valheim/snapshots/dedicated-server-b26266951-windows-x64-20261029T094713Z-depot-restored/original/valheim_server_Data/Managed'
& $runner -Executable $test -ManagedArguments @($dll, $client, $core)
& $runner -Executable $test -ManagedArguments @($dll, $server, $core)
```

The [Compatibility harness](../Compatibility/README.md) separately verifies original
IL transformation and atomic rollback on missing anchors, slider/time-budget fairness,
diagnostics, fixed queue limits with diagnostics on/off, master/slider-zero fallback,
and server-only experimental adaptation with original socket metadata and injected
transport observations. The experimental setting is local and defaults off.

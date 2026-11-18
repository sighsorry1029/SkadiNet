# Original RPC invocation checks

This net48 harness loads the final merged SkadiNet DLL, untouched Valheim managed
assemblies and installed BepInEx/Harmony under the isolated x64 Unity Mono host.
It executes original `ZRpc.RpcMethod<T>.Invoke` wrappers before patching, installs the
actual `RpcPackageInvokePatch` transpiler, compares results, disables/re-enables the
master switch, then unpatches and compares again. A fresh delegate's
eligible cache entry confirms that the actual patched original method reached the
production helper; a Harmony patch-info record alone is not treated as execution proof.

## Latest scheduler integration regression — 2026-11-07

The unchanged suite passed **479 assertions per original 1.0.21 client/server
target** against the final Debug DLL after the optional adaptive-window and detailed
scheduler-diagnostics integration. Both x64 Unity Mono processes completed normal
runtime cleanup and native exit **0**. Tested merged mod SHA-256:
`459E1299DF8F2EE4475E0A96B3954F88F53D8F5233420B22A43238F4ACC43605`.

Original RPC wrappers and actual Harmony detours were exercised again. The existing
`gpath.c` byte-array assembly warning remained, without a failure exit. The harness
also printed its existing synthetic timings during concurrent regression processes;
no new performance benefit is inferred from this rerun. Historical measurements and
their DLL hashes remain below. Test sources were unchanged; no live transport/gameplay ran.

## Historical fixed-on result — 2026-11-07

- Test build: 0 warnings/errors.
- Original Valheim 1.0.21 client b26249040 and dedicated server b26266951:
  **479 assertions passed per target**, normal Mono cleanup and native exit **0**.
- Tested merged mod SHA-256:
  `A2A5F8043DD43E70A200A616A02AE9F8C1FAF9BD0E4D5D21AC50F4BCF47F036A`.
- The fixture loads an old `RpcInvokeOptimization = false` entry before binding.
  It verifies that the setting field and bound config entry are absent, and the actual
  patched original wrapper still executes the eligible helper path.
- A fresh delegate also reaches that path with the scheduler, payload and compression
  sliders all at zero. Master off/re-enable, original fallback, argument/exception
  behavior and another Deserialize patch remain covered. The assertion count is lower
  because the obsolete local-option-off duplicate case suite was removed.

The existing benchmark still reports timing/allocation observations without thresholds.
In this validation run the two target processes ran concurrently. Full ZPackage wrapper
medians were 14.047 -> 8.038 ms for the client and 14.443 -> 8.156 ms for the server
(20,000 calls per sample, five samples). Both retained 1208 B/call. These observations
are not a measurement of incremental speedup over the previous build or in-game performance.
The earlier, separately recorded measurement details remain below with their old DLL hash.

## Historical initial RPC optimization result — 2026-11-07

- Test build: 0 warnings/errors.
- Original Valheim 1.0.21 client b26249040 and dedicated server b26266951:
  **576 assertions passed per target**, normal Mono cleanup and native exit **0**.
- Tested merged mod SHA-256:
  `D928F7518315D2AA64A5C17348567C99E9D26B6C427C70F9F963B4620C0D6AB0`.
- Original MVIDs: client `7ac23c58-e834-4776-b9c1-ae8a703440f1`, server
  `0c8e996c-a46e-4ffe-a553-04d51c157a54`. These identify inputs, not runtime allowlists.

The unchanged x64 host emits its existing `gpath.c` missing-filename assertion for
byte-array-loaded assemblies. Both processes still complete normal runtime cleanup
with exit 0; this message is retained in the run output.

## Coverage and limits

The harness creates handlers with runtime-emitted signatures using the **actual original
ZRpc/ZPackage types**, and accesses original private wrappers/fields without publicizing
or modifying a game DLL. Comparison includes handler trace/order, exception type and
nested exception chain, and outer package reader position.

- Exact static/instance handlers; replacement, nulling and restoration of an existing
  wrapper's `m_action`; original Register/re-registration behavior.
- Null RPC/package/handler, empty inner payload, missing/short/negative length header,
  truncated content, trailing data, nonzero reader position and a custom BinaryReader.
  In particular, the original short-content behavior is preserved rather than changed
  into a new packet-validation rule.
- Handler InvalidOperationException, EndOfStreamException and already-wrapped
  TargetInvocationException, distinct from errors raised while deserializing.
- Multicast order and stopping on an exception; contravariant handler signatures and
  delegate runtime types; a closed static delegate with its first argument bound.
- Other generic wrappers (`string`, `object`, `int`), exercising Mono generic code
  sharing and fallback rather than assuming a closed reference-type patch is isolated.
- Reentrant handler invocation and independently owned inner packages retained by a
  receiver across subsequent calls.
- Direct helper comparisons with invalid array lengths/types, null or unrelated wrapper
  objects, and handler exceptions.
- Original IL transformation, untouched input instructions and all-or-nothing fallback
  on a missing DynamicInvoke call, altered return shape or an earlier branch label.
- A second actual Harmony patch that replaces the result array from the original
  `ZRpc.Deserialize` still affects the invoked handler. This verifies that the optimization
  keeps the original deserialization call and its patches.

The production change only replaces the final DynamicInvoke dispatch for eligible
handlers. `GetParameters`, argument-list/array creation, `Deserialize` and `ReadPackage`
remain. These tests therefore do **not** claim package or argument-allocation reduction.
They compare exceptions at the wrapper boundary; they do not execute the logging and
error-return path in the complete `ZRpc.Update` receive loop.

No Plugin.Awake, Unity world, live Steam/PlayFab socket, real peer traffic, game shutdown,
or multiplayer gameplay was executed. Private-field access and actual Harmony execution
are validated in this isolated runtime; game-wide compatibility and performance remain
separate checks.

## Historical isolated timing and allocation observations

The following observations belong to the earlier `D928F751...` DLL identified above,
before removal of the individual RPC option.

Each row reports **20,000 invocations per sample, five samples after 2,000 warm-up calls
per sample**. The table uses median elapsed time, with min/max in brackets. Samples ran
sequentially in one process per original target. Ordering was original package/string/int,
patch installation, patched package/string/int, dispatch-only comparisons, and disabled
package. This is not a randomized game benchmark; time is reported without a pass/fail
threshold. The fixture handler performs only a counter increment during measurement.

| Path | Client original → patched ms | Server original → patched ms | Allocated bytes/call, original = patched |
| --- | --- | --- | --- |
| Full ZPackage wrapper | 13.890 [13.684–14.129] → 7.845 [7.819–8.099] | 13.824 [13.728–14.011] → 7.930 [7.768–8.492] | 1208 |
| String wrapper fallback | 11.086 [10.964–11.100] → 11.392 [11.315–11.615] | 11.274 [11.135–11.318] → 11.471 [11.406–11.536] | 240 |
| Int wrapper | 9.882 [9.767–9.910] → 9.833 [9.793–9.937] | 9.787 [9.687–9.938] → 9.836 [9.650–10.004] | 248 |
| Dispatch only, reused argument array: DynamicInvoke → typed helper | 6.718 [6.554–7.532] → 1.682 [1.677–1.887] | 6.751 [6.642–6.773] → 1.761 [1.755–1.799] | 0 |

With the master switch disabled after patch installation, full ZPackage wrapper medians
were 14.075 ms [13.910–14.126] for the client and 14.314 ms [13.931–14.479] for the server,
also 1208 B/call. The helper stays installed and returns through DynamicInvoke in this mode.

The measured target path is faster in this fixture and allocation counts are unchanged.
The shared string fallback incurs a small measured cost (approximately 1.7–2.8% of this
minimal wrapper benchmark); there is no demonstrated int-path regression beyond these
samples' variation. These are costs of the narrow dispatch boundary, not FPS, network
throughput or overall RPC-processing improvement estimates. Actual handler work and
payload size can dominate the saved dispatch time.

## Run

Build the product using its normal Debug deployment target, then run each original target
in a fresh process:

```powershell
dotnet build SkadiNet.sln -c Debug -p:DeployToGame=true
dotnet build tests/RpcInvoke/RpcInvoke.csproj -c Debug
$runner = 'C:/Users/blizz/RiderProjects/OverallPerformance/tools/MonoShutdownProbe/Invoke-Mono.ps1'
$test = 'C:/Users/blizz/RiderProjects/SkadiNet/tests/RpcInvoke/bin/Debug/net48/RpcInvoke.exe'
$dll = 'C:/Users/blizz/RiderProjects/SkadiNet/bin/Debug/net48/SkadiNet.dll'
$core = 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core'
$client = 'C:/Users/blizz/.codex/references/valheim/snapshots/client-b26249040-windows-x64-20261029T094619Z-depot-restored/original/valheim_Data/Managed'
$server = 'C:/Users/blizz/.codex/references/valheim/snapshots/dedicated-server-b26266951-windows-x64-20261029T094713Z-depot-restored/original/valheim_server_Data/Managed'
& $runner -Executable $test -ManagedArguments @($dll, $client, $core)
& $runner -Executable $test -ManagedArguments @($dll, $server, $core)
```

The test configuration is created beneath a unique temporary directory. Installed mod
configuration is neither loaded nor changed. All Harmony patches belong to the test's
own owner ID and are removed before the normal-exit checks.

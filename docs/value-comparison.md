# ZDO value comparison allocation reduction

Implemented and checked on 2026-11-10. This is always applied under `General.Enabled`; it adds no configuration or diagnostics setting.

`BinarySearchDictionary<int, T>.SetValue` boxes its new value when comparing an existing key. SkadiNet changes only that comparison for `float`, `Vector3`, `Quaternion`, `int` and `long`. The game's search, capacity growth, insertion, storage and changed/not-changed return value stay in place. New keys never pass through this comparison. Dictionaries with those exact types used by other mods are also affected; this is not restricted to individual ZDO-owned instances. Other key types, strings and byte arrays are untouched.

The typed `Equals` overload preserves the original semantics:

- Float NaNs compare equal; positive and negative zero compare equal. An equal update retains the old stored bits.
- `Vector3.Equals` uses exact component comparisons, so a NaN component does not compare equal. No Unity approximate operator is substituted.
- `Quaternion.Equals` uses component `float.Equals`, including its NaN behavior. No rotation-equivalence rule is introduced.
- Integer comparisons preserve their complete range.

This reduces temporary allocation. It does not suppress ZDO changes, modify packet contents, tune bandwidth or repair receive-side save marks. `ReceivedSaveDirtyPatch` owns the latter correction separately.

## Contracts and foreign hooks

The implementation resolves the original public closed dictionary methods and exact Equals overloads at installation. It checks normalized IL fingerprints of those relevant methods, then checks the comparison operands, stack shape, branch, labels and exception boundaries before replacing three IL instructions. Fingerprints exclude DLL hashes, MVIDs, assembly versions, metadata tokens, branch byte offsets and nops. Unknown behavior skips the affected type rather than disabling game networking or storage. The original DLLs are not publicized or rewritten on disk.

SetValue prefixes, postfixes and finalizers remain around the original body. If a foreign transpiler or IL manipulator is registered on a targeted SetValue, Harmony rebuilds with SkadiNet's comparison rewrite omitted. A later first-match transpiler therefore still receives a single original boxed comparison, regardless of its priority. Removing that body writer lets Harmony reapply the narrow rewrite. SkadiNet unpatches only its own owner.

Both Equals overloads have retained Harmony patch records. The comparison helper reads only their array lengths and the master flag; it does not reflect, enumerate the registry, gather statistics or cache values on each call. A foreign Equals hook selects the boxed fallback. Its open delegate is created once and called indirectly so a later object.Equals detour remains visible even after the fast and fallback paths were JITted. Turning the master switch off also uses this original boxed equality behavior. This fallback has a small gate/delegate overhead compared with an entirely unpatched dictionary.

The contract includes Harmony 2.9's retained patch-record behavior. Native detours outside Harmony, arbitrary changes to the optimizer's own helpers, DLL hot replacement and every possible Mono/platform combination are not claimed to be supported. A relevant-method fingerprint is a conservative known-contract check, not a proof that every rejected implementation behaves differently.

## Validation

[Harness](../tests/ValueComparison/Program.cs), [client log](../tests/ValueComparison/client-results.txt), [dedicated server log](../tests/ValueComparison/server-results.txt).

The final merged Debug `SkadiNet.dll` had SHA-256 `652085FACB2693D9DA0C07C3D313ED99F5DD2FA62EE95090E2C6D97605623FDE`. Each original Valheim 1.0.21 reference set passed **6,876 assertions**, with normal x64 Unity Mono cleanup and `NativeHostExit=0`:

- Client Steam build 26249040: utility MVID `49c4fb5e-a58a-4cd4-9618-2b01962d0598`.
- Dedicated server Steam build 26266951: utility MVID `ff89ef79-0cdd-4a98-8771-6cdb5687aa2a`.
- All five types together: existing/new keys, sorted insertion, bool result, stored bits, signed zeros, multiple NaN payloads, infinities and integer extremes.
- Actual original `ZDO.Set` execution: unchanged/changed revisions, client change queues, persistent/transient dirty chunks, and serialized bytes in both client/server roles. The existing allocation-reduced serializer was also installed concurrently and preserved the same results.
- String/byte-array values and a long-key dictionary remain unpatched with their original behavior.
- Master OFF/ON, shutdown and reinstall; preexisting/late wrapping and body-writing hooks; late object and typed Equals hooks; first-match transpilers at both first and last priorities; malformed/partial comparison rejection.

The standalone Mono process has no Unity world. The fixture replaces the identity-Euler input and its comparison used by Serialize, plus Application's persistent path for the unrelated Utils static initializer. The dictionary comparison, ZDO.Set/revision/dirty logic and package writers execute from untouched original assemblies. Native-call resolution warnings for those engine-only methods occur while Harmony prepares wrappers; the fixture prevents their execution, and both processes finish normally. These checks do not replace actual game/server or network-session validation.

Warm-up followed by five samples of 100,000 existing-key same-value calls, including the full production gate:

| Type | Original allocation | Enabled allocation | Server median original → enabled |
| --- | ---: | ---: | ---: |
| float | 2,400,000 B | 0 B | 0.809 → 0.796 ms |
| Vector3 | 3,200,000 B | 0 B | 1.040 → 0.839 ms |
| Quaternion | 3,200,000 B | 0 B | 1.263 → 1.052 ms |
| int | 2,400,000 B | 0 B | 0.756 → 0.729 ms |
| long | 2,400,000 B | 0 B | 0.745 → 0.717 ms |

Master OFF restored the original 24/32-byte boxing allocations. Timing is only a small isolated spot check; scalar CPU cost is approximately unchanged, while the main predictable benefit is allocation removal. These figures are not a real-server or FPS improvement estimate.

Reproduce with the existing x64 Mono runner, using either original Managed directory:

```powershell
dotnet build tests/ValueComparison/ValueComparison.csproj -c Debug
& C:/Users/blizz/RiderProjects/OverallPerformance/tools/MonoShutdownProbe/Invoke-Mono.ps1 `
  -Executable C:/Users/blizz/RiderProjects/SkadiNet/tests/ValueComparison/bin/Debug/net48/ValueComparison.exe `
  -ManagedArguments @(
    'C:/Users/blizz/RiderProjects/SkadiNet/bin/Debug/net48/SkadiNet.dll',
    'C:/Users/blizz/.codex/references/valheim/snapshots/client-b26249040-windows-x64-20261029T094619Z-depot-restored/original/valheim_Data/Managed',
    'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core')
```

The server directory is `C:/Users/blizz/.codex/references/valheim/snapshots/dedicated-server-b26266951-windows-x64-20261029T094713Z-depot-restored/original/valheim_server_Data/Managed`. Passing a fourth argument prints the relevant original method fingerprints without installing the feature.

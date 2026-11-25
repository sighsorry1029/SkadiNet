# Original ZDO reader checks

Build the fixture against the client originals for the game version being exercised. For 1.0.30 pass `-p:OriginalManaged="<1.0.30 client Managed directory>"` to the fixture build. The seven `ZDOExtraData.GetData` output containers changed type, so a 1.0.21 fixture binary cannot read the 1.0.30 state. The same source checks the output by count, index, key and value on both versions. Reader integration expects the legacy writer detour on 1.0.21 and the game's cached writers on 1.0.30.

2026-11-10: **1,776 assertions passed per target**, untouched Valheim 1.0.21 client b26249040 and dedicated server b26266951, on the isolated x64 Unity Mono host. Both returned after normal runtime cleanup with `NativeHostExit=0`. No engine function stubs were needed for these Deserialize checks.

Final merged and installed SkadiNet SHA-256:
`66F4515B12705651450841AFA0B8438917A8CED68E87326A2A28C80FEB6965E9`.

Client MVID `7ac23c58-e834-4776-b9c1-ae8a703440f1`; server MVID `0c8e996c-a46e-4ffe-a553-04d51c157a54`. These identify test inputs, not execution allowlists. The fixture compiles against the original client DLL and loads the selected original target in a fresh process; the product continues to use reflection, without a publicized game reference.

## Coverage

- Compare unpatched original Deserialize with the optimized method across all 256 low flag combinations, header flags, rotation, seven field types, connections, UTF-8 and empty strings/arrays, NaN/infinity/signed zero, repeated keys, counts 0/1/254/255/256/511, and preexisting data.
- Compare exact resulting state, exception type/message and consumed input position for every truncation point in a mixed packet. Partial writes to existing ZDO state remain identical.
- Inject failing BinaryReader reads and nest a different Deserialize call during a read. Neither package nor UID/value state is shared by the product's adapters. Preserve null-package behavior.
- Install a first-match foreign target transpiler after the optimized body has run; retain its effect and restore optimization after removal.
- Install late ZPackage.ReadInt and ZDOExtraData.Add hooks; assert full read trace and setter call count remain visible through the compiled typed adapters.
- Detect existing and late float/string/unknown-object ReadData generic hooks, including initially empty Harmony records. Retain original helper behavior, then resume after unpatch.
- Reject changed helper IL, callback, constructor, partial seven-reader mapping, branch into a removed stack region, and exception regions atomically.
- Check master OFF/ON, shutdown/unpatch and explicit clean reinstall.

The existing SerializeWriters suite was also run against this final DLL: **81 assertions per role passed**, normal cleanup exit 0. Its established identity-Euler/comparison fixtures and unresolved Unity quaternion internal-call warning remain documented in [SerializeWriters](../SerializeWriters/README.md). They are not needed by the new reader suite. Saved outputs from this run are `bin/Debug/net48/server-result.txt`, `writer-client-result.txt` and `writer-server-result.txt`.

## Allocation and timing observations

Median of three paired runs, **20,000 calls** per mode, 300 warmups, alternating mode order. The package and target ZDO are reused. Master OFF selects the original body through the same installed detour. Measurements are isolated microbenchmarks; elapsed time has no pass/fail threshold and does not predict whole-game frame time or bandwidth.

| Payload | Bytes/call OFF → ON | Client ms OFF → ON | Server ms OFF → ON |
| --- | --- | --- | --- |
| Empty | 0 → 0 | 0.44 → 0.81 | 0.46 → 0.83 |
| Connection only | 1,816 → 24 | 4.01 → 3.20 | 3.92 → 3.02 |
| One integer | 1,792 → 0 | 4.45 → 3.28 | 4.25 → 3.25 |
| All seven types | 1,864 → 72 | 18.91 → 17.30 | 18.68 → 17.16 |
| 511 integers | 1,792 → 0 | 530.98 → 513.51 | 529.83 → 519.44 |

The extra-data branch avoids fourteen delegate allocations, **1,792 bytes/call on this Mono runtime**. Connection/string/array payload allocation remains. Empty packets never allocated those delegates and pay approximately 19 ns here for the compatibility gate. No claim of zero allocation for every Deserialize shape is made.

## Reproduce

```powershell
dotnet build SkadiNet.sln -c Debug -p:DeployToGame=true
dotnet build tests/DeserializeReaders/DeserializeReaders.csproj -c Debug
& C:/Users/blizz/RiderProjects/OverallPerformance/tools/MonoShutdownProbe/Invoke-Mono.ps1 `
  -Executable C:/Users/blizz/RiderProjects/SkadiNet/tests/DeserializeReaders/bin/Debug/net48/DeserializeReaders.exe `
  -ManagedArguments @(
    'C:/Users/blizz/RiderProjects/SkadiNet/bin/Debug/net48/SkadiNet.dll',
    '<original client or dedicated-server Managed directory>',
    'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core'
  )
```

An additional `fingerprints` argument prints only the normalized relevant ReadData helper fingerprint. No game DLL is rewritten. No Unity world, actual client/server connection, crossplay session, transport or live load was tested.

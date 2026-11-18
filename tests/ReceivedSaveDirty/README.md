# Received persistent ZDO save regression

The test loads the final merged `SkadiNet.dll`, installs the actual `ReceivedSaveDirtyPatch` and `DeserializeReaderOptimization`, then runs original game methods against in-memory manager/peer/ZDO fixtures. Nothing publicizes or rewrites the original game DLL on disk.

2026-11-10 results: **56 assertions on each original**, `NativeHostExit=0` after normal Mono cleanup. See [client output](client-results.txt), [dedicated output](server-results.txt), and [implementation scope](../../docs/received-save-dirty.md).

| Role | Original assembly SHA-256 | MVID |
| --- | --- | --- |
| Client 1.0.21 b26249040 | `9F959C0396EC4240D47FCBE5D0D062C428CC627244506DB5EA567F9D77B2B769` | `7ac23c58-e834-4776-b9c1-ae8a703440f1` |
| Dedicated 1.0.21 b26266951 | `648F3F8ED7B44C3D3CD612ACD782743D9E03AF7E60B7FE72D5827523E95505FD` | `0c8e996c-a46e-4ffe-a553-04d51c157a54` |

## Run

From `C:/Users/blizz/RiderProjects/SkadiNet`, with the product Debug DLL already built:

```powershell
dotnet build tests/ReceivedSaveDirty/ReceivedSaveDirty.csproj -c Debug
$managed = 'C:/Users/blizz/.codex/references/valheim/snapshots/client-b26249040-windows-x64-20261029T094619Z-depot-restored/original/valheim_Data/Managed'
$core = 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core'
& '../OverallPerformance/tools/MonoShutdownProbe/Invoke-Mono.ps1' `
  -Executable 'tests/ReceivedSaveDirty/bin/Debug/net48/ReceivedSaveDirty.exe' `
  -ManagedArguments @((Resolve-Path 'bin/Debug/net48/SkadiNet.dll').Path, $managed, $core)
```

For the dedicated original, replace `$managed` with:

```text
C:/Users/blizz/.codex/references/valheim/snapshots/dedicated-server-b26266951-windows-x64-20261029T094713Z-depot-restored/original/valheim_server_Data/Managed
```

The same compiled test runs against both originals through `AssemblyResolve`. An optional fourth argument prints the relevant normalized original-method fingerprints and receive callsite window without installing product patches. The test executable itself is not a game plugin and does not deploy or produce a release package.

## Fixtures and limits

- Actual original `RPC_ZDOData`, `Deserialize` (with the real product reader optimization), `CreateNewZDO`, pooled `Get/Init/Initialize`, `GetSaveClonePerChunk`, dirty APIs, `BeginSave`, `EndSave`, `UpdateSaveState`, sector/portal and destruction-queue paths execute.
- Managed instances are created without Unity scene constructors. Known peer dictionaries and already-saved ordinary/portal `ChunkSaveMapping` entries are initialized explicitly.
- The pool receives vacant uninitialized ZDO shells, with prefab `-1` and UID `None`, before new-object tests. This avoids only the constructor's engine-native identity quaternion conversion. Actual pool acquisition and initialization are not patched.
- Clock and Unity object offset internal calls are supplied. Application path and informational logging are short-circuited with harness-owned Harmony patches. The unexecuted `Application.persistentDataPath` native tail emits an engine-host warning when Harmony compiles it; the getter body is skipped. Both runs complete their actual receive/save-selection assertions and exit normally.
- No network connection, file/world save, world load/restart or actual server session is performed. The test does not assert Unity engine initialization or past disk data recovery. It specifically distinguishes preserved persistent→nonpersistent behavior from the persistent-receive omission that is fixed.

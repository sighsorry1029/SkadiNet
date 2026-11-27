# Received persistent ZDO save regression

The test loads the final merged `SkadiNet.dll`, installs `ClientStutterGuardZdoDataPatch` under the production Harmony owner and then installs `DeserializeReaderOptimization` and `ReceivedSaveDirtyPatch`. It runs original game methods against in-memory manager/peer/ZDO fixtures. Nothing publicizes or rewrites the original game DLL on disk.

2026-11-25 results were **63 assertions on each original** below, with `NativeHostExit=0` after normal Mono cleanup. Checks include normal startup order, late installation, other methods and owners, duplicate registration, feature reinstall and observer survival after marker shutdown. The archived 2026-11-10 outputs covered the earlier 56 assertions on 1.0.21. [Earlier client output](client-results.txt) · [Earlier dedicated output](server-results.txt) · [Implementation scope](../../docs/received-save-dirty.md)

| Role | Original assembly SHA-256 | MVID |
| --- | --- | --- |
| Client 1.0.21 b26249040 | `9F959C0396EC4240D47FCBE5D0D062C428CC627244506DB5EA567F9D77B2B769` | `7ac23c58-e834-4776-b9c1-ae8a703440f1` |
| Dedicated 1.0.21 b26266951 | `648F3F8ED7B44C3D3CD612ACD782743D9E03AF7E60B7FE72D5827523E95505FD` | `0c8e996c-a46e-4ffe-a553-04d51c157a54` |
| Client 1.0.30 b26870846 | `9B7EEDA2705790B33BB66DD0F092D65EB24F73333B061648A186BD687F534CA4` | `a2f76046-af62-4aea-931a-bc5736631f5e` |
| Dedicated 1.0.30 b26870897 | `4299A2E2C22CBDBE52C1985E20319CB6F7C602945EDCC703AC48E4C153BA2373` | `e755df15-c785-47c8-b3c9-b1fdbc96f1b9` |

## Run

Append `--mods <CraftFrom.dll> <PortalRules.dll> <CreatureManager.dll>` after the three normal managed arguments to run the optional integration checks with release DLLs. The fixture installs the real receive and Deserialize hooks, supplies a test peer, and checks sender scope, exception cleanup, save admission, CraftFrom's payload digest and revisions, and CreatureManager's observed health change with either reader body. No external DLLs are required to build the harness or the product.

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

The same compiled test runs against all four originals through `AssemblyResolve`. For 1.0.30, set `$managed` to the corresponding snapshot's original client or dedicated server Managed directory. An optional fourth argument prints the relevant normalized original-method fingerprints and receive callsite window without installing product patches. The test executable itself is not a game plugin and does not deploy or produce a release package.

## Fixtures and limits

- Actual original `RPC_ZDOData`, `Deserialize` (with the real product reader optimization), `CreateNewZDO`, pooled `Get/Init/Initialize`, `GetSaveClonePerChunk`, dirty APIs, `BeginSave`, `EndSave`, `UpdateSaveState`, sector/portal and destruction-queue paths execute.
- Managed instances are created without Unity scene constructors. Known peer dictionaries and already-saved ordinary/portal `ChunkSaveMapping` entries are initialized explicitly.
- The pool receives vacant uninitialized ZDO shells, with prefab `-1` and UID `None`, before new-object tests. This avoids only the constructor's engine-native identity quaternion conversion. Actual pool acquisition and initialization are not patched.
- Clock and Unity object offset internal calls are supplied. The 1.0.30 ZDO static initializer also requests Euler angles for the identity quaternion. The fixture supplies zero angles and fails if any other rotation reaches that native call. Application path and informational logging are short-circuited with harness-owned Harmony patches. The unexecuted `Application.persistentDataPath` native tail emits an engine-host warning when Harmony compiles it.
- No network connection, file/world save, world load/restart or actual server session is performed. The test does not assert Unity engine initialization or past disk data recovery. It specifically distinguishes preserved persistent→nonpersistent behavior from the persistent-receive omission that is fixed.

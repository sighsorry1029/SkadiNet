# Compression buffer checks

2026-11-06. This isolated net48 executable links the production `ZPackageTools.cs`
and `ReflectionDelegateFactory.cs` sources. It loads the selected **original** game
assembly at runtime and executes its real `ZPackage` constructors, readers and
writers. It does not publicize any game DLL, start Valheim, install Harmony detours,
or connect a socket. The only fixture configuration is a 64-byte compression
threshold and a 0.95 useful-ratio threshold; the production config policy is not
reimplemented or changed by these tests.

## Reproduction

From the SkadiNet project directory:

```powershell
dotnet build tests/CompressionBuffers/CompressionBuffers.csproj -c Debug
& tests/CompressionBuffers/bin/Debug/net48/CompressionBuffers.exe 'C:/Users/blizz/.codex/references/valheim/snapshots/client-b26249040-windows-x64-20261029T094619Z-depot-restored/original/valheim_Data/Managed' 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core'
& tests/CompressionBuffers/bin/Debug/net48/CompressionBuffers.exe 'C:/Users/blizz/.codex/references/valheim/snapshots/dedicated-server-b26266951-windows-x64-20261029T094713Z-depot-restored/original/valheim_server_Data/Managed' 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core'
```

Use a fresh executable process for each original target. `GameManaged` and
`BepCore` can override the build reference folders. The command-line Managed
directory selects the actual original game assembly loaded in that process.

## Observed result

- Test build: **0 warnings, 0 errors**.
- Valheim 1.0.21 client (build 26249040): **92 assertions passed**, exit 0.
- Valheim 1.0.21 dedicated server (build 26266951): **92 assertions passed**, exit 0.
- Client assembly MVID: `7ac23c58-e834-4776-b9c1-ae8a703440f1`.
- Server assembly MVID: `0c8e996c-a46e-4ffe-a553-04d51c157a54`.

MVIDs identify the tested originals; they are not runtime admission checks.

## Covered boundaries

- Identical compressed wire bytes to the previous codec for six payload sizes,
  including the 1MiB growth boundary and multi-megabyte payloads.
- Original private-field access with no changed visibility; normal buffers and
  nonzero array-segment offsets preserve the correct count and content.
- Source send/receive positions are preserved, including malformed packet failures.
- Final wrapper and received package buffers are independently owned. Modifying an
  input afterward cannot change previously returned data.
- Plain, already-compressed, below-threshold and unhelpfully compressed packets
  retain their bypass behavior.
- Custom reader/writer, non-exposable stream and unavailable-accessor fallbacks.
- Invalid protocol/algorithm, impossible lengths, short/oversized output and invalid
  deflate data fail without publishing a partially filled output package.
- Partial stream reads across growth boundaries are handled, and the overflow
  check consumes only one byte beyond the declared uncompressed size.
- A tiny malformed input claiming 64MiB does not allocate the full declared output:
  output starts at at most 1MiB and expands only after another byte arrives.
- Reentrant compression from a custom writer and 80 concurrent independent round
  trips do not share scratch/package state.

## Implementation scope and remaining validation

The normal send path borrows a readable package segment synchronously, writes the
Deflate result into a call-local stream, then copies that segment directly into
the final independently owned wrapper. It avoids the previous input `GetArray`
and compressed-result `ToArray` copies. The normal receive path reads the frame's
compressed segment and fills the final package's own stream directly, removing
the 81,920-byte scratch array, intermediate output stream and final `ToArray` /
`ZPackage(byte[])` copy chain. It retains the existing 64MiB output limit, exact
uncompressed-size validation and protocol 1 envelope.

This change does not introduce a global package pool or reuse buffers retained by
the transport/receiver. Temporary Deflate state and the final package still allocate.
It runs inside SkadiNet's existing negotiated compression feature, currently on
the Steam socket path. It does not add a PlayFab compression protocol.

These results are managed serialization/ownership checks, not Unity Mono detour,
live Steam/PlayFab, multiplayer throughput, frame-time or GC benchmark results.

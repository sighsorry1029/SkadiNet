# Vendored ServerSync

- Baseline: `valheim-1.0.7-r1`, Windows Valheim 1.0.7 client b25185596 / dedicated b25185644.
- Upstream: https://github.com/blaxxun-boop/ServerSync/tree/c57c2aa54e07cdcc7630d6068699ea781622323e
- Local source, original inputs, reproducible build and verification: `C:\Users\blizz\.codex\references\valheim\integrations\serversync\versions\valheim-1.0.7-r1`.
- Fixed artifact: `lib/net48/ServerSync.dll` from that baseline's manifest.
- SHA-256: `B4DD786997F4E90D770F09EF3E9D64154754FE7E8EDFB4841795751895B35846`.
- Previous SkadiNet input matched the baseline exactly: `166956302A294E224474B26F4C7D58409084AD3F48BD0AF1FEB7551F229C8F60`.
- Assembly identity remains `ServerSync, Version=1.0.0.0`; file version is `1.0.0.1`. License: [MIT-0](ServerSync.LICENSE.txt).

The source was rebuilt against original, non-publicized game assemblies. It compiles
`ZRoutedRpc.Everybody` as a constant, uses the equivalent public `ZNet.IsAdmin(string)`
check, and buffers PlayerList/HistoricalPlayerList/AdminList/NetTime behind PeerInfo
during initial configuration transfer. Existing configuration identifiers, wire format,
version checks and permission policy remain unchanged.

The replacement preserves all 73 public/protected API entries. The original client and
server static checks pass (1,193 direct references, 12 Harmony patch methods, 15 known
reflection targets, 17 ISocket methods per target). Six dynamic/runtime review summaries
remain in the verifier report; these are not claims of complete runtime compatibility.

SkadiNet continues to reference this repository-relative DLL and internalize it through
ILRepack. The build does not read a global latest DLL, patch this DLL again, or install
ServerSync as a separate plugin. Verify the final merged SkadiNet DLL as well as this input.
Unity/Mono, Steam/PlayFab login, multiple embedded ServerSync copies, administrator
changes and disconnect/reconnect still require actual game verification.

# Received persistent ZDO save marking

Implemented 2026-11-10 in `Zdo/ReceivedSaveDirtyPatch.cs`.

`ZDOMan.RPC_ZDOData` can accept a new revision for an already-saved object without marking its save chunk dirty. With the original Valheim 1.0.21 and 1.0.30 Windows client and dedicated server methods, a fixed-position remote-owned object's value changes in memory while the original `GetSaveClonePerChunk` omits it. An already-registered portal has the equivalent omission in the separate portal save list. Other changes in the same chunk can mask the problem.

SkadiNet inserts one call immediately after each successful `ZDO.Deserialize` inside that receive handler. On a server, if the resulting object is persistent, it calls the original public `SetDirtySector(ZDO)` and, for a current portal prefab, `SetDirtyPortals()`. The original APIs select the correct normal/during-save bucket; original `EndSave`/`UpdateSaveState` retain work for the following save. The fix adds save eligibility, not immediate disk I/O or a new save format.

The marker uses the receiver's manager and the exact accepted ZDO local. Peer validation, revision rejection, owner changes, position processing, `Deserialize`, `AddIfPortal`, tombstone ownership and destruction scheduling remain in their original order. A failed `Deserialize` does not reach the new marker. If a later object or the packet terminator fails, earlier successfully received objects are already marked.

This is enabled with the existing General `Enabled` setting. There is no new setting and no relationship to scheduler throughput, diagnostics or adaptive send windows. A normal client receives no additional save work.

## Access and compatibility

The product has no direct game assembly compile reference. Game members are resolved once with reflection and checked against original metadata. The hot path uses a cached delegate composed only of public APIs; it does not mutate private save fields or temporarily change the object's persistence. There is no per-packet reflection, field comparison, serialization or whole-world scan.

The checked contract covers the original receiver, public dirty methods and their bucket-writing helpers, persistent/prefab getters and server/portal registry getters. `CandidateCacheContract.Fingerprint` normalizes member/type signatures, branch targets, opcodes and locals, excluding metadata tokens, byte offsets, assembly versions and MVID. Both roles on 1.0.21 and 1.0.30 share these method fingerprints. The transpiler additionally requires the single `Deserialize`/`AddIfPortal` sequence and preserves original labels and exception boundaries. A changed original contract or missing boundary skips only this feature.

The marker accepts a single `ClientStutterGuardZdoDataPatch.Prefix(object[])` registered by the SkadiNet plugin. This observer returns immediately on servers. On clients it reads packet size to set the stutter window. It leaves the packet cursor, data and original handler control flow intact. Registering this observer before the marker is the plugin's normal startup order.

CraftFrom's receive-depth scope and PortalRules' authenticated sender scope may wrap the receiver independently or together. Each needs its reviewed prefix and exception-preserving finalizer under the expected owner. The check covers method bodies, argument binding, thread-local fields and PortalRules' context helpers. External versions and whole-assembly hashes are not gates. Foreign transpilers, IL manipulators, postfixes, unknown or incomplete wrappers still suspend marking. HarmonyX hook array replacements invalidate the cached decision. An install skipped due to an early incompatible hook needs an explicit reinstall or restart. Marker shutdown removes only its own transpiler. A failure in the added API delegate disables the addition and logs once. Runtime DLL replacement is unsupported.

There is no hook on `ZDO.Deserialize`. Existing `DeserializeReaderOptimization` retains its full foreign-hook protection and remains active with this fix. Normal dirty APIs remain real calls, so their installed hooks are not bypassed.

## Scope boundaries

- Covered: objects that are persistent after a successful accepted receive, including existing/new ordinary objects, existing/new portals, and nonpersistent→persistent changes.
- **Persistent→nonpersistent is deliberately not a disk-removal policy fix.** The original setter changes a bit and `SetDirtySector` skips a currently nonpersistent object. Ordinary chunk selection excludes nonpersistent objects only when that chunk is otherwise selected; portal selection has separate membership rules and does not filter persistence. This patch preserves those behaviors. It does not remove portal entries, force rewrite old saved objects, temporarily toggle persistence or call private dirty helpers.
- Original partial packet mutation/revision-before-deserialization behavior remains unchanged. No rollback, new trust policy or protocol changes are introduced.
- Whole-world historical data recovery and end-to-end save/reload correctness are not claimed.

## Validation

The original-DLL harness passed **63 assertions on each of four originals** from 1.0.21 and 1.0.30, with normal x64 Unity Mono cleanup and exit 0. It runs the merged product stutter prefix, receive marker and reader optimization together with original receive, pool creation, save-candidate selection and save-state methods. [Harness details](../tests/ReceivedSaveDirty/README.md)

Coverage includes fixed-position existing data, ordinary/portal new objects, persistence boundaries, same/lower revisions, owner-only stale updates, unknown peers, client/server roles, same/cross-sector movement, tombstones, save success/failure handoff, first/later object and outer-packet truncation, unchanged packet bytes, early/late foreign hooks, malformed callsite fallback, master disable and shutdown. The unmodified receiver's omission is reproduced before installing the feature.

The harness provides managed fixtures and substitutes only engine environment boundaries described in its README. It does not start Valheim, connect sockets, save a world to disk or reload it. Testing a remote-owned update followed by save/restart in a disposable real world remains a separate end-to-end check.

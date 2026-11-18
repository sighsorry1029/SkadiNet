# Batch-local raw candidate reuse

Implemented 2026-11-07 following the ValheimEnhancedEdition/BatchRenderer review. This is a new narrow SkadiNet implementation of the change-invalidation idea; neither external mod is required or embedded.

## Behavior and admission

The existing server scheduler calls `BeginBatch` with the actual planned cursor and peer-count bound, then `EndBatch` in its `finally`. Reuse follows `Enabled` and nonzero `SchedulerThroughput`; it does not require `SchedulerDiagnostics` or the experimental automatic send window. A one-peer batch and calls outside a scheduled server batch keep original gathering.

Before taking any snapshots, a bounded preflight examines at most 32 scheduled peers. Cached field accessors read their current reference position and complete simulation distance, and the original pure `GetZone` computes the zone. Only keys planned at least twice are admitted, up to four distinct keys. There is no transport query or per-ZDO scan in this preflight. Queue rejection or the existing soft time budget can still prevent a later matching peer from being sent, so admission does not guarantee a hit. A position/distance change after preflight uses the actual query's key; an unplanned key simply falls back.

An admitted original `FindSectorObjects` call captures raw near/distant results before the caller's dungeon filter. A hit copies those lists into the original, empty scratch lists and restores the original visited-sector scratch set. Order and duplicates are preserved. The key includes manager identity, zone, all simulation-distance fields, ZoneSystem identity and its zone size. Only the exact original near/distant scratch list references qualify.

Per-peer `ShouldSend`, current owner/data revisions, distance/time sorting, the fewer-than-ten near-candidate condition, forced sends, invalid-sector bookkeeping, serialization and RPC delivery remain in original code. Lists contain live ZDO references, not frozen object state or final packets. The `CreateSyncList` call anchor is unchanged, so existing dungeon filtering and detailed gather/sort timing keep their order. `rawGather` includes cache checks/copies when enabled; it is not a pure original-ring traversal measurement.

## Invalidation and bounds

Original sector insertion/removal, portal insertion/destruction, loading/reset/shutdown, `Distant` assignment, ZDO initialization/reset and `GetPortals` invalidate the generation. Entry plus exception finalizers keep reuse disabled for the whole mutation, including callbacks. Nested batches or reentrant gathering deactivate reuse for the rest of that batch. Pool reset/reinitialization therefore invalidates old object identities before reuse.

There are at most four entries, each holding at most 8,192 candidate references and 2,048 visited indices. Over-limit results use original gathering without retention. End-of-batch, errors and shutdown clear object/manager/ZoneSystem references. List backing arrays are reused; alternating large near/distant results can retain about 544 KiB plus array/object overhead on x64. These are upper bounds, not a claim that every server benefits from that allocation.

This remains a synchronous game-main-thread optimization. It does not make Valheim's world collections thread-safe. Direct external writes through previously retained portal dictionary/list references, reflection writes that bypass game mutation methods, non-Harmony detours and runtime DLL replacement are outside the detection contract. Calling `GetPortals` during a batch invalidates reuse, but cannot revoke references obtained earlier.

## Contract and failure scope

Startup checks original metadata/access levels and narrowly normalized IL for the raw gather, its read helpers and key/preflight helpers. Fingerprints exclude metadata tokens, MVID, assembly versions, byte branch offsets and nops; branch targets are normalized to instruction ordinals. These are conservative relevant-method checks, not proof of semantic equivalence or whole-DLL allowlists. An unknown relevant body disables only this optimization. Mutation methods have explicit signature checks and their complete execution is surrounded by invalidation; future game changes introducing new mutation entry points require review.

Existing related Harmony patches prevent installation. Cached live HarmonyX PatchInfo arrays also detect late related hooks; reuse stops before skipping the original query. Only this module's exact patch objects are accepted. Its own dedicated owner is removed at shutdown. Cleanup failure leaves helpers inactive and is logged without blocking other SkadiNet modules' cleanup. There is no recurring reflection/IL scan, per-object timer or diagnostic-driven controller.

## Validation scope

The isolated checks use the untouched Valheim 1.0.21 Windows client b26249040 and dedicated server b26266951 DLLs. Original metadata and actual Harmony detours are checked under x64 Unity Mono. Minimal managed fixtures substitute the unavailable Unity environment path; no game DLL is publicized or installed over the game original. See [reproducible tests and results](../tests/CandidateCache/README.md).

The final candidate-cache harness passed 62 checks per original client/server with normal Mono exit 0. Normalized-IL checks accepted unrelated version/MVID/token/NOP/branch-width changes and rejected changes to gathering, distant filtering and peer reference-position semantics.

Synthetic timing compares repeated and distributed queries, including first snapshots and batch admission. It is used to reject unnecessary copying for distributed peers, not to claim FPS, ping, bandwidth or real-server gains. First-use compilation/allocation, actual queued peers, terrain/object distributions, other mods and time-budget stops differ in a real server. Full game startup, world streaming and live multiplayer performance remain untested.

Final Debug build and deployment completed with zero warnings/errors. Merged and installed SkadiNet DLL SHA-256: `37A554F0C2F2D011F411959FE129289FB167ED4F85041CC7D37C4019FE0F4707`. On each original client/server input, existing Scheduler tests passed 289 assertions and SchedulerDiagnostics passed 42 under x64 Unity Mono, with normal native host exit 0. Compatibility passed 356 assertions per input under desktop CLR. The optional Mono run of Compatibility reached a missing native `MonoPosixHelper` compression dependency, so its successful CLR result is not reported as a Mono compression test. No release ZIP, version bump or publishing was performed.

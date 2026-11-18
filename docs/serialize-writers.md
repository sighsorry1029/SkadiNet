# ZDO serialization writer allocation reduction

2026-11-07. This built-in optimization follows `Enabled`, independently of the scheduler slider, diagnostics and adaptive window. Packet format, negotiation and per-peer bookkeeping are unchanged.

`ZDO.Serialize` still executes its original `GetData` call and retains all seven List snapshots, flags, connection data, ordering and header writes. Only the captured package object and seven temporary writer delegates are removed. Each typed writer is compiled once at initialization, receives its package explicitly and calls the actual `ZPackage.WriteNumItems` and `Write` overloads. List enumeration, version checks, disposal, exception and partial-write behavior remain intact. There is no global current package, per-package delegate cache, list pool or shared serialized body.

An initial implementation used cached key/value delegates inside each loop; that added per-item cost to large lists and was replaced before adoption by complete generated loops with direct package calls. The original snapshots remain intentionally allocated: live dictionaries would change mutation and reentrancy behavior.

## Contract and fallback

Initialization checks Serialize's capture layout, every removed capture use, callback constructions/bodies and capture constructor. The generic `WriteData<float>` body uses the existing normalized IL fingerprint utility; the generic definition supplies the same body for every type. Whole DLL versions, hashes, MVIDs, metadata tokens and branch offsets are not acceptance gates. Original private metadata is read through cached reflection; the product has no new game assembly compile reference or publicizer.

Each Serialize entry checks live Harmony records for Serialize, the skipped constructor/callbacks, WriteData and all registered closed WriteData instantiations. Unknown reference types are included because Mono can share generic native code. Preexisting related hooks prevent installation; later hooks select the original path, and removing them permits optimization again. A later Serialize patch makes Harmony rebuild a single original body for foreign transpilers, so first-match edits cannot affect only an unused optimized copy. Actual package writes remain executed and their hooks are supported.

New generic instantiations are detected using the count of HarmonyX's private `PatchManager.PatchInfos` dictionary. The tested implementation retains empty records after unpatch. The field type and normalized `ToPatchInfo`, `GetPatchInfo`, and `GetPatchedMethods` bodies are checked, and hooks on those methods are watched too. Unknown implementations disable this optimization. New registry entries trigger a public snapshot once; stable calls use cached records/live patch arrays, without a global scan or reflection search. Supported boundaries are normal Harmony registration/unpatch between calls. Concurrent patch mutation during Serialize, direct private-registry mutation, detours outside Harmony and live DLL replacement are outside the contract.

Master OFF uses the retained original body. Contract/hook failures affect only this optimization, leaving ordinary serialization and other SkadiNet features active. Shutdown deactivates the guard before removing its own Harmony owner.

## Validation and tradeoff

[Original-DLL checks](../tests/SerializeWriters/README.md) passed 81 assertions per untouched Valheim 1.0.21 client/server target under x64 Unity Mono, with normal shutdown. Coverage includes exact bytes, large counts, partial writes/exceptions, reentrancy, mutation, early/late foreign hooks and late package-write argument traces. Live multiplayer and Unity-world performance have not been measured.

On this x64 runtime, empty bodies save 24 allocated bytes and extra-data processing saves 920 bytes (one capture plus seven delegates). Paired master OFF/ON measurements leave roughly 20 ns extra per empty call for compatibility checks; recorded nonempty sparse, full-type and large integer samples were faster. These are isolated serializer measurements, not server FPS or throughput claims. Snapshot allocations and packet contents remain.

Common serialization-result reuse, list pooling, VEE FarNet/protocol changes and RPC routing are outside this change.

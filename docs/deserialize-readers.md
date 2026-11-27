# Allocation-reduced ZDO deserialization

Implemented 2026-11-10 after the FiresFixes 0.1.97 review. This is a narrow counterpart to the existing Serialize writer optimization, not a new network protocol, cache of received values, or automatic send-window policy.

`ZDO.Deserialize` constructs seven package-reader and seven static setter delegates when its extra-data branch executes. SkadiNet now removes only those callback constructions and routes each verified typed call to a loop prepared once at startup. The original flag decoding, connection handling, rotation, `ReadNumItems`, `Reserve`, typed package readers and `ZDOExtraData.Add` calls remain in their original order. Package, UID, count, key and value are per-call locals; nested calls and exceptions do not share a buffer or pending state.

No new setting is added. The optimization follows the existing `General.Enabled` master switch. It does not depend on SchedulerThroughput, AdaptiveSendWindow or SchedulerDiagnostics and does not change save dirty/revision policy.

## Contract and fallback

- Resolve original public helper/reader/setter signatures without adding a publicized game assembly reference.
- Require all seven reader/setter constructions to match, with no branch into removed instructions or unsupported exception region. A mismatch leaves the entire supplied body unchanged.
- Validate the replaced ReadData helper's normalized method IL. Whole DLL hash, MVID and version are not execution gates.
- Retain the original body for master OFF and relevant foreign helper hooks. Watch both the generic definition and existing/new closed generic patch records, including reference-type instantiations that Mono can share.
- Outer Harmony prefixes and postfixes on Deserialize execute around either body, including their own skip decisions and state. No external mod names or versions are required. A target finalizer, IL manipulator or foreign transpiler selects a single original body; this preserves exception inspection and avoids a first-match transpiler editing only an inactive duplicate. The writer and the generic helper watch keep their original strict policy.
- Continue calling package readers, Reserve and Add directly; their hooks remain effective. Installation failure removes only this feature's Harmony owner and leaves normal receiving active.

The compatibility registry uses the same narrowly validated HarmonyX retained-record contract as the existing writer optimization. Dictionary count changes trigger rescans; steady-state calls inspect retained patch arrays without allocating or logging. Cache contents contain only type/method metadata and delegates, never world objects or received values.

## Validation

[Original Mono reader checks](../tests/DeserializeReaders/README.md) passed 1,776 assertions for each preserved original 1.0.21 client/server target. The existing writer suite passed 81 per role. Debug compilation and ServerSync merge succeeded with no warnings/errors; the final DLL was copied by the existing DeployToGame target and source/destination SHA-256 matched.

This validates isolated original-method behavior and allocation reduction. Unity world execution, real traffic, client/server installation combinations and whole-game performance remain untested. The wider FiresFixes candidates—numeric SetValue boxing, receive/save dirty correction, long-lived caches and scheduling policy changes—are not part of this patch.

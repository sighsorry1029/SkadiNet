# Value comparison checks

The final merged SkadiNet DLL passes **6,876 assertions per original role**, Valheim 1.0.21 client b26249040 and dedicated server b26266951, under the isolated x64 Unity Mono host. Both processes finish normal runtime cleanup with exit 0.

See [implementation, coverage, fixture limits and reproduction commands](../../docs/value-comparison.md). Saved outputs: [client](client-results.txt), [server](server-results.txt).

The tests exercise original dictionary and ZDO.Set/revision/dirty/serialization behavior, the product's master switch and foreign-hook fallback. Original game assemblies are not publicized or rewritten. Actual Unity gameplay and server sessions are outside this harness.

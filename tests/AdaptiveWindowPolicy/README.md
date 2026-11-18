# Adaptive send-window policy checks

This console harness links the production `AdaptiveWindowPolicy.cs` and supplies
deterministic transport observations. It does not load the game, Steam native APIs,
or Harmony. The tiny observation fixture duplicates the value-only sampler contract;
the transport sampler has its own tests.

2026-11-07: 322 deterministic assertions passed; Debug build had 0 warnings/errors.

The production controller is opt-in through the server-local
`[Experimental] AdaptiveSendWindow=false` setting and also checks server role at its
entry points. These tests describe the experiment's mechanics, not a performance
advantage or the normal fixed policy. The [integration checks](../Compatibility/README.md)
verify the compiled mod; [telemetry fixtures](../TransportTelemetry/README.md) check
shared measurements and controller lifecycle with fake native readers.

```powershell
dotnet build tests/AdaptiveWindowPolicy/AdaptiveWindowPolicy.csproj -c Debug
& tests/AdaptiveWindowPolicy/bin/Debug/net48/AdaptiveWindowPolicy.exe
```

Coverage includes sustained outgoing loss/pending delay, bounded reduction and recovery,
idle holding, healthy high-RTT/low-demand links, unknown and inbound-only quality,
pending versus unacknowledged data, queue draining/stalling, cached/rapid/out-of-order
samples, cap changes, disable/re-enable, per-peer isolation, invalid values, stale
samples, long gaps, clock rollback, and distinct decision reasons for actual shrink,
recovery, confirmation/cached/idle/draining/cap/floor holds, and fallback. These establish policy invariants and recovery,
not measured network throughput or multiplayer compatibility.

The policy starts at the slider's static cap and reacts only to sustained evidence of
outgoing congestion. Observed-rate BDP guides a bounded reduction; it never becomes a
hard throughput ceiling. Three healthy active samples allow bounded additive recovery,
which avoids a low-window/low-observed-throughput feedback trap. Idle samples hold the
window. Unsupported or stale measurement restores the current static slider cap.

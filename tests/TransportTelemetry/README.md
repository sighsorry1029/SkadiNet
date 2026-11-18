# Transport telemetry checks

`TransportTelemetry.cs`, `AdaptiveWindowPolicy.cs`, and `AdaptiveSendWindow.cs` are linked from production into a small .NET Framework 4.8 executable. No game DLL is copied or publicized. The fixture supplies a fake Steamworks API and small configuration/server-role fixtures; it never calls a native Steam service.

Production telemetry is shared by local `SchedulerDiagnostics` and the server-only,
server-local `[Experimental] AdaptiveSendWindow` option (both default false). Either
consumer can request a sample; they share the same one-second cache. Diagnostics alone
keeps the fixed window. With both options OFF, normal sends skip this sampler. The
[integration checks](../Compatibility/README.md) check the compiled mod's configuration
and scheduler wiring separately from these linked-source fixtures.

Build and run the fixture:

```powershell
dotnet build .\tests\TransportTelemetry\TransportTelemetry.csproj -c Debug
& .\tests\TransportTelemetry\bin\Debug\net48\TransportTelemetry.exe
```

For original-metadata and private-access checks, pass the managed directory from a preserved game snapshot using the normal x64 Mono host:

```powershell
& 'C:\Users\blizz\RiderProjects\OverallPerformance\tools\MonoShutdownProbe\Invoke-Mono.ps1' `
  -Executable 'C:\Users\blizz\RiderProjects\SkadiNet\tests\TransportTelemetry\bin\Debug\net48\TransportTelemetry.exe' `
  -ManagedArguments @('C:\Users\blizz\.codex\references\valheim\snapshots\client-b26249040-windows-x64-20261029T094619Z-depot-restored\original\valheim_Data\Managed')
```

Use the corresponding dedicated-server snapshot's `original\valheim_server_Data\Managed` directory in a separate process to check the server metadata.

Verified on 2026-11-07:

- Fixture: 68 assertions, exit 0.
- Original Valheim 1.0.21 client b26249040: 74 assertions, x64 Mono cleanup and exit 0.
- Original Valheim 1.0.21 dedicated server b26266951: 74 assertions, x64 Mono cleanup and exit 0.
- Build: 0 warnings, 0 errors.

The checks cover one-second sampling, unchanged cached timestamps, three-second sample expiry, distinct failure reasons, interface selection, connection replacement/closure, reset/forget, time rollback, per-socket isolation, connected-state validation, sub-millisecond RTT, idle traffic, unavailable quality, invalid values, saturating queue arithmetic and actual-throughput/configured-rate separation. Controller fixtures cover default OFF, server-only operation, master/slider disabling, shared diagnostic/controller sampling, flush, adaptive OFF/reset preserving diagnostic samples, reconnects, and idempotent event subscription/cleanup.

The original checks compile both Steamworks status delegates and execute the cached private `ZSteamSocket.m_con` getter on an uninitialised original object. They intentionally do not invoke native status queries. They do not establish real Steam networking or gameplay performance.

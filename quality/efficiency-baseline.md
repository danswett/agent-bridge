# Efficiency baseline: process-only slice (#2294)

Run with the .NET 10 SDK on an approved disposable VM; no administrator rights, debugger,
process writes, restarts or installed tools are needed:

```powershell
dotnet run --project tools/AgentBridge.Quality -c Release -- efficiency-baseline --duration-seconds 30 --sample-interval-seconds 2 --output-path out/baseline.json
```

The host (`agent-bridge-host`) and desktop (`AgentBridge`) are discovered by process
name. Override with `--host-process-id` / `--desktop-process-id`; ambiguous, missing or
inaccessible targets report `unavailable.process` with an explicit-ID hint, while
other targets continue. The original single-dash parameter names remain accepted
as case-insensitive aliases; recovery hints use the native double-dash options.
A following option is rejected as a missing value, never used as an output filename. `out/` is already
ignored. Each normalized option may appear only once, including native/alias combinations;
repeats are refused before opening output, discovering processes or sampling. Results can contain machine
names and executable versions: review before publishing; do not commit captures.

Schema: [efficiency-baseline.schema.json](efficiency-baseline.schema.json), version 1.
The result contains machine, OS, start/end UTC, monotonic elapsed seconds, sampling
round count, and `targets.host`, `targets.desktop`, `targets.pwa`. Each target has
status, process ID, executable product/build version, successful sample count,
CPU seconds per minute, final working-set/private bytes, top ten thread CPU deltas,
GC allocation bytes/second, network metrics and a map of `unavailable` reasons.
CPU rates divide endpoint CPU deltas by measured monotonic time, not sleep counts.
Threads must exist with the same ID **and start time** at both endpoints; short-lived
threads are excluded, so thread totals need not equal process CPU. Any process
read failure or identity change invalidates the interval rather than reporting zero.
An inaccessible executable version or thread counters does not invalidate CPU.

This bounded slice does **not** close #2294. GC/EventPipe collection, per-endpoint
host network capture and browser/PWA HAR/CDP collectors are follow-up slices.
Those fields are always `null` with reasons, including when tools are installed;
no unsupported metric is inferred. No browser process is mislabeled as the PWA.
Version 1 permits numeric GC rates and a network object with `endpoints` entries:
`endpoint` (role), `bytesInPerMinute`, `bytesOutPerMinute`, `requestsPerMinute`.
Adding collected values is additive within version 1; unknown fields are rejected.
There is no background component or persistent measurement state: it runs wherever
invoked, stops with that invocation, and writes only the requested JSON artifact.

Tests: `dotnet test tests/AgentBridge.Quality.Tests -c Release --filter FullyQualifiedName~EfficiencyBaselineTests`.
The native fixtures preserve `elapsed`, `exit`, `replacement`, `readonly`,
`no-survivors`, `partial`, `ambiguous`, `metric-values` and `entrypoint`.
Only `entrypoint` uses a real 10 ms window against nonexistent PIDs; injected tests
never sleep, and no test starts child processes. A source guard rejects process
mutation and process-launch APIs; it is a guard, not a proof. The command validates
the artifact against the embedded version of the schema before writing it and
rejects an unwritable or directory output path before discovery or sampling.

## Active-session driver (#2758)

Dot-source `quality/efficiency-active-session.ps1` and call
`Invoke-EfficiencyActiveSession` with `-WriteTranscript`, `-SendHook`,
`-AskAndAnswer`, `-AttachViewer` scriptblocks and a `-CancellationToken`.
The caller supplies disposable test-session adapters, never a live owner session:
write one transcript line per call, send one hook event per call, and ask and answer
one scripted question per call. `AttachViewer` attaches the scenario's viewer and
returns an `IDisposable` lease that detaches it. Callbacks run synchronously, must
return promptly (or honor the caller's token), and propagate failures.

The driver emits at 2 s, 6 s and 60 s intervals respectively, starting after
attachment, and repeats until cancelled. Run one driver per active session (one or
three in the 20-session fixture). It collects no metrics and changes no product
behavior. Deadlines use a monotonic clock; the default wait is cancellation-aware
and creates no timer or background job. Cancellation and callback failure both
dispose the viewer attachment. The caller owns the token source and session.
There is no persistent state: the driver lives only in the invoking process.

Tests: `dotnet test tests/AgentBridge.Quality.Tests -c Release --filter FullyQualifiedName~EfficiencyActiveSessionTests`.
The scripted rates use a stepping fake clock; cancellation also exercises the
production wait. Later memory/network gates supply their own adapters and sampling.

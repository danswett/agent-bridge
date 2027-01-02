using System.Threading.Channels;

namespace AgentBridge.Inbox.Keeper;

// A keeper's drain as KeeperServe uses it: KeeperDrain's StartAsync, DrainAsync and timer RunAsync, and the drain itself, which owns the store.
public sealed record KeeperDrainHandle(Func<CancellationToken, Task> Start, Func<CancellationToken, Task> Drain, Func<CancellationToken, Task> Timer,
    IDisposable Owner)
{
    public static KeeperDrainHandle Of(KeeperDrain drain, TimeSpan interval, Action<Exception>? failed = null) =>
        new(drain.OpenAsync, drain.DrainAsync, ct => drain.RunAsync(interval, ct, failed), drain);

    // Work that may send (a loaded session's rearm, #9337) runs first in the start: after the name is committed and the drain is owned.
    public KeeperDrainHandle Before(Func<CancellationToken, Task> first)
    {
        var start = Start;
        return this with { Start = async ct => { await first(ct); await start(ct); } };
    }
}

// L3c of headless launch (inbox-contract §6; Eng's L5 ruling, Dec 13: InboxHost runs in the keeper). What the keeper does once its runtime has
// started: negotiate ACP, name its session to the host (keeper.session) before any prompt, take its session's drain (one drainer per session),
// then drain on each host wake and on its own timer until the runtime exits or the host ends it (keeper.end). Wakes are hints: a lost one
// loses nothing, and a lost host connection does not end the keeper (it outlives the host). No session, a refused name or a session another
// keeper drains ends the runtime, and nothing is sent. INERT until r-t: the keeper verb composes it.
public static class KeeperServe
{
    // The host's events to its keeper, on the keeper's own pipe connection.
    public const string Wake = "keeper.wake", End = "keeper.end", EndIfBetween = KeeperEndIfBetween.Event;
    // Exit codes besides the runtime's own and KeeperMain.Refused.
    public const int NoSession = 4, Drained = 5, StartFailed = 8, ResumeFailed = 9, ModeRefused = 10, TransportClosed = 11;
    // The keeper's log line (to its stderr, which the host logs) when the session it was spawned to resume could not be loaded.
    public const string ResumeFailedCode = "[keeper-resume-failed]";
    // #9322: the keeper's log line when the launch's mode was refused or not offered, so the launch ended before its first prompt.
    public const string ModeRefusedCode = "[keeper-mode-refused]";
    // #8600: the keeper's log line when its ACP transport closed under a live runtime. The adapter is dead then (its held prompts were
    // withdrawn), so the keeper ends the runtime and exits TransportClosed rather than hold its session's drain with nothing able to send.
    public const string TransportClosedCode = "[keeper-transport-closed]";
    static readonly TimeSpan TransportGrace = TimeSpan.FromSeconds(2);

    // failed: a drain pass that threw (a wake's, the timer's or the start's, the start's being fatal); the keeper keeps serving otherwise.
    public static async Task<int> RunAsync(Func<CancellationToken, Task> negotiate, Func<string?> sessionId, Task<int> exited,
        Func<string, CancellationToken, Task<string?>> nameSession, Func<string, KeeperDrainHandle?> openDrain, ChannelReader<string> hostEvents,
        Func<Task> endRuntime, CancellationToken ct = default, Action<Exception>? failed = null, Func<int, int>? runtimeExited = null,
        Func<CancellationToken, Task<bool>>? endIfBetween = null, Task? closed = null, Func<string, CancellationToken, Task<bool>>? probeBetween = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The host's end is heard from the first moment, including while negotiation or a pass waits on the runtime. Wakes before the drain
        // runs are dropped: the pass right after its start dispatches whatever was queued by then (the start itself only marks and reconciles).
        Action? wake = null;
        // Outstanding workers only: a wake's pass leaves the set when it finishes, so a long-lived keeper holds no history.
        var passes = new HashSet<Task>();
        // #8600: never completes when the caller has no transport to watch.
        var transportClosed = closed ?? new TaskCompletionSource().Task;
        var ended = Listen(hostEvents, () => Volatile.Read(ref wake)?.Invoke(), endIfBetween, stop.Token, probeBetween);
        KeeperDrainHandle? drain = null;
        var runtimeEnded = false;
        async Task EndRuntime() { if (!runtimeEnded) { runtimeEnded = true; await endRuntime(); } }
        // A terminal signal already seen wins over setup that finished at the same moment: the runtime's exit, the host's end, cancellation.
        bool Halted() => exited.IsCompleted || ended.IsCompleted || transportClosed.IsCompleted || stop.IsCancellationRequested;
        // The runtime's exit code; the host's end ends the runtime first, and cancellation throws (the catch ends the runtime).
        async Task<int> Halt()
        {
            // The runtime ended by itself (not by the host's end): the caller may tell what that exit means (a resume that never loaded).
            if (exited.IsCompleted) { var code = await exited; return runtimeExited?.Invoke(code) ?? code; }
            if (transportClosed.IsCompleted)
            {
                // A runtime exiting by itself closes its stdout first: a short grace lets that exit win, so only a live runtime reads 11.
                await Task.WhenAny(exited, Task.Delay(TransportGrace, stop.Token));
                if (exited.IsCompleted) { var code = await exited; return runtimeExited?.Invoke(code) ?? code; }
                await EndRuntime();
                await exited.WaitAsync(stop.Token);
                return TransportClosed;
            }
            if (ended.IsCompletedSuccessfully && ended.Result) { await EndRuntime(); return await exited.WaitAsync(stop.Token); }
            throw new OperationCanceledException(stop.Token);
        }
        try
        {
            // A step before the drain runs, raced against the host's end and the runtime's exit; false when either stopped it.
            async Task<bool> Step(Func<CancellationToken, Task> step)
            {
                if (Halted()) { return false; }
                using var halt = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var work = Begin(() => step(halt.Token));
                await Task.WhenAny(work, exited, ended, transportClosed);
                if (!Halted()) { await work; return true; }
                halt.Cancel();
                await Quietly(work);
                return false;
            }
            if (!await Step(negotiate)) { return await Halt(); }
            if (sessionId() is not { } session) { await EndRuntime(); return NoSession; }
            string? refused = null;
            if (!await Step(async c => refused = await nameSession(session, c))) { return await Halt(); }
            if (refused is not null) { await EndRuntime(); return KeeperMain.Refused; }
            if (Halted()) { return await Halt(); }
            if ((drain = openDrain(session)) is not { } open) { await EndRuntime(); return Drained; }
            // The drain's start may send queued prompts, so an end heard while it opened stops here.
            if (Halted()) { return await Halt(); }

            // A failed start is fatal: the drain's host would stay Starting and never deliver. Fails is its one reporter; the timer and wakes
            // drain only after a start that succeeded.
            var started = Begin(() => open.Start(stop.Token));
            var startFailed = Fails(started, failed, stop.Token);
            lock (passes)
            {
                passes.Add(startFailed);
                // First a pass of its own: the host appends a launch's first prompt and wakes the keeper as soon as keeper.session commits,
                // before this drain is open, so that wake is dropped; without this pass the prompt would wait for the timer.
                passes.Add(Pass(async () => { if (await Succeeded(started)) { await open.Drain(stop.Token); } }, failed));
                // The timer runs beside that pass, never after it: a pass waiting on an admission must not hold back the passes that persist
                // progress (#7218 F1). A failed pass is reported; the timer keeps draining after it.
                passes.Add(Pass(async () => { if (await Succeeded(started)) { await open.Timer(stop.Token); } }, failed));
            }
            Volatile.Write(ref wake, () =>
            {
                Task pass;
                lock (passes) { passes.Add(pass = Pass(async () => { if (await Succeeded(started)) { await open.Drain(stop.Token); } }, failed)); }
                _ = pass.ContinueWith(done => { lock (passes) { passes.Remove(done); } }, TaskScheduler.Default);
            });
            await Task.WhenAny(exited, ended, startFailed, transportClosed);
            if (Halted()) { return await Halt(); }
            await EndRuntime();
            // A runtime slow to exit after its end still yields to cancellation, so the drain is always disposed.
            await exited.WaitAsync(stop.Token);
            return StartFailed;
        }
        catch
        {
            // Whatever stopped the keeper early (a failed step, cancellation), its runtime does not outlive it.
            try { await EndRuntime(); } catch (Exception) { }
            throw;
        }
        finally
        {
            // Every worker is stopped and joined before the drain (and the store it owns) goes.
            stop.Cancel();
            // The listener first, so no wake adds a worker after the snapshot.
            await Quietly(ended);
            Task[] workers;
            lock (passes) { workers = [.. passes]; }
            foreach (var task in workers) { await Quietly(task); }
            drain?.Owner.Dispose();
        }
    }

    // #7218 F1: the runtime's progress for an operation (ingested, its turn's end) is persisted by the drain's next pass; a wake runs that pass
    // now rather than at the timer. Wakes stay hints: one lost, or a stream that fails, loses nothing the timer will not find.
    public static async Task WakeOnProgressAsync(IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> events, ChannelWriter<string> wakes, CancellationToken ct)
    {
        try { await foreach (var e in events.WithCancellation(ct)) { if (e is { OperationId: not null, State: not null }) { wakes.TryWrite(Wake); } } }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        catch (OperationCanceledException) { }
    }

    // A headless session's prompt failures in the keeper's log under fixed codes (CopilotAcpAdapter): each error answer, an answer that could
    // not be read or never can be (the transport closed), the fault the keeper raises, and its recovery. The words are ours; the agent's error
    // text is never logged. FABLE-KEEPER-TURN-NEVER-ENDS item 3: after each failure line, the ACP trace's lines since the last such dump
    // (frame shapes and the runtime's stderr, AcpTrace), so a turn that never ends shows whether the answer was an error, unreadable or absent.
    public static async Task LogFaultsAsync(IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> events, Action<string> log, CancellationToken ct,
        Func<long, IReadOnlyList<(long Seq, string Line)>>? trace = null)
    {
        long dumped = 0;
        try
        {
            await foreach (var e in events.WithCancellation(ct))
            {
                var code = e.Kind switch
                {
                    "prompt-error" => "acp-prompt-error: the prompt goes again after a backoff",
                    "turn-end:error" => "acp-prompt-error: the turn ended on an error",
                    "unknown" => "acp-prompt-unknown: no readable answer (malformed, or the transport closed)",
                    "fault:prompt-failed" => "acp-prompt-failed: prompts keep failing",
                    "fault:prompt-stalled" => "acp-prompt-stalled: a prompt has shown no progress",
                    "recovered" => "acp-recovered",
                    "fault:turn-silent" => "acp-turn-silent: the turn has shown no runtime activity",
                    "turn-heard" => "acp-turn-heard: the turn shows runtime activity again",
                    _ => null,
                };
                if (code is null) { continue; }
                log($"keeper: {code} ({e.TurnId ?? "-"})");
                if (e.Kind is "recovered" or "turn-heard" || trace is null) { continue; }
                foreach (var (seq, line) in trace(dumped)) { log($"keeper: acp-trace: {line}"); dumped = seq; }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        catch (OperationCanceledException) { }
    }

    // keeper.attention (#7646 PR 2): the adapter's fault raised to the host as the session's Error attention (acp-prompt-failed or
    // acp-prompt-stalled), and cleared (null) once it recovers. #8493: a silent turn (TurnSettle) is raised as acp-turn-silent, below a prompt
    // fault in the one slot, and cleared by the turn's next activity or its end; it is sent only when what the slot shows changes.
    // S2b: unshown, when given, reads the adapter's Unshown count (requests it could not open as questions). It is re-read on
    // request-unopened, request-closed, question (a retry opened one), the turn's end and the adapter going down (unknown, or a failed answer or cancel write: question-unknown,
    // cancel-requested), and while above zero raises claude-request-unshown below both of those.
    public static async Task RaiseFaultsAsync(IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> events, Func<string?, CancellationToken, Task> raise, CancellationToken ct,
        Func<CancellationToken, Task<int>>? unshown = null)
    {
        string? prompt = null, sent = null;
        var silent = false;
        var waiting = 0;
        static bool ReRead(string kind) => kind is "request-closed" or "question" or "unknown" or "question-unknown" or "cancel-requested" || kind.StartsWith("request-unopened:", StringComparison.Ordinal);
        string? Shown() => prompt ?? (silent ? "acp-turn-silent" : waiting > 0 ? "claude-request-unshown" : null);
        try
        {
            await foreach (var e in events.WithCancellation(ct))
            {
                bool always;
                if (e.Kind is "fault:prompt-failed" or "fault:prompt-stalled") { prompt = "acp-" + e.Kind["fault:".Length..]; always = true; }
                else if (e.Kind == "recovered") { prompt = null; always = true; }
                else if (e.Kind == "fault:turn-silent") { silent = true; always = false; }
                else if (e.Kind is "turn-heard" or "prompt-error" || e.Kind.StartsWith("turn-end:", StringComparison.Ordinal)) { silent = false; always = false; }
                else if (unshown is null || !ReRead(e.Kind)) { continue; }
                else { always = false; }
                if (unshown is not null && (ReRead(e.Kind) || e.Kind.StartsWith("turn-end:", StringComparison.Ordinal))) { waiting = await unshown(ct); }
                var shown = Shown();
                if (!always && shown == sent) { continue; }
                sent = shown;
                await raise(shown, ct);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        catch (OperationCanceledException) { }
    }

    static async Task<bool> Succeeded(Task started)
    {
        try { await started; return true; }
        catch (Exception) { return false; }
    }
    // True when the host asked the keeper to end, or to end between turns (#9148) and endIfBetween found none open (it answers the host
    // either way); false never (a closed connection leaves the keeper running until cancelled). Without endIfBetween that request is ignored.
    // #10759: the host's probe (keeper.between-turns, with its probe id: ProbeEvent) is answered by probeBetween with that id and never ends
    // the keeper; without it, or without an id, it is ignored.
    static async Task<bool> Listen(ChannelReader<string> events, Action wake, Func<CancellationToken, Task<bool>>? endIfBetween, CancellationToken ct,
        Func<string, CancellationToken, Task<bool>>? probeBetween = null)
    {
        try
        {
            await foreach (var name in events.ReadAllAsync(ct))
            {
                if (name == End) { return true; }
                if (name == Wake) { wake(); }
                if (name == EndIfBetween && endIfBetween is not null && await Asked(endIfBetween, ct)) { return true; }
                if (ProbeOf(name) is { } probe && probeBetween is not null) { await Asked(c => probeBetween(probe, c), ct); }
            }
        }
        // A connection that failed is a lost wake, never an end: the keeper keeps draining on its timer.
        catch (Exception) when (!ct.IsCancellationRequested) { }
        await Task.Delay(Timeout.Infinite, ct);
        return false;
    }

    // #10759 review: the host's probe as the keeper's link passes it on (the event's name and its probe id), and the id back from it.
    public static string ProbeEvent(string probe) => $"{KeeperEndIfBetween.Probe} {probe}";
    static string? ProbeOf(string name) => name.StartsWith(KeeperEndIfBetween.Probe + " ", StringComparison.Ordinal) ? name[(KeeperEndIfBetween.Probe.Length + 1)..] : null;

    // A decision that failed ended nothing: the keeper keeps listening, so the host's keeper.end is still heard.
    static async Task<bool> Asked(Func<CancellationToken, Task<bool>> endIfBetween, CancellationToken ct)
    {
        try { return await endIfBetween(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    static async Task Pass(Func<Task> pass, Action<Exception>? failed)
    {
        try { await pass(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { failed?.Invoke(e); }
    }

    // A start that throws before its first await faults the task like any other failure.
    static async Task Begin(Func<Task> start) => await start();

    // Completes only if the start failed (reporting why); otherwise it waits until cancelled.
    static async Task Fails(Task started, Action<Exception>? failed, CancellationToken ct)
    {
        try { await started; }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { failed?.Invoke(e); return; }
        await Task.Delay(Timeout.Infinite, ct);
    }

    // Joining at the end: whatever a worker ended with has already been reported or no longer matters.
    static async Task Quietly(Task task)
    {
        try { await task; }
        catch (Exception) { }
    }
}

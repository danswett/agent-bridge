using System.Threading.Channels;
using AgentBridge.Inbox.Keeper;
using Xunit;

// L3c (inbox-contract §6; Eng's L5 ruling, Dec 13): after its runtime starts, the keeper negotiates ACP, names its session to the host before
// any prompt, takes its session's drain (one drainer per session), and drains on each host wake and on its timer until the runtime exits or
// the host ends it. A refusal or a session another keeper drains ends the runtime; nothing is ever sent before the session is named.
public sealed class KeeperServeTests
{
    const string Session = "6c3f8d2e-1b4a-4f5e-9a7b-2d1c0e9f8a76";
    readonly List<string> steps = [];
    readonly Channel<string> events = Channel.CreateUnbounded<string>();
    readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int drains;

    sealed class Owner(List<string> steps, Action? disposing = null) : IDisposable
    {
        public void Dispose() { disposing?.Invoke(); lock (steps) { steps.Add("dispose"); } }
    }

    Func<CancellationToken, Task> start = _ => Task.CompletedTask;
    Func<Task> pass = () => Task.CompletedTask;
    readonly List<Exception> failures = [];
    bool timerCancelledBeforeDispose;
    CancellationToken timerToken;

    KeeperDrainHandle Drain() => new(
        ct => { lock (steps) { steps.Add("start"); } return start(ct); },
        _ => { Interlocked.Increment(ref drains); return pass(); },
        ct => { timerToken = ct; return Task.Delay(Timeout.Infinite, ct); },
        new Owner(steps, () => timerCancelledBeforeDispose = timerToken.IsCancellationRequested));

    Func<CancellationToken, Task> negotiation = _ => Task.CompletedTask;
    bool endExits = true;

    Func<int, int>? runtimeExited;
    Func<KeeperDrainHandle, KeeperDrainHandle> wrap = h => h;

    Task<int> Serve(string? session = Session, string? refused = null, bool drainable = true, CancellationToken ct = default) => KeeperServe.RunAsync(
        ct => { lock (steps) { steps.Add("negotiate"); } return negotiation(ct); },
        () => session,
        exited.Task,
        (s, _) => { steps.Add($"name {s}"); return Task.FromResult(refused); },
        s => { steps.Add($"drain {s}"); return drainable ? wrap(Drain()) : null; },
        events.Reader,
        () => { lock (steps) { steps.Add("end"); } if (endExits) { exited.TrySetResult(0); } return Task.CompletedTask; },
        ct, e => { lock (failures) { failures.Add(e); } }, runtimeExited, endIfBetween, closed.Task, probeBetween);

    Func<CancellationToken, Task<bool>>? endIfBetween;
    Func<string, CancellationToken, Task<bool>>? probeBetween;

    // #9148: the host's end-if-between is the keeper's to decide: a turn open (false) leaves the runtime and its drain running, and a later
    // request that finds the session between turns ends it as keeper.end does. A keeper without the decision ignores the request.
    [Fact]
    public async Task End_if_between_ends_the_runtime_only_when_the_keeper_finds_no_turn_open()
    {
        var answers = new Queue<bool>([false, true]);
        endIfBetween = _ => { lock (steps) { steps.Add("asked"); } return Task.FromResult(answers.Dequeue()); };
        var serving = Serve();
        await events.Writer.WriteAsync(KeeperServe.EndIfBetween);
        Assert.True(SpinWait.SpinUntil(() => { lock (steps) { return steps.Contains("asked"); } }, TimeSpan.FromSeconds(10)));
        Assert.True(SpinWait.SpinUntil(() => { events.Writer.TryWrite(KeeperServe.Wake); Thread.Sleep(20); return Volatile.Read(ref drains) >= 2; }, TimeSpan.FromSeconds(10)));
        Assert.False(serving.IsCompleted);
        Assert.DoesNotContain("end", steps);

        await events.Writer.WriteAsync(KeeperServe.EndIfBetween);
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["asked", "asked", "end", "dispose"], steps.Where(s => s is "asked" or "end" or "dispose"));
    }

    // #10759: the host's probe is answered by the same decision and never ends the keeper, even when the session is between turns.
    [Fact]
    public async Task A_probe_found_between_turns_leaves_the_keeper_running()
    {
        probeBetween = (probe, _) => { lock (steps) { steps.Add($"probed {probe}"); } return Task.FromResult(true); };
        var serving = Serve();
        await events.Writer.WriteAsync(KeeperServe.ProbeEvent("p-1"));
        Assert.True(SpinWait.SpinUntil(() => { lock (steps) { return steps.Contains("probed p-1"); } }, TimeSpan.FromSeconds(10)));
        Assert.True(SpinWait.SpinUntil(() => { events.Writer.TryWrite(KeeperServe.Wake); Thread.Sleep(20); return Volatile.Read(ref drains) >= 2; }, TimeSpan.FromSeconds(10)));
        Assert.False(serving.IsCompleted);
        Assert.DoesNotContain("end", steps);
        await events.Writer.WriteAsync(KeeperServe.End);
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_keeper_that_cannot_end_between_turns_ignores_the_request()
    {
        var serving = Serve();
        await events.Writer.WriteAsync(KeeperServe.EndIfBetween);
        Assert.True(SpinWait.SpinUntil(() => { events.Writer.TryWrite(KeeperServe.Wake); Thread.Sleep(20); return Volatile.Read(ref drains) >= 2; }, TimeSpan.FromSeconds(10)));
        Assert.False(serving.IsCompleted);
        await events.Writer.WriteAsync(KeeperServe.End);
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // Self-review: the host's end is heard while a pass waits on the runtime (here the start's first drain never finishes).
    [Fact]
    public async Task The_hosts_end_is_heard_while_a_pass_is_blocked()
    {
        start = ct => Task.Delay(Timeout.Infinite, ct);
        var serving = Serve();
        await events.Writer.WriteAsync(KeeperServe.End);

        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("end", steps);
        Assert.Equal("dispose", steps[^1]);
    }

    // #8600: the ACP transport closed under a live runtime (the adapter is dead, so a held prompt would wait forever): the keeper ends the
    // runtime and exits with its own code, so the host resumes the session with a fresh keeper.
    [Fact]
    public async Task A_closed_transport_ends_the_runtime_and_the_keeper()
    {
        start = ct => Task.Delay(Timeout.Infinite, ct);
        var serving = Serve();
        Assert.True(SpinWait.SpinUntil(() => { lock (steps) { return steps.Contains("start"); } }, TimeSpan.FromSeconds(10)));
        closed.TrySetResult();

        Assert.Equal(KeeperServe.TransportClosed, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("end", steps);
        Assert.Equal("dispose", steps[^1]);
    }

    // Self-review round 3: the host's end is heard while negotiation waits on a runtime that never answers.
    [Fact]
    public async Task The_hosts_end_is_heard_during_negotiation()
    {
        negotiation = ct => Task.Delay(Timeout.Infinite, ct);
        var serving = Serve();
        await events.Writer.WriteAsync(KeeperServe.End);

        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["negotiate", "end"], steps);
    }

    // Quality on #7642: the runtime exiting by itself is the caller's to name (a resume never loaded exits 9); the host's end is not.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_runtimes_own_exit_is_given_to_the_caller(bool byItself)
    {
        negotiation = ct => Task.Delay(Timeout.Infinite, ct);
        runtimeExited = code => code + 100;
        var serving = Serve();
        if (byItself) { exited.TrySetResult(3); } else { await events.Writer.WriteAsync(KeeperServe.End); }

        Assert.Equal(byItself ? 103 : 0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // Self-review round 3: a failed start is reported once, however many wakes are waiting on it, and no wake drains.
    [Fact]
    public async Task A_failed_start_is_reported_once_and_no_wake_drains()
    {
        var gate = new TaskCompletionSource();
        start = async _ => { await gate.Task; throw new IOException("store unavailable"); };
        var serving = Serve();
        await WaitFor(() => { lock (steps) { return steps.Contains("start"); } });
        await events.Writer.WriteAsync(KeeperServe.Wake);
        await events.Writer.WriteAsync(KeeperServe.Wake);
        await Task.Delay(100);
        gate.SetResult();

        Assert.Equal(KeeperServe.StartFailed, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(failures);
        Assert.Equal(0, drains);
    }

    // Self-review round 2: a failed start is fatal (the drain's host would stay Starting and never deliver): reported, runtime ended.
    [Fact]
    public async Task A_failed_start_ends_the_runtime()
    {
        start = _ => throw new IOException("store unavailable");
        Assert.Equal(KeeperServe.StartFailed, await Serve().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<IOException>(Assert.Single(failures));
        Assert.Contains("end", steps);
        Assert.Equal("dispose", steps[^1]);
    }

    // Self-review: a pass that throws (the first after the start, a wake's) is reported and the keeper keeps serving; at the end every worker
    // stops before the drain goes.
    [Fact]
    public async Task A_failing_wake_pass_is_reported_and_workers_stop_before_the_drain_is_disposed()
    {
        pass = () => throw new IOException("store busy");
        var serving = Serve();
        await WaitFor(() => { lock (failures) { return failures.Count == 1; } });
        await events.Writer.WriteAsync(KeeperServe.Wake);
        await WaitFor(() => { lock (failures) { return failures.Count == 2; } });
        Assert.False(serving.IsCompleted);

        exited.SetResult(5);
        Assert.Equal(5, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, failures.Count(f => f is IOException));
        Assert.True(timerCancelledBeforeDispose);
    }

    [Fact]
    public async Task It_names_its_session_before_draining_and_drains_on_each_wake_until_the_runtime_exits()
    {
        var serving = Serve();
        await WaitFor(() => Volatile.Read(ref drains) == 1);
        await events.Writer.WriteAsync(KeeperServe.Wake);
        await events.Writer.WriteAsync(KeeperServe.Wake);
        await WaitFor(() => Volatile.Read(ref drains) == 3);
        exited.SetResult(7);

        Assert.Equal(7, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["negotiate", $"name {Session}", $"drain {Session}", "start", "dispose"], steps);
    }

    // Pilot dry run, Dec 14: the host appends the first prompt and wakes the keeper as soon as keeper.session commits, ~0.1 s before the
    // keeper's drain is open, so that wake is dropped; and the drain's start only marks and reconciles (#7236), dispatching nothing. The
    // first prompt then waited for the 30 s timer. One pass right after a start that succeeded dispatches whatever is already queued.
    [Fact]
    public async Task A_started_drain_dispatches_what_is_already_queued_without_waiting_for_a_wake_or_the_timer()
    {
        var gate = new TaskCompletionSource();
        start = _ => gate.Task;
        var serving = Serve();
        await WaitFor(() => { lock (steps) { return steps.Contains("start"); } });
        Assert.Equal(0, Volatile.Read(ref drains));

        gate.SetResult();
        await WaitFor(() => Volatile.Read(ref drains) == 1);
        exited.SetResult(0);
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // #7218 gpt F1: the runtime's progress for an operation (ingested, its turn's end) wakes the drain, which persists it, rather than waiting
    // for the timer; events with no operation or no state wake nothing.
    [Fact]
    public async Task Runtime_progress_for_an_operation_wakes_the_drain()
    {
        var wakes = Channel.CreateUnbounded<string>();
        var op = Guid.NewGuid();
        await KeeperServe.WakeOnProgressAsync(Events(
            new(1, "negotiated", null, null, null, null),
            new(2, "turn-start", op, "t1", null, AgentBridge.Inbox.Contract.ReceiptState.ProviderAdmitted),
            new(3, "question", op, "t1", Guid.NewGuid(), null),
            new(4, "turn-end:end_turn", op, "t1", null, AgentBridge.Inbox.Contract.ReceiptState.Processed)), wakes.Writer, default);
        wakes.Writer.Complete();
        Assert.Equal([KeeperServe.Wake, KeeperServe.Wake], await wakes.Reader.ReadAllAsync().ToListAsync());

        static async IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> Events(params AgentBridge.Inbox.Contract.RuntimeEvent[] all)
        { foreach (var e in all) { await Task.Yield(); yield return e; } }
    }

    // keeper.attention (#7646 PR 2): the adapter's faults reach the host as fixed codes, never the agent's text, and recovery clears them.
    [Fact]
    public async Task Runtime_faults_are_raised_as_fixed_codes_and_recovery_clears_them()
    {
        var raised = new List<string?>();
        await KeeperServe.RaiseFaultsAsync(Events(
            new(1, "fault:prompt-failed", null, null, null, null),
            new(2, "turn-start", Guid.NewGuid(), "t1", null, AgentBridge.Inbox.Contract.ReceiptState.ProviderAdmitted),
            new(3, "fault:prompt-stalled", null, null, null, null),
            new(4, "fault:something-else", null, null, null, null),
            new(5, "recovered", null, null, null, null)), (code, _) => { raised.Add(code); return Task.CompletedTask; }, default);
        Assert.Equal(["acp-prompt-failed", "acp-prompt-stalled", null], raised);

        static async IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> Events(params AgentBridge.Inbox.Contract.RuntimeEvent[] all)
        { foreach (var e in all) { await Task.Yield(); yield return e; } }
    }

    // #8493: a silent turn (TurnSettle) raises acp-turn-silent, cleared by its next activity or its end, each only on change. One slot per
    // session: a prompt fault outranks it, and its recovery shows the silence still held.
    [Fact]
    public async Task A_silent_turn_is_raised_below_a_prompt_fault_and_cleared_by_activity_or_the_turns_end()
    {
        var raised = new List<string?>();
        await KeeperServe.RaiseFaultsAsync(Events(
            new(1, "turn-start", Guid.NewGuid(), "t1", null, AgentBridge.Inbox.Contract.ReceiptState.ProviderAdmitted),
            new(2, "fault:turn-silent", null, "t1", null, null),
            new(3, "turn-heard", null, "t1", null, null),
            new(4, "turn-heard", null, "t1", null, null),
            new(5, "fault:turn-silent", null, "t1", null, null),
            new(6, "fault:prompt-stalled", null, null, null, null),
            new(7, "turn-heard", null, "t1", null, null),
            new(8, "fault:turn-silent", null, "t1", null, null),
            new(9, "recovered", null, null, null, null),
            new(10, "turn-end:end_turn", null, "t1", null, null),
            new(11, "turn-end:end_turn", null, "t2", null, null),
            new(12, "fault:turn-silent", null, "t3", null, null),
            new(13, "prompt-error", null, "t3", null, null)), (code, _) => { raised.Add(code); return Task.CompletedTask; }, default);
        Assert.Equal(["acp-turn-silent", null, "acp-turn-silent", "acp-prompt-stalled", "acp-turn-silent", null, "acp-turn-silent", null], raised);

        static async IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> Events(params AgentBridge.Inbox.Contract.RuntimeEvent[] all)
        { foreach (var e in all) { await Task.Yield(); yield return e; } }
    }

    // #8493 S2b: requests of the open turn that could not be shown (the snapshot's Unshown, re-read on request-unopened, request-closed, the
    // turn's end and the adapter going down) raise claude-request-unshown while above zero, below a prompt fault and a silent turn in the one slot, and clear at zero.
    [Fact]
    public async Task Unshown_requests_are_raised_below_a_silent_turn_and_cleared_at_zero_or_the_turns_end()
    {
        var counts = new Queue<int>([1, 2, 2, 1, 0, 1, 0]);
        var raised = new List<string?>();
        await KeeperServe.RaiseFaultsAsync(Events(
            new(1, "turn-start", Guid.NewGuid(), "t1", null, AgentBridge.Inbox.Contract.ReceiptState.ProviderAdmitted),
            new(2, "request-unopened:too-large", null, "t1", Guid.NewGuid(), null),
            new(3, "request-unopened:malformed", null, "t1", Guid.NewGuid(), null),
            new(4, "fault:turn-silent", null, "t1", null, null),
            new(5, "request-closed", null, "t1", Guid.NewGuid(), null),
            new(6, "turn-heard", null, "t1", null, null),
            new(7, "request-closed", null, "t1", Guid.NewGuid(), null),
            new(8, "fault:prompt-failed", null, null, null, null),
            new(9, "recovered", null, null, null, null),
            new(10, "request-closed", null, "t1", Guid.NewGuid(), null),
            new(11, "request-unopened:too-large", null, "t1", Guid.NewGuid(), null),
            new(12, "turn-end:end_turn", null, "t1", null, null)), (code, _) => { raised.Add(code); return Task.CompletedTask; }, default, _ => Task.FromResult(counts.Dequeue()));
        Assert.Equal(["claude-request-unshown", "acp-turn-silent", "claude-request-unshown", "acp-prompt-failed", "claude-request-unshown", null, "claude-request-unshown", null], raised);
        Assert.Empty(counts);

        static async IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> Events(params AgentBridge.Inbox.Contract.RuntimeEvent[] all)
        { foreach (var e in all) { await Task.Yield(); yield return e; } }
    }

    // The adapter going down (unknown) zeroes the snapshot's Unshown, so it is re-read and the attention clears rather than outliving the stream.
    [Fact]
    public async Task An_adapter_going_down_re_reads_the_unshown_count_and_clears_it()
    {
        var counts = new Queue<int>([1, 0]);
        var raised = new List<string?>();
        await KeeperServe.RaiseFaultsAsync(Events(
            new(1, "request-unopened:too-large", null, "t1", Guid.NewGuid(), null),
            new(2, "unknown", null, null, null, null)), (code, _) => { raised.Add(code); return Task.CompletedTask; }, default, _ => Task.FromResult(counts.Dequeue()));
        Assert.Equal(["claude-request-unshown", null], raised);
        Assert.Empty(counts);

        static async IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> Events(params AgentBridge.Inbox.Contract.RuntimeEvent[] all)
        { foreach (var e in all) { await Task.Yield(); yield return e; } }
    }

    // #9963 review: a retry that makes an unopened request answerable removes it and emits only question, so question re-reads the count
    // and the attention clears at zero rather than staying raised.
    [Fact]
    public async Task A_request_opened_as_a_question_on_retry_re_reads_the_unshown_count_and_clears_it()
    {
        var counts = new Queue<int>([1, 0]);
        var raised = new List<string?>();
        await KeeperServe.RaiseFaultsAsync(Events(
            new(1, "request-unopened:too-large", null, "t1", Guid.NewGuid(), null),
            new(2, "question", null, "t1", Guid.NewGuid(), null)), (code, _) => { raised.Add(code); return Task.CompletedTask; }, default, _ => Task.FromResult(counts.Dequeue()));
        Assert.Equal(["claude-request-unshown", null], raised);
        Assert.Empty(counts);

        static async IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> Events(params AgentBridge.Inbox.Contract.RuntimeEvent[] all)
        { foreach (var e in all) { await Task.Yield(); yield return e; } }
    }

    // Only on change: a keeper started again, or a re-read giving the count already shown, sends nothing.
    [Fact]
    public async Task A_restart_or_a_re_read_with_an_unchanged_unshown_count_sends_nothing()
    {
        var counts = new Queue<int>([0, 0, 1, 1, 1]);
        var raised = new List<string?>();
        await KeeperServe.RaiseFaultsAsync(Events(
            new(1, "request-closed", null, "t1", Guid.NewGuid(), null),
            new(2, "turn-end:end_turn", null, "t1", null, null),
            new(3, "request-unopened:too-large", null, "t2", Guid.NewGuid(), null),
            new(4, "request-closed", null, "t2", Guid.NewGuid(), null),
            new(5, "request-unopened:malformed", null, "t2", Guid.NewGuid(), null)), (code, _) => { raised.Add(code); return Task.CompletedTask; }, default, _ => Task.FromResult(counts.Dequeue()));
        Assert.Equal(["claude-request-unshown"], raised);
        Assert.Empty(counts);

        static async IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> Events(params AgentBridge.Inbox.Contract.RuntimeEvent[] all)
        { foreach (var e in all) { await Task.Yield(); yield return e; } }
    }

    [Fact]
    public async Task A_silent_turn_and_its_activity_are_logged_under_fixed_codes()
    {
        var lines = new List<string>();
        await KeeperServe.LogFaultsAsync(Events(
            new(1, "fault:turn-silent", null, "t1", null, null),
            new(2, "turn-heard", null, "t1", null, null)), lines.Add, default, _ => [(1, "frame")]);
        Assert.Equal(["keeper: acp-turn-silent: the turn has shown no runtime activity (t1)", "keeper: acp-trace: frame",
            "keeper: acp-turn-heard: the turn shows runtime activity again (t1)"], lines);

        static async IAsyncEnumerable<AgentBridge.Inbox.Contract.RuntimeEvent> Events(params AgentBridge.Inbox.Contract.RuntimeEvent[] all)
        { foreach (var e in all) { await Task.Yield(); yield return e; } }
    }

    [Fact]
    public async Task The_hosts_end_ends_the_runtime()
    {
        var serving = Serve();
        await events.Writer.WriteAsync(KeeperServe.End);

        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["negotiate", $"name {Session}", $"drain {Session}", "start", "end", "dispose"], steps);
    }

    [Fact]
    public async Task A_lost_host_connection_does_not_end_the_keeper()
    {
        var serving = Serve();
        events.Writer.Complete();
        await Task.Delay(200);
        Assert.False(serving.IsCompleted);

        exited.SetResult(3);
        Assert.Equal(3, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(null, null, true, KeeperServe.NoSession)]
    [InlineData(Session, "session-owned", true, KeeperMain.Refused)]
    [InlineData(Session, null, false, KeeperServe.Drained)]
    public async Task No_session_a_refused_name_or_another_drainer_ends_the_runtime_and_never_drains(string? session, string? refused, bool drainable, int code)
    {
        Assert.Equal(code, await Serve(session, refused, drainable).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("end", steps[^1]);
        Assert.DoesNotContain("start", steps);
        Assert.Equal(0, drains);
    }

    // #9337: a loaded session's rearm may send, so it runs only once the name is committed and the drain is owned, and before the start.
    [Theory]
    [InlineData(null, true)]
    [InlineData("session-owned", true)]
    [InlineData(null, false)]
    public async Task Rearm_runs_only_after_the_name_and_the_drain_are_taken(string? refused, bool drainable)
    {
        wrap = h => h.Before(_ => { lock (steps) { steps.Add("rearm"); } return Task.CompletedTask; });
        var serving = Serve(refused: refused, drainable: drainable);
        if (refused is null && drainable)
        {
            await WaitFor(() => { lock (steps) { return steps.Contains("start"); } });
            lock (steps) { Assert.Equal(["negotiate", $"name {Session}", $"drain {Session}", "rearm", "start"], steps.Take(5)); }
            exited.SetResult(0);
        }
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        if (refused is not null || !drainable) { Assert.DoesNotContain("rearm", steps); }
    }

    // Self-review (R5): cancelling a serving keeper ends its runtime and disposes the drain; it never waits on the runtime forever.
    [Fact]
    public async Task Cancellation_ends_the_runtime_and_disposes_the_drain()
    {
        using var cancel = new CancellationTokenSource();
        var serving = Serve(ct: cancel.Token);
        await WaitFor(() => { lock (steps) { return steps.Contains("start"); } });
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("end", steps);
        Assert.Equal("dispose", steps[^1]);
    }

    // Self-review (R5): a step that throws ends the runtime before the failure propagates.
    [Fact]
    public async Task A_failed_negotiation_ends_the_runtime()
    {
        negotiation = _ => throw new IOException("runtime closed its output");

        await Assert.ThrowsAsync<IOException>(() => Serve().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["negotiate", "end"], steps);
    }

    // Self-review (R5): a host connection that failed is a lost wake, never an end; the keeper keeps serving.
    [Fact]
    public async Task A_failed_host_connection_does_not_end_the_keeper()
    {
        var serving = Serve();
        await WaitFor(() => { lock (steps) { return steps.Contains("start"); } });
        events.Writer.Complete(new IOException("pipe broken"));
        await Task.Delay(200);
        Assert.False(serving.IsCompleted);
        Assert.DoesNotContain("dispose", steps);

        exited.SetResult(3);
        Assert.Equal(3, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // Self-review (R5): an end the host sent before setup finished wins: the drain never starts, so nothing queued is sent.
    [Fact]
    public async Task An_end_already_heard_stops_setup_before_the_drain_starts()
    {
        await events.Writer.WriteAsync(KeeperServe.End);

        Assert.Equal(0, await Serve().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.DoesNotContain("start", steps);
        Assert.Contains("end", steps);
    }
    // Self-review (R5 round 2): a runtime that outlives its end still yields to cancellation, and the drain is disposed.
    [Fact]
    public async Task Cancellation_is_heard_while_an_ended_runtime_has_not_exited()
    {
        endExits = false;
        using var cancel = new CancellationTokenSource();
        var serving = Serve(ct: cancel.Token);
        await WaitFor(() => { lock (steps) { return steps.Contains("start"); } });
        await events.Writer.WriteAsync(KeeperServe.End);
        await WaitFor(() => { lock (steps) { return steps.Contains("end"); } });
        Assert.False(serving.IsCompleted);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("dispose", steps[^1]);
    }
    static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) { await Task.Delay(25); }
        Assert.True(done());
    }
}

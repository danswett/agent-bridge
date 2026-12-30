using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using Xunit;

// host.restart and the departure watchdog leave the same way: a usage probe tied to this host
// settles first (#238), then the handover, then the stop. A stop asked for before the handover
// wins, so it is never turned into a restart.
public sealed class SettledRestartTests
{
    // A failure bound only: every wait here is released by the test itself.
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    sealed class Steps
    {
        public readonly List<string> Taken = [];
        public readonly CancellationTokenSource Stopping = new();
        public void Add(string step) { lock (Taken) { Taken.Add(step); } }
        public string[] Seen() { lock (Taken) { return [.. Taken]; } }
        public SettledRestart Restart(Func<TimeSpan, CancellationToken, Task>? settle) =>
            new(settle, () => Add("handover"), () => { Add("stop"); Stopping.Cancel(); }, Stopping.Token);
    }

    [Fact]
    public async Task A_restart_hands_over_only_once_the_probes_have_settled_then_stops()
    {
        var steps = new Steps();
        var settling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan? asked = null;
        CancellationToken given = default;
        var restart = steps.Restart((t, ct) => { asked = t; given = ct; steps.Add("settle"); return settling.Task; });

        var running = restart.RunAsync();
        Assert.Equal(["settle"], steps.Seen());

        settling.SetResult();
        await running.WaitAsync(Bound);
        Assert.Equal(["settle", "handover", "stop"], steps.Seen());
        Assert.Equal(SettledRestart.SettleFor, asked);
        Assert.Equal(steps.Stopping.Token, given);
    }

    [Fact]
    public async Task A_stop_during_the_settle_ends_the_wait_and_never_hands_over()
    {
        var steps = new Steps();
        // Never completes, and ignores the token: only the stop can end the wait.
        var settling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restart = steps.Restart((_, _) => { steps.Add("settle"); return settling.Task; });

        var running = restart.RunAsync();
        Assert.Equal(["settle"], steps.Seen());

        steps.Stopping.Cancel();
        await running.WaitAsync(Bound);
        Assert.Equal(["settle"], steps.Seen());
    }

    [Fact]
    public async Task A_stop_just_after_the_settle_and_before_the_handover_never_hands_over()
    {
        var steps = new Steps();
        // The probes have settled, and the stop lands as the settle returns.
        var restart = steps.Restart((_, _) => { steps.Add("settle"); steps.Stopping.Cancel(); return Task.CompletedTask; });

        await restart.RunAsync().WaitAsync(Bound);
        Assert.Equal(["settle"], steps.Seen());
    }

    [Fact]
    public async Task A_stop_interrupts_a_restart_waiting_for_a_delivery_without_handing_over()
    {
        var gate = new DeliveryGate();
        var delivery = gate.TryEnterDelivery()!;
        var stops = new PlannedStops(gate, Bound, _ => { });
        var handovers = 0;
        using var ending = new CancellationTokenSource();
        var restart = new SettledRestart(null, () => handovers++, ending.Cancel, ending.Token,
            ct => gate.PrepareStopAsync(Bound, ct), stops.TryCommitRestart);
        var running = restart.RunAsync(stops.RestartToken());
        Assert.Null(gate.TryEnterDelivery());

        var stopping = stops.PrepareStopAsync();
        Assert.False(stopping.IsCompleted);
        delivery.Dispose();
        using var lease = await stopping.WaitAsync(Bound);
        Assert.NotNull(lease);
        await running.WaitAsync(Bound);
        Assert.Equal(0, handovers);
        Assert.False(ending.IsCancellationRequested);
        Assert.Null(gate.TryEnterDelivery());
    }

    [Fact]
    public async Task A_stop_refused_for_a_delivery_outlasting_its_timeout_leaves_a_waiting_restart_to_hand_over()
    {
        var gate = new DeliveryGate();
        var delivery = gate.TryEnterDelivery()!;
        var stops = new PlannedStops(gate, TimeSpan.FromMilliseconds(50), _ => { });
        var handovers = 0;
        using var ending = new CancellationTokenSource();
        var restart = new SettledRestart(null, () => handovers++, ending.Cancel, ending.Token,
            ct => gate.PrepareStopAsync(Bound, ct), stops.TryCommitRestart);
        var interrupted = stops.RestartToken();
        var running = restart.RunAsync(interrupted);

        Assert.Null(await stops.PrepareStopAsync().WaitAsync(Bound));
        Assert.False(interrupted.IsCancellationRequested);
        Assert.False(running.IsCompleted);
        delivery.Dispose();
        await running.WaitAsync(Bound);
        Assert.Equal(1, handovers);
        Assert.True(ending.IsCancellationRequested);
    }

    // #7794: a restart whose stop fence was refused once returned without a word, though the app had been answered `restarting`.
    sealed class Fence(int refusals)
    {
        public int Asked;
        public readonly SemaphoreSlim Each = new(0);
        public readonly List<string> Said = [];
        public Task<IDisposable?> Prepare(CancellationToken _) => Task.FromResult<IDisposable?>(++Asked > refusals ? new MemoryStream() : null);
        // The wait between tries: the test hears of each one and ends it itself, so no clock is involved.
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Wait(TimeSpan asked, CancellationToken ending)
        {
            Assert.Equal(SettledRestart.RetryAfter, asked);
            var mine = waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ending.Register(() => mine.TrySetCanceled(ending));
            Each.Release();
            return mine.Task;
        }
        public void Elapse() => waiting.TrySetResult();
    }

    [Fact]
    public async Task A_restart_whose_stop_is_refused_while_a_delivery_finishes_asks_again_and_then_hands_over()
    {
        var fence = new Fence(refusals: 2);
        var handovers = 0;
        using var ending = new CancellationTokenSource();
        var restart = new SettledRestart(null, () => handovers++, ending.Cancel, ending.Token, fence.Prepare, log: fence.Said.Add, wait: fence.Wait);

        var running = restart.RunAsync();
        for (var refused = 1; refused <= 2; refused++)
        {
            Assert.True(await fence.Each.WaitAsync(Bound));
            Assert.Equal((refused, 0), (fence.Asked, handovers));
            fence.Elapse();
        }
        await running.WaitAsync(Bound);

        Assert.Equal((3, 1, true), (fence.Asked, handovers, ending.IsCancellationRequested));
        Assert.Equal(2, fence.Said.Count(line => line.StartsWith("restart waiting", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_restart_refused_every_time_says_it_was_not_done_and_hands_nothing_over()
    {
        var fence = new Fence(refusals: int.MaxValue);
        var handovers = 0;
        using var ending = new CancellationTokenSource();
        var restart = new SettledRestart(null, () => handovers++, ending.Cancel, ending.Token, fence.Prepare, log: fence.Said.Add, wait: fence.Wait);

        var running = restart.RunAsync();
        for (var refused = 1; refused < SettledRestart.Attempts; refused++)
        {
            Assert.True(await fence.Each.WaitAsync(Bound));
            fence.Elapse();
        }
        await running.WaitAsync(Bound);

        Assert.Equal((SettledRestart.Attempts, 0, false), (fence.Asked, handovers, ending.IsCancellationRequested));
        Assert.StartsWith("restart not done", fence.Said[^1]);
    }

    [Fact]
    public async Task A_stop_while_a_refused_restart_waits_to_ask_again_ends_it_without_another_try()
    {
        var fence = new Fence(refusals: int.MaxValue);
        var handovers = 0;
        using var ending = new CancellationTokenSource();
        var restart = new SettledRestart(null, () => handovers++, () => { }, ending.Token, fence.Prepare, log: fence.Said.Add, wait: fence.Wait);

        var running = restart.RunAsync();
        Assert.True(await fence.Each.WaitAsync(Bound));
        ending.Cancel();
        await running.WaitAsync(Bound);

        Assert.Equal((1, 0), (fence.Asked, handovers));
    }

    [Fact]
    public async Task A_stop_before_the_restart_commits_wins_even_after_the_restart_has_the_fence()
    {
        var gate = new DeliveryGate();
        var stops = new PlannedStops(gate, Bound, _ => { });
        var atCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proceed = new ManualResetEventSlim();
        using var ending = new CancellationTokenSource();
        var handovers = 0;
        var restart = new SettledRestart(null, () => handovers++, ending.Cancel, ending.Token,
            ct => gate.PrepareStopAsync(Bound, ct),
            (ct, handover) =>
            {
                atCommit.SetResult();
                if (!proceed.Wait(Bound)) { throw new TimeoutException("restart commit was not released"); }
                return stops.TryCommitRestart(ct, handover);
            });
        var running = Task.Run(() => restart.RunAsync(stops.RestartToken()));
        try
        {
            await atCommit.Task.WaitAsync(Bound);
            var stopping = stops.PrepareStopAsync();
            proceed.Set();
            await running.WaitAsync(Bound);
            using var lease = await stopping.WaitAsync(Bound);
            Assert.NotNull(lease);
            Assert.Equal(0, handovers);
            Assert.False(ending.IsCancellationRequested);
        }
        finally { proceed.Set(); }
    }

    [Fact]
    public async Task Releasing_an_old_stop_lease_cannot_release_a_new_one()
    {
        var gate = new DeliveryGate();
        var stops = new PlannedStops(gate, Bound, _ => { });
        var first = await stops.PrepareStopAsync();
        Assert.NotNull(first);
        first.Dispose();
        using var second = await stops.PrepareStopAsync();
        Assert.NotNull(second);

        first.Dispose();
        Assert.Null(gate.TryEnterDelivery());
    }

    // #8864: a person's update holds the sessions' turns before the delivery fence, so a turn still running can be delivered to and commit
    // while it is waited for; the fence is then taken and the hold handed to the suspension. Unused (busy or refused), the hold is given back.
    [Fact]
    public async Task An_update_holds_turns_before_the_fence_so_a_running_turn_can_still_be_delivered_to()
    {
        var gate = new DeliveryGate();
        var stops = new PlannedStops(gate, Bound, _ => { });
        var steps = new Steps();
        var taken = false;
        var hold = new Released(() => { if (!taken) { steps.Add("given back"); } });
        Task<IDisposable> HoldTurns(CancellationToken _)
        {
            using var midTurn = gate.TryEnterDelivery();
            steps.Add(midTurn is null ? "delivery refused" : "delivered");
            return Task.FromResult<IDisposable>(hold);
        }
        Task<IDisposable?> Suspend(IDisposable? held, CancellationToken _, bool busy)
        {
            steps.Add(gate.TryEnterDelivery() is null && held == hold ? "suspended under the fence" : "unfenced");
            taken = !busy;
            return Task.FromResult<IDisposable?>(busy ? null : new Released(() => steps.Add("resumed")));
        }

        using (var stop = await stops.PrepareUpdateStopAsync(HoldTurns, (h, ct) => Suspend(h, ct, busy: false)))
        {
            Assert.NotNull(stop);
            Assert.Null(gate.TryEnterDelivery());
        }
        Assert.Equal(["delivered", "suspended under the fence", "resumed"], steps.Seen());

        steps.Taken.Clear();
        Assert.Null(await stops.PrepareUpdateStopAsync(HoldTurns, (h, ct) => Suspend(h, ct, busy: true)));
        Assert.Equal(["delivered", "suspended under the fence", "given back"], steps.Seen());
        using (var after = gate.TryEnterDelivery()) { Assert.NotNull(after); }

        await Assert.ThrowsAsync<OperationCanceledException>(() => stops.PrepareUpdateStopAsync(_ => throw new OperationCanceledException(), null));
        using (var after = gate.TryEnterDelivery()) { Assert.NotNull(after); }
    }

    // #8945 (b): the update's stop owns the host's stop while it holds turns, before any fence: another stop, update or restart is refused,
    // while delivery stays open; given back if the hold throws.
    [Fact]
    public async Task An_update_owns_the_stop_while_it_holds_turns()
    {
        var gate = new DeliveryGate();
        var stops = new PlannedStops(gate, Bound, _ => { });
        var restart = stops.RestartToken();
        var seen = new List<string>();
        async Task<IDisposable> HoldTurns(CancellationToken _)
        {
            seen.Add(await stops.PrepareStopAsync() is null ? "stop refused" : "stopped");
            seen.Add(await stops.PrepareUpdateStopAsync(null, null) is null ? "update refused" : "updated");
            seen.Add(stops.TryCommitRestart(restart, () => { }) ? "restarted" : "restart refused");
            using (var open = gate.TryEnterDelivery()) { seen.Add(open is null ? "fenced" : "delivered"); }
            return new Released(() => { });
        }
        using (var stop = await stops.PrepareUpdateStopAsync(HoldTurns, null)) { Assert.NotNull(stop); }
        Assert.Equal(["stop refused", "update refused", "restart refused", "delivered"], seen);

        await Assert.ThrowsAsync<OperationCanceledException>(() => stops.PrepareUpdateStopAsync(_ => throw new OperationCanceledException(), null));
        using var after = await stops.PrepareStopAsync();
        Assert.NotNull(after);
    }

    // #8974 (3): an update's stop that does not go on gives its holds back before it gives up the stop, so no restart or other stop takes
    // the host meanwhile: neither when the suspension refuses or throws, nor when the fence is not taken.
    [Fact]
    public async Task An_update_that_does_not_stop_gives_its_holds_back_before_the_stop()
    {
        var gate = new DeliveryGate();
        var stops = new PlannedStops(gate, Bound, _ => { });
        var seen = new List<string>();
        Task<IDisposable> HoldTurns(CancellationToken _) => Task.FromResult<IDisposable>(new Released(() =>
            seen.Add(stops.TryCommitRestart(stops.RestartToken(), () => { }) ? "restarted during the give-back" : "given back")));

        Assert.Null(await stops.PrepareUpdateStopAsync(HoldTurns, (_, _) => Task.FromResult<IDisposable?>(null)));
        await Assert.ThrowsAsync<IOException>(() => stops.PrepareUpdateStopAsync(HoldTurns, (_, _) => throw new IOException()));
        using var cancel = new CancellationTokenSource();
        Task<IDisposable?> fencing;
        using (gate.TryEnterDelivery())
        {
            fencing = stops.PrepareUpdateStopAsync(HoldTurns, null, cancel.Token);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fencing);
        }
        Assert.Equal(["given back", "given back", "given back"], seen);
        using var after = await stops.PrepareStopAsync();
        Assert.NotNull(after);
    }

    // #8979 review: a hold or suspension whose disposal throws still lets the fence and the stop go, so delivery reopens.
    [Fact]
    public async Task An_update_whose_hold_or_suspension_throws_on_disposal_still_gives_up_the_fence()
    {
        var gate = new DeliveryGate();
        var stops = new PlannedStops(gate, Bound, _ => { });
        Task<IDisposable> Throwing(CancellationToken _) => Task.FromResult<IDisposable>(new Released(() => throw new IOException()));
        Task<IDisposable> Quiet(CancellationToken _) => Task.FromResult<IDisposable>(new Released(() => { }));
        var resumed = 0;
        Task<IDisposable?> Suspend(IDisposable? _, CancellationToken __) => Task.FromResult<IDisposable?>(new Released(() => resumed++));
        async Task Reopened()
        {
            using (var open = gate.TryEnterDelivery()) { Assert.NotNull(open); }
            using var next = await stops.PrepareStopAsync();
            Assert.NotNull(next);
        }

        await Assert.ThrowsAsync<IOException>(() => stops.PrepareUpdateStopAsync(Throwing, null));
        await Reopened();
        await Assert.ThrowsAsync<IOException>(() => stops.PrepareUpdateStopAsync(Throwing, Suspend));
        Assert.Equal(1, resumed);
        await Reopened();
        var stop = await stops.PrepareUpdateStopAsync(Quiet, (_, _) => Task.FromResult<IDisposable?>(new Released(() => throw new IOException())));
        Assert.NotNull(stop);
        Assert.Throws<IOException>(stop.Dispose);
        await Reopened();
    }

    // #8979 review: when the fence is not taken and giving the holds back throws, the holds are given back and the stop let go once;
    // a second let-go could clear a stop another caller took in between.
    [Fact]
    public async Task An_update_refused_the_fence_whose_give_back_throws_lets_go_once()
    {
        var gate = new DeliveryGate();
        var stops = new PlannedStops(gate, Bound, _ => { }) { UpdateFence = TimeSpan.FromMilliseconds(50) };
        var givenBack = 0;
        Task<IDisposable> Throwing(CancellationToken _) => Task.FromResult<IDisposable>(new Released(() => { givenBack++; throw new IOException(); }));

        using (gate.TryEnterDelivery())
        {
            await Assert.ThrowsAsync<IOException>(() => stops.PrepareUpdateStopAsync(Throwing, null));
        }
        Assert.Equal(1, givenBack);
        using var after = await stops.PrepareStopAsync();
        Assert.NotNull(after);
    }

    // #8979 review: a refusal whose log throws still gives the holds back and lets the stop go, so later stops are not blocked.
    [Fact]
    public async Task An_update_refused_the_fence_whose_log_throws_still_gives_back_and_lets_go()
    {
        var gate = new DeliveryGate();
        var stops = new PlannedStops(gate, Bound, line => { if (line.Contains("not stopped")) { throw new IOException(); } }) { UpdateFence = TimeSpan.FromMilliseconds(50) };
        var givenBack = 0;
        Task<IDisposable> Holds(CancellationToken _) => Task.FromResult<IDisposable>(new Released(() => givenBack++));

        using (gate.TryEnterDelivery())
        {
            await Assert.ThrowsAsync<IOException>(() => stops.PrepareUpdateStopAsync(Holds, null));
        }
        Assert.Equal(1, givenBack);
        using var after = await stops.PrepareStopAsync();
        Assert.NotNull(after);
    }
    [Fact]
    public async Task Without_a_usage_monitor_a_restart_hands_over_then_stops_unless_already_stopping()
    {
        var steps = new Steps();
        await steps.Restart(null).RunAsync().WaitAsync(Bound);
        Assert.Equal(["handover", "stop"], steps.Seen());

        var stopped = new Steps();
        stopped.Stopping.Cancel();
        await stopped.Restart(null).RunAsync().WaitAsync(Bound);
        Assert.Empty(stopped.Seen());
    }

    // With the real HostHandover (sr2-886d's probe saw a replacement here): the stop that cut the
    // settle short ends the host, and no replacement is started after it.
    [Fact]
    public async Task A_host_stopped_while_its_restart_is_settling_stops_without_starting_a_replacement()
    {
        var replacements = 0;
        var settling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var code = await HostHandover.RunAsync(async handover =>
        {
            using var stop = new CancellationTokenSource();
            var running = new SettledRestart((_, _) => settling.Task, handover.Request, stop.Cancel, stop.Token).RunAsync();

            // Ctrl+C, or the OS stopping it, while a probe is still in flight.
            stop.Cancel();
            await running.WaitAsync(Bound);
            // The host's shutdown then waits the probe out (UsageMonitor's disposal), as it did
            // when the restart went on to hand over.
            settling.SetResult();
            return 0;
        }, _ => Interlocked.Increment(ref replacements));

        Assert.Equal(0, code);
        Assert.Equal(0, replacements);
    }
}
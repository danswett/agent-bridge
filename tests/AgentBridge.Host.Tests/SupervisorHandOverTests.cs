using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Local.Updates;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #8403 (epic #8397): host.handover. Each state below refuses a host.stop on main today, and two of them for good. The
// hand-over is accepted in every one, the host's stop follows, and the host is out by its own clock.
public sealed class SupervisorHandOverTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    readonly FakeTimeProvider time = new();
    readonly List<string> logged = [];
    readonly DeliveryGate gate = new();
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool owns = true;
    int stops, exits;

    // As Program composes it, with the fence's wait shortened: the real gate and the real planned stops decide.
    SupervisorHandOver HandOver(PlannedStops planned) => new(() => owns, _ => planned.CloseForHandOverAsync(TimeSpan.FromMilliseconds(50)),
        () => { Interlocked.Increment(ref stops); stopped.TrySetResult(); }, () => Interlocked.Increment(ref exits), time, m => { lock (logged) { logged.Add(m); } });

    PlannedStops Planned() => new(gate, TimeSpan.FromMilliseconds(50), _ => { });

    [Theory]
    [InlineData("delivery")]        // a delivery admitted and not finished: refused until it ends
    [InlineData("typing")]          // keys being written: refused until the typist lets go
    [InlineData("worker-unproven")] // a typing worker whose end cannot be proven: refused for the life of the host
    [InlineData("stop-preparing")]  // another stop still waiting for the fence: refused at once
    [InlineData("restart-holds")]   // a restart holding the fence before it commits
    public async Task A_hand_over_is_accepted_and_the_host_stops_in_every_state_that_refuses_a_stop(string state)
    {
        var planned = Planned();
        Task<IDisposable?>? other = null;
        switch (state)
        {
            case "delivery": Assert.NotNull(gate.TryEnterDelivery()); break;
            case "typing": await gate.WaitToTypeAsync(); break;
            case "worker-unproven": gate.MarkWorkerUncertain(null); break;
            case "stop-preparing": Assert.NotNull(gate.TryEnterDelivery()); other = planned.PrepareStopAsync(Patience); break;
            case "restart-holds": Assert.NotNull(await gate.PrepareStopAsync(Patience)); break;
        }
        // The state is one that refuses a stop today, so the test is about something.
        Assert.Null(await planned.PrepareStopAsync(TimeSpan.FromMilliseconds(50)));
        var handOver = HandOver(planned);

        var answer = handOver.Accept();
        await handOver.LeaveAsync();

        Assert.Equal(new HandOverResult(true, 2500), answer);
        Assert.Equal(1, Volatile.Read(ref stops));
        Assert.Contains(logged, m => m.Contains("still in progress") && m.Contains("leaving all the same"));
        Assert.True(other is null || !other.IsCompleted);
    }

    // R8 P2 on #8507: a hand-over whose wait for the fence timed out must not hand the fence back. Before, the refused
    // stop reopened admissions, so a delivery or a restart could start in the host's last second.
    [Fact]
    public async Task A_hand_over_whose_wait_times_out_stays_closed_to_deliveries_and_restarts()
    {
        var planned = Planned();
        var typing = gate.TryEnterDelivery();
        Assert.NotNull(typing);
        var handOver = HandOver(planned);

        handOver.Accept();
        await handOver.LeaveAsync();
        typing!.Dispose();

        Assert.Contains(logged, m => m.Contains("still in progress"));
        Assert.Null(gate.TryEnterDelivery());
        Assert.Null(gate.TryExclude(TimeSpan.FromSeconds(5), out _));
        Assert.True(planned.RestartToken().IsCancellationRequested);
        Assert.False(planned.TryCommitRestart(CancellationToken.None, () => { }));
    }

    // The second latch (a journal doubt, set once and never cleared) refuses an update's departure, not a stop.
    [Fact]
    public async Task A_journal_doubt_that_refuses_a_departure_for_good_does_not_refuse_a_hand_over()
    {
        gate.MarkJournalUncertain();
        Assert.Null(gate.TryExclude(TimeSpan.FromSeconds(5), out var blocker));
        Assert.Equal(DeliveryGate.Blocker.JournalUncertain, blocker);
        var handOver = HandOver(Planned());

        Assert.NotNull(handOver.Accept());
        await handOver.LeaveAsync();

        Assert.Equal(1, Volatile.Read(ref stops));
    }

    // Copilot on #8507: the answer may stall on the pipe, so the close comes with the ask, before any reply is sent.
    [Fact]
    public void The_ask_itself_closes_the_host_to_deliveries_and_restarts()
    {
        var planned = Planned();
        var handOver = HandOver(planned);

        Assert.NotNull(handOver.Accept());

        Assert.Null(gate.TryEnterDelivery());
        Assert.True(planned.RestartToken().IsCancellationRequested);
        Assert.Equal(0, Volatile.Read(ref stops));
    }

    // Copilot on #8507: a log that blocks must not keep a host past the time it gave; nothing is written on the way out.
    [Fact]
    public async Task The_deadline_exits_even_while_the_log_is_stuck()
    {
        using var stuck = new ManualResetEventSlim(false);
        var blocking = false;
        var handOver = new SupervisorHandOver(() => true, _ => Task.FromResult(true), () => { }, () => Interlocked.Increment(ref exits),
            time, _ => { if (Volatile.Read(ref blocking)) { stuck.Wait(Patience); } });
        handOver.Accept();
        await handOver.LeaveAsync();
        Volatile.Write(ref blocking, true);

        var advancing = Task.Run(() => time.Advance(SupervisorHandOver.LeaveWithin));
        try { await advancing.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { stuck.Set(); }

        Assert.Equal(1, Volatile.Read(ref exits));
    }

    [Fact]
    public async Task A_quiet_host_stops_at_once_and_says_nothing_was_in_progress()
    {
        var handOver = HandOver(Planned());

        handOver.Accept();
        await handOver.LeaveAsync();

        Assert.Equal(1, Volatile.Read(ref stops));
        Assert.DoesNotContain(logged, m => m.Contains("still in progress"));
        Assert.Null(gate.TryEnterDelivery()); // and stays closed to new deliveries until it has gone
    }

    // Copilot on #8507 (HostControl): an answer stalled on the pipe never reaches the reply's callback, so the host would
    // be ended at its deadline without the stop that prepares the next host (PrepareForReplacement). The answer gets a
    // head start; the same stop then follows whether it was sent or not.
    [Fact]
    public async Task An_answer_stalled_on_the_pipe_still_stops_the_host_before_its_deadline()
    {
        var handOver = HandOver(Planned());

        handOver.Accept();
        time.Advance(SupervisorHandOver.HeadStart);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await handOver.LeaveAsync();

        Assert.Equal((1, 0), (Volatile.Read(ref stops), Volatile.Read(ref exits)));
    }

    // Copilot on #8507 (PlannedStops): with the fence busy, the lane pump went on admitting offers (a session.reply queued
    // and acknowledged) while the host was leaving. The pump stops with the ask, and no stop given back reopens it.
    [Fact]
    public async Task The_ask_stops_the_lane_pump_even_while_the_fence_is_busy_and_nothing_reopens_it()
    {
        var planned = Planned();
        int held = 0, aborted = 0;
        planned.StopHeld = () => held++;
        planned.StopAborted = () => aborted++;
        var earlier = await planned.PrepareStopAsync(Patience);
        Assert.NotNull(earlier);
        held = 0;
        var handOver = HandOver(planned);

        handOver.Accept();
        Assert.True(held > 0);
        earlier!.Dispose();
        await handOver.LeaveAsync();

        Assert.Equal(0, aborted);
    }
    [Fact]
    public async Task A_second_ask_is_answered_with_what_is_left_and_neither_restarts_the_clock_nor_stops_twice()
    {
        var handOver = HandOver(Planned());
        Assert.Equal(2500, handOver.Accept()!.WithinMs);
        time.Advance(TimeSpan.FromMilliseconds(1000));

        var again = handOver.Accept();
        await handOver.LeaveAsync();
        await handOver.LeaveAsync();

        Assert.Equal(new HandOverResult(true, 1500), again);
        Assert.Equal(1, Volatile.Read(ref stops));
        time.Advance(TimeSpan.FromMilliseconds(1499));
        Assert.Equal(0, Volatile.Read(ref exits));
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, Volatile.Read(ref exits));
    }

    // A stop that hangs, throws, or a fence that never answers: the host said it was leaving, and it leaves.
    [Theory]
    [InlineData("fence-hangs")]
    [InlineData("fence-throws")]
    [InlineData("stop-throws")]
    public async Task The_host_is_out_by_its_own_clock_whatever_the_stop_does(string fault)
    {
        var never = new TaskCompletionSource<bool>();
        var handOver = new SupervisorHandOver(() => true,
            _ => fault == "fence-hangs" ? never.Task : fault == "fence-throws" ? throw new InvalidOperationException("fence") : Task.FromResult(true),
            () => { Interlocked.Increment(ref stops); if (fault == "stop-throws") { throw new ObjectDisposedException("stop"); } },
            () => Interlocked.Increment(ref exits), time, logged.Add);

        handOver.Accept();
        var leaving = handOver.LeaveAsync();
        time.Advance(SupervisorHandOver.Grace + SupervisorHandOver.Grace);
        await leaving.WaitAsync(Patience);

        // The stop is still asked for after a fence that failed or never answered.
        Assert.Equal(1, Volatile.Read(ref stops));
        Assert.Equal(0, Volatile.Read(ref exits));
        time.Advance(SupervisorHandOver.LeaveWithin);
        Assert.Equal(1, Volatile.Read(ref exits));
    }

    // Dark: where the installation is not the supervisor's the op is not there at all, and nothing is armed or stopped.
    [Fact]
    public async Task Where_updates_are_not_the_supervisors_the_op_answers_as_a_host_without_it()
    {
        owns = false;
        var handOver = HandOver(Planned());
        var control = Control(handOver);

        Assert.Null(handOver.Accept());
        Assert.Null(await control.HandleAsync(new AgentPipeLaunchTests.Chan(), HostUpdateOps.HandOver, default));
        Assert.Null(await new HostControl(Options()).HandleAsync(new AgentPipeLaunchTests.Chan(), HostUpdateOps.HandOver, default));

        time.Advance(SupervisorHandOver.LeaveWithin + SupervisorHandOver.LeaveWithin);
        Assert.Equal((0, 0), (Volatile.Read(ref stops), Volatile.Read(ref exits)));
        Assert.Empty(logged);
    }

    // A headless session in a turn refuses an update's host.stop (PrepareUpdateStop answers null). host.handover asks no such thing.
    [Fact]
    public async Task The_op_answers_leaving_and_then_stops_where_an_updates_stop_is_refused_busy()
    {
        var control = Control(HandOver(Planned()));
        var channel = new AgentPipeLaunchTests.Chan();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => control.HandleAsync(channel, HostOps.Stop,
            JsonSerializer.SerializeToElement(new { plannedReplacement = true })));
        Assert.Equal(HostStopRequest.DeliveryBusy, refused.Message);

        var reply = Assert.IsType<ChannelReply>(await control.HandleAsync(channel, HostUpdateOps.HandOver, default));

        Assert.True(reply.RunsIfUnsent); // a hand-over the asker did not hear is still a hand-over
        Assert.Equal(new HandOverResult(true, 2500), reply.Result);
        Assert.Equal(0, Volatile.Read(ref stops));
        await reply.Then(channel);
        await stopped.Task.WaitAsync(Patience);
    }

    // Who may ask is the pipe's rule for every app-only op, unchanged: the supervisor is not yet a caller the host knows (#8405).
    [Theory]
    [InlineData(CallerKind.App, true)]
    [InlineData(CallerKind.Agent, false)]
    [InlineData(CallerKind.HostCli, false)]
    [InlineData(CallerKind.Other, false)]
    public async Task Only_the_app_the_host_already_accepts_may_ask(CallerKind kind, bool accepted)
    {
        var handler = LocalApi.Handler(null!, Control(HandOver(Planned())), new FixedCallerGuard(new Caller(kind, "the caller")));
        var asking = handler(new AgentPipeLaunchTests.Chan(), HostUpdateOps.HandOver, default);

        if (accepted) { Assert.IsType<ChannelReply>(await asking); }
        else { Assert.StartsWith("refused:", (await Assert.ThrowsAsync<InvalidOperationException>(() => asking)).Message); }
        Assert.Equal(0, Volatile.Read(ref stops));
    }

    [Fact]
    public void The_switch_file_is_looked_for_in_the_installation_the_host_runs_from()
    {
        var root = Directory.CreateTempSubdirectory("hand-over-").FullName;
        try
        {
            var slot = Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.2-" + new string('a', 64))).FullName;
            var current = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
            Assert.False(SupervisorHandOver.Owns(slot));
            File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), "{\"Owner\":\"supervisor\"}");

            Assert.True(SupervisorHandOver.Owns(slot + Path.DirectorySeparatorChar));
            Assert.True(SupervisorHandOver.Owns(current));
            // A build run from somewhere else is in no installation: its two-up folder has no switch file.
            Assert.False(SupervisorHandOver.Owns(Path.Combine(slot, "bin", "Debug")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    HostControl Control(SupervisorHandOver handOver) => new(Options()) { HandOver = handOver };

    static HostControlOptions Options() => new()
    {
        Profile = "test", Folder = Path.GetTempPath(), Version = "0.1.0", Running = new(false),
        Machine = new("machine", "Fixture", "windows", "0.1.0"),
        SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { },
        Stop = () => throw new InvalidOperationException("a hand-over stops through its own stop"), Restart = () => { },
        PrepareStop = () => Task.FromResult<IDisposable?>(null), PrepareUpdateStop = (_, _) => Task.FromResult<IDisposable?>(null),
    };
}

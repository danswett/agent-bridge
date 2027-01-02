using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Local.Updates;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #8403 (epic #8397): the host's end of the supervisor's hand-over. Each state below refuses a host.stop on main, and two
// of them for good. The hand-over is accepted in every one, the host's stop follows, and the host is out by its own clock.
public sealed class SupervisorHandOverTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    readonly FakeTimeProvider time = new();
    readonly List<string> logged = [];
    readonly DeliveryGate gate = new();
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool owns = true;
    int stops, exits;

    // As the host composes it, with the fence's wait shortened: the real gate and the real planned stops decide.
    SupervisorHandOver HandOver(PlannedStops planned) => new(() => owns, _ => planned.CloseForHandOverAsync(TimeSpan.FromMilliseconds(50)),
        () => { Interlocked.Increment(ref stops); stopped.TrySetResult(); }, () => Interlocked.Increment(ref exits), time, m => { lock (logged) { logged.Add(m); } });

    PlannedStops Planned() => new(gate, TimeSpan.FromMilliseconds(50), _ => { });

    [Theory]
    [InlineData("delivery")]        // a delivery admitted and not finished: refused until it ends
    [InlineData("typing")]          // keys being written: refused until the typist lets go
    [InlineData("worker-unproven")] // a typing worker whose end cannot be proven: refused for the life of the host
    [InlineData("stop-preparing")]  // another stop still waiting for the fence: refused at once
    [InlineData("restart-holds")]   // a restart holding the fence before it commits
    [InlineData("journal-doubt")]   // the second latch, set once: it refuses an update's departure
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
            case "journal-doubt": gate.MarkJournalUncertain(); break;
        }
        // The state is one that refuses today, so the test is about something.
        if (state == "journal-doubt") { Assert.Null(gate.TryExclude(TimeSpan.FromSeconds(5), out _)); }
        else { Assert.Null(await planned.PrepareStopAsync(TimeSpan.FromMilliseconds(50))); }
        var handOver = HandOver(planned);

        var answer = handOver.Accept();
        await handOver.LeaveAsync();

        Assert.Equal(new HandOverResult(true, 2500), answer);
        Assert.Equal(1, Volatile.Read(ref stops));
        Assert.Equal(state != "journal-doubt", logged.Any(m => m.Contains("still in progress") && m.Contains("leaving all the same")));
        Assert.True(other is null || !other.IsCompleted);
    }

    // Copilot on #8507: the answer may stall on the pipe, so the close comes with the ask, before any reply is sent.
    [Fact]
    public void The_ask_itself_closes_the_host_to_new_work()
    {
        var planned = Planned();

        Assert.NotNull(HandOver(planned).Accept());

        Assert.True(planned.HandedOver);
        Assert.Null(gate.TryEnterDelivery());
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

    // Copilot on #8507 (#9353): an answer stalled on the pipe never reaches the reply's callback, so the host would be ended
    // at its deadline without the stop that prepares the next host (PrepareForReplacement). The answer gets a head start;
    // the same stop then follows whether it was sent or not.
    [Fact]
    public async Task An_answer_stalled_on_the_pipe_still_stops_the_host_before_its_deadline()
    {
        var handOver = HandOver(Planned());

        handOver.Accept();
        time.Advance(SupervisorHandOver.HeadStart);
        await stopped.Task.WaitAsync(Patience);
        await handOver.LeaveAsync();

        Assert.Equal((1, 0), (Volatile.Read(ref stops), Volatile.Read(ref exits)));
    }

    [Fact]
    public async Task A_second_ask_is_answered_with_what_is_left_and_neither_restarts_the_clock_nor_stops_twice()
    {
        var handOver = HandOver(Planned());
        Assert.Equal(2500, handOver.Accept()!.WithinMs);
        time.Advance(TimeSpan.FromMilliseconds(1000));

        var again = handOver.Accept();
        await handOver.LeaveAsync(); // the head start's was the first
        await stopped.Task.WaitAsync(Patience);

        Assert.Equal(new HandOverResult(true, 1500), again);
        Assert.Equal(1, Volatile.Read(ref stops));
        time.Advance(TimeSpan.FromMilliseconds(1499));
        Assert.Equal(0, Volatile.Read(ref exits));
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, Volatile.Read(ref exits));
        time.Advance(SupervisorHandOver.LeaveWithin); // the second ask set no clock of its own
        Assert.Equal(1, Volatile.Read(ref exits));
    }

    // Q43: a second ask does not read the switch file again: changed or unreadable since, it still answers what is left.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_second_ask_answers_leaving_whatever_the_switch_file_now_says(bool unreadable)
    {
        var handOver = new SupervisorHandOver(() => owns ? true : unreadable ? throw new IOException("switch file") : false,
            _ => Task.FromResult(true), () => { }, () => { }, time, logged.Add);
        Assert.NotNull(handOver.Accept());
        time.Advance(TimeSpan.FromMilliseconds(400));
        owns = false;

        Assert.Equal(new HandOverResult(true, 2100), handOver.Accept());
        Assert.Contains("handing over: asked again; already leaving", logged);
    }
    // Copilot on #10795: an ask paused in the switch-file read while another is accepted answers leaving too, never "unknown op".
    [Fact]
    public async Task An_ask_whose_switch_file_read_straddles_an_accepted_one_answers_leaving()
    {
        using ManualResetEventSlim reading = new(), release = new();
        var calls = 0;
        var handOver = new SupervisorHandOver(() => { if (Interlocked.Increment(ref calls) == 1) { reading.Set(); release.Wait(Patience); return false; } return true; },
            _ => Task.FromResult(true), () => { }, () => { }, time, logged.Add);
        var paused = Task.Run(handOver.Accept);
        Assert.True(reading.Wait(Patience));
        Assert.NotNull(handOver.Accept());
        release.Set();

        Assert.NotNull(await paused.WaitAsync(Patience));
    }

    // Copilot on #10795: the stop comes before the log and the exit, whether the close blocks (still waited for) or hangs, or the log blocks.
    [Theory]
    [InlineData("close-blocks")]
    [InlineData("close-hangs-answer-stalled")]
    [InlineData("log-blocks")]
    public async Task The_stop_is_asked_for_before_the_exit_whatever_blocks(string fault)
    {
        using var release = new ManualResetEventSlim();
        var (asked, closed, at) = (time.GetTimestamp(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), TimeSpan.Zero);
        var handOver = new SupervisorHandOver(() => true, _ => { closed.SetResult(); return fault == "close-blocks" ? Task.FromResult(release.Wait(Timeout.Infinite))
                : fault == "log-blocks" ? Task.FromResult(false) : new TaskCompletionSource<bool>().Task; },
            () => { at = time.GetElapsedTime(asked); Interlocked.Increment(ref stops); stopped.TrySetResult(); }, () => Interlocked.Increment(ref exits), time,
            m => { if (fault == "log-blocks" && m.Contains("still in progress")) { release.Wait(Timeout.Infinite); } });
        _ = Task.Run(handOver.Accept);
        await closed.Task.WaitAsync(Patience); // Q43: event-driven, so a stalled pool cannot carry the clock past the exit
        if (fault == "log-blocks") { _ = Task.Run(handOver.LeaveAsync); await stopped.Task.WaitAsync(Patience); } // its log blocks off this thread
        time.Advance(SupervisorHandOver.HeadStart); time.Advance(SupervisorHandOver.Grace);
        await stopped.Task.WaitAsync(Patience);
        release.Set();

        Assert.Equal((1, 0), (Volatile.Read(ref stops), Volatile.Read(ref exits)));
        Assert.True(fault == "log-blocks" || at >= SupervisorHandOver.HeadStart + SupervisorHandOver.Grace);
    }
    // A stop that hangs, throws, or a close that never answers: the host said it was leaving, and it leaves.
    [Theory]
    [InlineData("close-hangs")]
    [InlineData("close-throws")]
    [InlineData("stop-throws")]
    public async Task The_host_is_out_by_its_own_clock_whatever_the_stop_does(string fault)
    {
        var never = new TaskCompletionSource<bool>();
        var handOver = new SupervisorHandOver(() => true,
            _ => fault == "close-hangs" ? never.Task : fault == "close-throws" ? throw new InvalidOperationException("close") : Task.FromResult(true),
            () => { Interlocked.Increment(ref stops); if (fault == "stop-throws") { throw new ObjectDisposedException("stop"); } },
            () => Interlocked.Increment(ref exits), time, logged.Add);

        handOver.Accept();
        var leaving = handOver.LeaveAsync();
        time.Advance(SupervisorHandOver.Grace + SupervisorHandOver.Grace);
        await leaving.WaitAsync(Patience);

        // The stop is still asked for after a close that failed or never answered.
        Assert.Equal(1, Volatile.Read(ref stops));
        Assert.Equal(0, Volatile.Read(ref exits));
        time.Advance(SupervisorHandOver.LeaveWithin);
        Assert.Equal(1, Volatile.Read(ref exits));
    }

    // Dark: where the installation is not the supervisor's, or its switch file cannot be read, nothing is closed, armed or stopped.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Where_updates_are_not_the_supervisors_an_ask_is_not_taken(bool unreadable)
    {
        owns = false;
        var planned = Planned();
        var handOver = new SupervisorHandOver(() => unreadable ? throw new IOException("switch file") : owns, planned.CloseForHandOverAsync,
            () => Interlocked.Increment(ref stops), () => Interlocked.Increment(ref exits), time, logged.Add);

        Assert.Null(handOver.Accept());

        time.Advance(SupervisorHandOver.LeaveWithin + SupervisorHandOver.LeaveWithin);
        Assert.Equal((0, 0, false), (Volatile.Read(ref stops), Volatile.Read(ref exits), planned.HandedOver));
        Assert.Empty(logged);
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
            Assert.False(SupervisorHandOver.Owns(Path.Combine(slot, "bin", "Debug")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // host.handover on the pipe (HostControl). Dark: where the installation is not the supervisor's the op is not there at
    // all, as on a host from before it.
    [Fact]
    public async Task Where_updates_are_not_the_supervisors_the_op_answers_as_a_host_without_it()
    {
        owns = false;
        var channel = new AgentPipeLaunchTests.Chan();

        Assert.Null(await Control(HandOver(Planned())).HandleAsync(channel, HostUpdateOps.HandOver, default));
        Assert.Null(await new HostControl(Options()).HandleAsync(channel, HostUpdateOps.HandOver, default));

        time.Advance(SupervisorHandOver.LeaveWithin + SupervisorHandOver.LeaveWithin);
        Assert.Equal((0, 0), (Volatile.Read(ref stops), Volatile.Read(ref exits)));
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
        var planned = Planned();
        var handler = LocalApi.Handler(null!, Control(HandOver(planned)), new FixedCallerGuard(new Caller(kind, "the caller")));
        var asking = handler(new AgentPipeLaunchTests.Chan(), HostUpdateOps.HandOver, default);

        if (accepted) { Assert.IsType<ChannelReply>(await asking); }
        else { Assert.StartsWith("refused:", (await Assert.ThrowsAsync<InvalidOperationException>(() => asking)).Message); }
        Assert.Equal(accepted, planned.HandedOver);
    }

    HostControl Control(SupervisorHandOver handOver) => new(Options()) { HandOver = handOver };

    static HostControlOptions Options() => new()
    {
        Profile = "test", Folder = Path.GetTempPath(), Version = "0.1.0", Running = new(false),
        Machine = new("machine", "Fixture", "windows", "0.1.0"),
        SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { },
        Stop = () => throw new InvalidOperationException("a hand-over stops through its own stop"), Restart = () => { },
        PrepareStop = () => Task.FromResult<IDisposable?>(null), PrepareUpdateStop = (_, _, _) => Task.FromResult<IDisposable?>(null),
    };
}

using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #8403 (epic #8397): the host's proof of its own start. Fake clock, fake host; the file is real, in a temp installation.
public sealed class ProofReportTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("proof-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 18, 20, 0, 0, TimeSpan.Zero));
    readonly List<string> logged = [];
    readonly List<string> headless = [];
    readonly List<string> keepers = [];
    bool serving = true, pipe = true, late, probeHolds;
    Action? midLook; // run at the first read of the relay: as a look builds its report, after it decided `final`
    // How long the pipe probe takes on the fake clock; and, with a store read held, the reads run and those settled (ended or held).
    TimeSpan probe;
    int reads, settled;
    SessionStopSafetySnapshot? pass = Pass();
    RelayState relay = RelayState.Connecting;
    string? fault, throws;
    ManualResetEventSlim? blocked;

    public void Dispose() => Directory.Delete(root, recursive: true);

    string Payload => Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.2-" + new string('a', 64))).FullName;

    static SessionStopSafetySnapshot Pass(params (string Id, int? Pid)[] sessions) => new(2, null, [.. sessions.Select(s => new SessionStopSafety(
        new Session { Id = s.Id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new() },
        s.Pid is { } pid ? new SessionProcess(pid, DateTimeOffset.UnixEpoch) : null, true, true))]);

    ProofReport Report() => new(new ProofInputs
    {
        Version = "0.1.2", Payload = Payload, Profile = "default", Serving = () => serving,
        PipeAnswers = _ => { if (probeHolds) { Hold(); } time.Advance(late ? ProofReport.Within + TimeSpan.FromSeconds(1) : probe); return pipe ? Task.FromResult(true) : new TaskCompletionSource<bool>().Task; },
        Pass = () => throws == "pass" ? throw new IOException("pass") : pass,
        Headless = id => { if (throws != "keepers") { Hold(); } return throws == "headless" ? throw new IOException("store") : headless.Contains(id); },
        KeeperSessions = () => { if (throws == "keepers") { Hold(); throw new IOException("store"); } lock (keepers) { return [.. keepers]; } },
        Relay = () => { (midLook, var run) = (null, midLook); run?.Invoke(); return relay; }, StoreFault = () => fault, Self = () => (4120, 638700000000000000), Time = time,
        Off = call => { if (blocked is null) { call(); return; } Interlocked.Increment(ref reads); Task.Run(() => { try { call(); } finally { Interlocked.Increment(ref settled); } }); }, Waiting = wait => waits.Writer.TryWrite(wait),
    }, m => { lock (logged) { logged.Add(m); } });

    // A read held by the test counts as settled while it is held: the clock then moves on without it.
    void Hold() { if (blocked is null) { return; } Interlocked.Increment(ref settled); blocked.Wait(); Interlocked.Decrement(ref settled); }

    // Each wait the report is about to make on the clock, and how long: the clock moves only once the report waits on it.
    readonly System.Threading.Channels.Channel<TimeSpan> waits = System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();

    // Runs the report to its end, moving the clock only when the report waits on it, by as much as it waits; `during`
    // runs at the fifth wait.
    async Task<TimeSpan> RunAsync(ProofReport report, Action? during = null)
    {
        var began = time.GetUtcNow();
        // Off this thread, as Start runs it: a report that blocks fails here rather than hanging the test.
        var running = Task.Run(() => report.RunAsync(CancellationToken.None));
        for (var looks = 0; looks < 400; looks++)
        {
            var next = waits.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            if (await Task.WhenAny(running, next) == running) { break; }
            var wait = await next;
            if (looks == 4) { during?.Invoke(); }
            // Every read off the look has ended, or is one the test holds, before the clock moves.
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref settled) >= Volatile.Read(ref reads), TimeSpan.FromSeconds(30)), "a read neither ended nor was held");
            time.Advance(wait);
        }
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        // How long the report took by its own account, not by how far this loop then moved the clock.
        return report.Now().At - began;
    }

    [Fact]
    public async Task A_start_with_no_switch_and_no_relay_is_reported_as_serving_at_once()
    {
        pass = Pass(("typed-1", 100), ("typed-2", 200));
        var report = Report();
        // Named from the first answer, before any look: never pid 0 to a caller that binds on it.
        Assert.Equal((4120, false), (report.Now().Pid, report.Now().Final));

        var took = await RunAsync(report);

        var proof = report.Now();
        Assert.Equal(("0.1.2", "slots/0.1.2-" + new string('a', 64), "default", 4120, 638700000000000000), (proof.Version, proof.Folder, proof.Profile, proof.Pid, proof.Started));
        Assert.Equal((true, true, true, true, 2, 0), (proof.Final, proof.PipeAnswered, proof.StoresOpen, proof.Reattached, proof.Sessions, proof.Keepers));
        Assert.Empty(proof.Unresolved);
        // Reported, never required: the relay is still connecting, and the proof is final and serving.
        Assert.True(proof.ToProof() is { Serving: true, RelayConnected: false });
        relay = RelayState.Connected;
        Assert.Equal(RelayState.Connected, report.Now().Relay);
        Assert.True(took < TimeSpan.FromSeconds(1), $"final after {took}");
        Assert.Contains("proof: serving", Assert.Single(logged));
    }

    [Theory]
    [InlineData("pipe")]
    [InlineData("stores")]
    [InlineData("sessions")]
    // A probe that answers only once the 20 s are over (it blocked, and answered synchronously) proves nothing (Copilot, #10780).
    [InlineData("late")]
    public async Task Each_thing_the_host_controls_is_required_and_what_is_missing_at_20_s_is_said(string missing)
    {
        (pipe, serving, pass, late) = (missing != "pipe", missing != "stores", missing == "sessions" ? null : pass, missing == "late");
        var report = Report();

        var took = await RunAsync(report);

        var proof = report.Now();
        Assert.Equal(ProofReport.Within + (late ? TimeSpan.FromSeconds(1) : TimeSpan.Zero), took);
        Assert.True(proof.Final);
        Assert.False(proof.ToProof().Serving);
        Assert.Equal((missing is not ("pipe" or "stores" or "late"), missing != "stores", missing is "pipe" or "late"), (proof.PipeAnswered, proof.StoresOpen, proof.Reattached));
        Assert.Contains("proof: not serving", Assert.Single(logged));
    }

    // Copilot on #10780: a look begins the keeper read and used to go final before that read's answer was in.
    [Fact]
    public async Task The_report_is_not_final_before_a_keeper_read_is_in()
    {
        pass = Pass();
        keepers.Add("headless-9");
        var report = Report();

        await RunAsync(report);

        Assert.True(report.Now() is { Final: true, Keepers: 1 });
    }

    // Copilot on #10780: no wait runs past what is left of the 20 s, so a probe that takes a moment cannot push the final report later.
    // Copilot on #10780: the 20 s can run out between deciding `final` and the wait after it; a negative wait threw there.
    [Fact]
    public async Task A_deadline_that_passes_during_a_look_still_ends_in_a_final_report()
    {
        pass = Pass(("headless-1", 300));
        headless.Add("headless-1");
        midLook = () => time.Advance(ProofReport.Within + TimeSpan.FromSeconds(1));
        var report = Report();
        await RunAsync(report);
        Assert.True(report.Now() is { Final: true } proof && proof.ToProof().Serving);
    }

    [Fact]
    public async Task A_probe_that_takes_a_moment_does_not_push_the_final_report_past_20_s()
    {
        pass = Pass(("headless-1", 300));
        headless.Add("headless-1");
        probe = TimeSpan.FromMilliseconds(100);

        Assert.Equal(ProofReport.Within, await RunAsync(Report()));
    }

    [Fact]
    public async Task A_headless_session_whose_keeper_is_not_back_is_named_and_does_not_fail_the_proof()
    {
        pass = Pass(("typed-1", 100), ("headless-1", 300), ("headless-2", 400));
        headless.AddRange(["headless-1", "headless-2"]);
        keepers.Add("headless-1");
        var report = Report();
        HostProof? early = null;

        var took = await RunAsync(report, during: () => early = report.Now());

        // Serving from the first looks, with the missing keeper named and the report not yet final.
        Assert.True(early is { Final: false, Keepers: 1 } && early.ToProof().Serving);
        Assert.Equal(["session headless-2: its keeper has not registered"], early!.Unresolved);
        Assert.Equal(ProofReport.Within, took);
        Assert.True(report.Now() is { Final: true, Keepers: 1, Sessions: 3 });
    }

    [Fact]
    public async Task The_report_is_final_as_soon_as_the_last_keeper_registers()
    {
        pass = Pass(("headless-1", 300));
        headless.Add("headless-1");
        var report = Report();

        var took = await RunAsync(report, during: () => { lock (keepers) { keepers.Add("headless-1"); } });

        Assert.True(took < TimeSpan.FromSeconds(3), $"final after {took}");
        Assert.True(report.Now() is { Final: true, Keepers: 1, Unresolved.Count: 0 });
    }

    [Fact]
    public async Task What_is_not_resolved_is_named_and_bounded_and_none_of_it_fails_the_proof()
    {
        pass = Pass([.. Enumerable.Range(0, 50).Select(i => ($"lost-{i}", (int?)null))]) with { Held = new DiscoveryHeld("copilot could not be listed", [AgentKind.Copilot]) };
        fault = "the account's store cannot open";
        var report = Report();

        await RunAsync(report);

        var proof = report.Now();
        Assert.Equal(HostProof.MostUnresolved, proof.Unresolved.Count);
        Assert.Equal(["discovery held: copilot could not be listed", "inbox store: the account's store cannot open", "session lost-0: its process is unknown"], proof.Unresolved.Take(3));
        Assert.Equal("and 21 more", proof.Unresolved[^1]);
        Assert.True(proof.ToProof().Serving);
    }

    // A pass that is under way (null) after one that completed is not "no pass": the last whole one stands at the deadline.
    [Fact]
    public async Task A_pass_under_way_at_the_deadline_does_not_undo_the_last_whole_one()
    {
        pass = Pass(("headless-1", 300));
        headless.Add("headless-1");
        var report = Report();

        await RunAsync(report, during: () => pass = null);

        Assert.True(report.Now() is { Final: true, Reattached: true, Sessions: 1 } proof && proof.ToProof().Serving);
    }

    // Whether a session is headless, unread for a moment, is asked again: it is not taken as "typed" and dropped.
    [Fact]
    public async Task A_session_whose_kind_could_not_be_read_at_first_is_asked_again()
    {
        pass = Pass(("headless-1", 300));
        headless.Add("headless-1");
        throws = "headless";
        var report = Report();

        var took = await RunAsync(report, during: () => throws = null);

        Assert.Equal(ProofReport.Within, took);
        Assert.Equal(["session headless-1: its keeper has not registered"], report.Now().Unresolved);
    }

    // A store that blocks (InboxStore.Open waits on its mutex) leaves what it would say unread, never the report late: the
    // final one is still said at 20 s, naming what could not be read. #8510 read the keepers on the look itself (Q12's P2);
    // a pipe probe that blocks before it returns its task is run off the look as well (it then proves nothing).
    [Theory]
    [InlineData("headless", "session headless-1: whether it is headless could not be read")]
    [InlineData("keepers", "session headless-1: its keeper has not registered")]
    [InlineData("probe", "session headless-1: whether it is headless could not be read")]
    public async Task A_store_read_that_blocks_does_not_hold_the_final_report_past_its_deadline(string read, string unresolved)
    {
        pass = Pass(("headless-1", 300));
        headless.Add("headless-1");
        (throws, probeHolds) = (read == "keepers" ? "keepers" : null, read == "probe");
        blocked = new ManualResetEventSlim(false);
        try
        {
            var report = Report();

            var took = await RunAsync(report);

            Assert.Equal(ProofReport.Within, took);
            Assert.True(report.Now() is { Final: true } proof && proof.ToProof().Serving == (read != "probe"));
            Assert.Equal([unresolved], report.Now().Unresolved);
        }
        finally { blocked.Set(); }
    }

    // Each whole pass is the membership: a session a later pass adds is classified and awaited, and one it drops is not.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sessions_a_later_pass_adds_or_drops_are_reconciled(bool adds)
    {
        pass = adds ? Pass(("headless-1", 300)) : Pass(("headless-1", 300), ("headless-2", 400));
        headless.AddRange(["headless-1", "headless-2"]);
        var report = Report();

        var took = await RunAsync(report, during: () =>
        {
            lock (keepers) { keepers.Add("headless-1"); }
            pass = adds ? Pass(("headless-1", 300), ("headless-2", 400)) : Pass(("headless-1", 300));
        });

        if (adds)
        {
            Assert.Equal(ProofReport.Within, took);
            Assert.Equal(["session headless-2: its keeper has not registered"], report.Now().Unresolved);
        }
        else
        {
            Assert.True(took < TimeSpan.FromSeconds(3), $"final after {took}");
            Assert.True(report.Now() is { Final: true, Sessions: 1, Unresolved.Count: 0 });
        }
    }

    // A store that cannot be read for a moment is not a failed start; and whatever does stop the report stops only the report.
    [Theory]
    [InlineData("headless", true)]
    [InlineData("keepers", true)]
    [InlineData("pass", false)]
    public async Task A_part_of_the_host_that_throws_never_escapes_the_report(string part, bool serving)
    {
        pass = Pass(("typed-1", 100));
        throws = part;
        var report = Report();

        await RunAsync(report);

        Assert.Equal(serving, report.Now().ToProof().Serving);
        Assert.Contains(serving ? "proof: serving" : "proof: the report stopped (IOException)", Assert.Single(logged));
    }
}

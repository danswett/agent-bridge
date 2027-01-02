using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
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
    bool serving = true, pipe = true, writes, late, probeHolds, freshHolds;
    Action? midLook; // run at the first read of the relay: as a look builds its report, after it decided `final`
    TimeSpan probe; // how long the pipe probe takes on the fake clock
    SessionStopSafetySnapshot? pass = Pass();
    RelayState relay = RelayState.Connecting;
    string? fault, throws;
    ManualResetEventSlim? blocked;
    TaskCompletionSource? fresh;
    IReadOnlyList<CutSend>? cut = [];

    public void Dispose() => Directory.Delete(root, recursive: true);

    // A look publishes only a proof that says something new: two proofs that say different things never read as the same.
    [Fact]
    public void Different_counts_or_lines_are_never_said_the_same()
    {
        HostProof Of(int sessions, int keepers, params string[] unresolved) => new("0.1.2", "current", "default", 4120, 1, DateTimeOffset.UnixEpoch,
            false, true, true, true, RelayState.Connecting, sessions, keepers, unresolved);

        Assert.NotEqual(ProofReport.Said(Of(21, 3)), ProofReport.Said(Of(2, 13)));
        Assert.NotEqual(ProofReport.Said(Of(1, 1, "a|b")), ProofReport.Said(Of(1, 1, "a", "b")));
        Assert.Equal(ProofReport.Said(Of(2, 13, "a")), ProofReport.Said(Of(2, 13, "a") with { At = DateTimeOffset.UnixEpoch.AddSeconds(5) }));
    }

    string Payload => Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.2-" + new string('a', 64))).FullName;

    // The host Report() names, as a supervisor sees it running.
    static readonly HostSeen Seen = new("default", 4120, 638700000000000000, "0.1.2", null);

    static SessionStopSafetySnapshot Pass(params (string Id, int? Pid)[] sessions) => new(2, null, [.. sessions.Select(s => new SessionStopSafety(
        new Session { Id = s.Id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new() },
        s.Pid is { } pid ? new SessionProcess(pid, DateTimeOffset.UnixEpoch) : null, true, true))]);

    ProofReport Report() => new(new ProofInputs
    {
        Version = "0.1.2", Payload = Payload, Profile = "default", Root = writes ? root : null, Serving = () => serving,
        PipeAnswers = _ => { if (probeHolds) { Hold(); } time.Advance(late ? ProofReport.Within + TimeSpan.FromSeconds(1) : probe); return pipe ? Task.FromResult(true) : new TaskCompletionSource<bool>().Task; },
        Pass = () => throws == "pass" ? throw new IOException("pass") : pass,
        Headless = id => { if (throws != "keepers") { Hold(); } return throws == "headless" ? throw new IOException("store") : headless.Contains(id); },
        KeeperSessions = () => { if (throws == "keepers") { Hold(); throw new IOException("store"); } lock (keepers) { return [.. keepers]; } },
        Relay = () => { (midLook, var run) = (null, midLook); run?.Invoke(); return relay; }, StoreFault = () => fault, Self = () => (4120, 638700000000000000), Time = time,
        Off = call => { if (blocked is null) { call(); return; } Park(call); }, Waiting = wait => waits.Writer.TryWrite(wait),
        Fresh = _ => { if (freshHolds) { Hold(); } return fresh?.Task ?? Task.CompletedTask; }, CutSends = () => cut,
    }, m => { lock (logged) { logged.Add(m); } });

    // With a read held, Off runs each read on its own thread and returns once it has ended (its answer in, as inline) or
    // parked at the hold. Pooled reads ended on their own schedule, and a probe's answer could miss its wait (Copilot).
    [ThreadStatic] static ManualResetEventSlim? parked;
    static void Park(Action call)
    {
        var done = new ManualResetEventSlim();
        new Thread(() => { parked = done; try { call(); } finally { done.Set(); } }) { IsBackground = true }.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(30)), "a read neither ended nor was held");
    }
    void Hold() { if (blocked is null) { return; } parked?.Set(); blocked.Wait(); }

    // Each wait the report is about to make on the clock, and how long: the clock moves only once the report waits on it.
    readonly System.Threading.Channels.Channel<TimeSpan> waits = System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();

    // Runs the report to its end, moving the clock only when the report waits on it, by as much as it waits; `during`
    // runs at the first wait where `when` holds (the fifth wait, without one), and must run.
    async Task<TimeSpan> RunAsync(ProofReport report, Action? during = null, Func<bool>? when = null)
    {
        var ran = during is null;
        var began = time.GetUtcNow();
        // Off this thread, as Start runs it: a report that blocks fails here rather than hanging the test.
        var running = Task.Run(() => report.RunAsync(CancellationToken.None));
        for (var looks = 0; looks < 400; looks++)
        {
            var next = waits.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            if (await Task.WhenAny(running, next) == running) { break; }
            var wait = await next;
            if (!ran && (when?.Invoke() ?? looks == 4)) { ran = true; during!(); }
            time.Advance(wait);
        }
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(ran, "the moment 'during' waits for never came");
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

    // Copilot on #10780: no wait runs past what is left of the 20 s (a probe that took a moment once pushed the final report
    // later), and the 20 s running out between deciding `final` and that wait (a negative wait threw there) still ends final.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_final_report_is_said_at_20_s_however_the_budget_runs_out(bool midLookRunsOut)
    {
        pass = Pass(("headless-1", 300));
        headless.Add("headless-1");
        if (midLookRunsOut) { midLook = () => time.Advance(ProofReport.Within + TimeSpan.FromSeconds(1)); } else { probe = TimeSpan.FromMilliseconds(100); }
        var report = Report();
        var took = await RunAsync(report);
        Assert.True(report.Now() is { Final: true } proof && proof.ToProof().Serving);
        Assert.True(midLookRunsOut || took == ProofReport.Within, $"final after {took}");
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

    // Copilot on #10781: the pass the host's start took came before it could tell headless sessions apart (their keepers'
    // `copilot --acp` runtimes), so only a pass the report asks for counts, and resumed sessions are not left out.
    [Fact]
    public async Task Only_a_pass_after_the_report_began_says_the_sessions_are_back()
    {
        pass = Pass(("typed-1", 100));
        fresh = new();
        var report = Report();
        HostProof? early = null;

        await RunAsync(report, during: () => { early = report.Now(); pass = Pass(("typed-1", 100), ("headless-1", 300)); fresh.SetResult(); });

        Assert.True(early is { Reattached: false, Sessions: 0, Final: false });
        Assert.True(report.Now() is { Reattached: true, Sessions: 2, Final: true } proof && proof.ToProof().Serving);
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
    // a pipe probe or the fresh pass's ask that blocks before it returns its task is run off the look as well (Copilot,
    // #10781: SearchAfreshAsync runs discovery, store reads included, before it returns), and then proves nothing.
    [Theory]
    [InlineData("headless", "session headless-1: whether it is headless could not be read")]
    [InlineData("keepers", "session headless-1: its keeper has not registered")]
    [InlineData("probe", "session headless-1: whether it is headless could not be read")]
    [InlineData("fresh", null)]
    public async Task A_store_read_that_blocks_does_not_hold_the_final_report_past_its_deadline(string read, string? unresolved)
    {
        pass = Pass(("headless-1", 300));
        headless.Add("headless-1");
        (throws, probeHolds, freshHolds) = (read == "keepers" ? "keepers" : null, read == "probe", read == "fresh");
        blocked = new ManualResetEventSlim(false);
        try
        {
            var report = Report();

            var took = await RunAsync(report);

            Assert.Equal(ProofReport.Within, took);
            Assert.True(report.Now() is { Final: true } proof && proof.ToProof().Serving == (read is not ("probe" or "fresh")));
            Assert.Equal(unresolved is null ? [] : [unresolved], report.Now().Unresolved);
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

    // Dark: the report runs, and is written, only where update-owner.json names the supervisor.
    [Theory]
    [InlineData("{\"Owner\":\"supervisor\"}", true)]
    [InlineData("{\"Owner\":\"app\"}", false)]
    [InlineData(null, false)]
    public void The_report_has_a_root_only_where_the_supervisor_owns_updates(string? owner, bool owns)
    {
        if (owner is not null) { File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), owner); }
        Assert.Equal(owns ? root : null, ProofReport.SupervisorRoot(Payload));
        Assert.Null(ProofReport.SupervisorRoot(Path.Combine(root, "elsewhere")));
    }

    [Fact]
    public async Task With_a_root_the_report_is_also_a_file_beside_the_record_replacing_what_the_last_start_left()
    {
        writes = true;
        File.WriteAllText(InstallStateFile.ProofPath(root, "default")!, "{\"version\":\"0.1.1\",\"pid\":1,\"final\":true,\"pipeAnswered\":true,\"storesOpen\":true,\"reattached\":true}");
        pass = Pass(("typed-1", 100), ("headless-1", 300));
        headless.Add("headless-1");
        var report = Report();
        HostProof? early = null;

        // Once the file names the missing keeper, whatever look wrote it; the keeper then registers.
        await RunAsync(report, during: () => { lock (keepers) { keepers.Add("headless-1"); } }, when: () => (early = InstallStateFile.ReadProof(root, Seen))?.Unresolved.Contains("session headless-1: its keeper has not registered") == true);

        // Written before it is final, so a supervisor with no pipe sees it as it comes.
        Assert.True(early is { Pid: 4120, Final: false, Keepers: 0 } && early.ToProof().Serving);
        Assert.Equal(["session headless-1: its keeper has not registered"], early!.Unresolved);
        var read = InstallStateFile.ReadProof(root, Seen)!;
        var said = report.Now();
        Assert.Equal((said.Version, said.Folder, said.Pid, said.Started, said.At, true, 2), (read.Version, read.Folder, read.Pid, read.Started, read.At, read.Final, read.Sessions));
        Assert.Equal(["host-proof.default.json", "slots"], Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    // #8403: the typed sends the last host was ended in (TypedSendMarks) are in this start's proof, for the supervisor to show.
    [Fact]
    public async Task The_sends_the_last_host_was_ended_in_are_in_the_proof_and_its_file()
    {
        writes = true;
        cut = null; // Copilot on #10798: not read yet, so the report does not go final without them

        var report = Report();
        await RunAsync(report, during: () => cut = [new(7, ["1a2b3c4d"], null)]);

        Assert.Equal(7, Assert.Single(report.Now().CutSends!).Pid);
        Assert.Equal("1a2b3c4d", Assert.Single(Assert.Single(InstallStateFile.ReadProof(root, Seen)!.CutSends!).Sessions));
    }

    // R8 P2 on #8510: a write that fails (the file held open) is tried again at each look, so the supervisor is not left
    // reading the last start's report. Copilot on #10781: the final report's write is tried again for as long again, and
    // a file held past that is given up on and said.
    [WindowsFact("holding the file stops its replacement only on Windows")]
    public Task A_report_that_cannot_be_written_for_a_moment_is_written_once_it_can_be() => HeldAsync("a look");

    [WindowsFact("holding the file stops its replacement only on Windows")]
    public Task A_final_report_that_cannot_be_written_at_first_is_written_once_it_can_be() => HeldAsync("final");

    [WindowsFact("holding the file stops its replacement only on Windows")]
    public Task A_final_report_held_out_past_its_retries_is_given_up_on_and_said() => HeldAsync("never");

    async Task HeldAsync(string until)
    {
        writes = true;
        var path = InstallStateFile.ProofPath(root, "default")!;
        File.WriteAllText(path, "{\"version\":\"0.1.1\",\"pid\":4120,\"started\":638700000000000000,\"final\":true}");
        pass = Pass(("typed-1", 100));
        var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var report = Report();

            // Released once the failed write has been said, or once the report is final (its retries then under way).
            await RunAsync(report, during: until == "never" ? null : held.Dispose,
                when: until == "final" ? () => report.Now().Final : () => { lock (logged) { return logged.Count > 0; } });

            held.Dispose();
            var read = InstallStateFile.ReadProof(root, Seen)!;
            Assert.Equal(until == "never" ? "0.1.1" : "0.1.2", read.Version);
            Assert.Equal(["proof: the report beside the record could not be written; it is tried again at each look, and the pipe still answers it",
                until == "never" ? "proof: the final report beside the record could not be written; the pipe still answers it" : "proof: the report beside the record is written again"],
                logged.Where(m => !m.StartsWith("proof: serving", StringComparison.Ordinal)));
            // Given up on exactly when the retries' own 20 s are over, by the fake clock.
            if (until == "never") { Assert.Equal(ProofReport.Within, time.GetUtcNow() - report.Now().At); }
        }
        finally { held.Dispose(); }
    }
    // The root launcher is classified as the update observer, which may restart for a switch and read nothing else; the
    // proof is what the supervisor reads, so it is the one read the observer is let through for (Copilot, #10781).
    [Theory]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.UpdateObserver)]
    public async Task Host_proof_is_unknown_without_a_report_and_asked_on_the_pipe_counts_as_the_pipe_answering(CallerKind caller)
    {
        pipe = false;
        var control = new HostControl(new HostControlOptions
        {
            Profile = "default", Folder = root, Version = "0.1.2", Running = new(false), Machine = new("machine", "Fixture", "windows", "0.1.2"),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { }, Stop = () => { }, Restart = () => { },
        });
        // Any caller the pipe admits may read it, as host.status: the supervisor needs no standing the host does not yet give it.
        var handler = LocalApi.Handler(null!, control, new Script(caller));
        Assert.Null(await handler(new AgentPipeLaunchTests.Chan(), HostUpdateOps.Proof, default));
        var report = control.Proof = Report();

        var before = Assert.IsType<HostProof>(await handler(new AgentPipeLaunchTests.Chan(), HostUpdateOps.Proof, default));
        await RunAsync(report);
        relay = RelayState.Connected;
        var after = Assert.IsType<HostProof>(await handler(new AgentPipeLaunchTests.Chan(), HostUpdateOps.Proof, default));

        Assert.Equal((4120, true, false, false, false), (before.Pid, before.PipeAnswered, before.StoresOpen, before.Reattached, before.Final));
        Assert.False(report.Now().PipeAnswered);
        Assert.Equal((true, true, true, RelayState.Connected), (after.PipeAnswered, after.StoresOpen, after.Final, after.Relay));
        if (caller == CallerKind.UpdateObserver)
        { await Assert.ThrowsAsync<InvalidOperationException>(() => handler(new AgentPipeLaunchTests.Chan(), HostOps.Status, default)); }
    }

    sealed class Script(CallerKind kind) : ICallerGuard
    {
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => new(kind, "a script");
    }
}

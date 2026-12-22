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
    bool serving = true, pipe = true;
    SessionStopSafetySnapshot? pass = Pass();
    RelayState relay = RelayState.Connecting;
    string? fault, throws;
    ManualResetEventSlim? blocked;
    IReadOnlyList<CutSend> cut = [];

    public void Dispose() => Directory.Delete(root, recursive: true);

    // The host Report() names, as a supervisor sees it running.
    static readonly HostSeen Seen = new("default", 4120, 638700000000000000, "0.1.2", null);

    string Payload => Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.2-" + new string('a', 64))).FullName;

    void SupervisorOwns() => File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), "{\"Owner\":\"supervisor\"}");

    static SessionStopSafetySnapshot Pass(params (string Id, int? Pid)[] sessions) => new(2, null, [.. sessions.Select(s => new SessionStopSafety(
        new Session { Id = s.Id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new() },
        s.Pid is { } pid ? new SessionProcess(pid, DateTimeOffset.UnixEpoch) : null, true, true))]);

    ProofReport Report() => new(new ProofInputs
    {
        Version = "0.1.2", Payload = Payload, Profile = "default", Serving = () => serving,
        PipeAnswers = _ => pipe ? Task.FromResult(true) : new TaskCompletionSource<bool>().Task,
        Pass = () => throws == "pass" ? throw new IOException("pass") : pass, Headless = id => { blocked?.Wait(); return throws == "headless" ? throw new IOException("store") : headless.Contains(id); },
        KeeperSessions = () => throws == "keepers" ? throw new IOException("store") : [.. keepers], Relay = () => relay, StoreFault = () => fault,
        Cut = Task.FromResult(cut), Self = () => (4120, 638700000000000000), Time = time,
    }, m => { lock (logged) { logged.Add(m); } });

    // Runs the report to its end, moving the clock a look at a time; `during` runs after the first look.
    async Task<TimeSpan> RunAsync(ProofReport report, Action? during = null)
    {
        var began = time.GetUtcNow();
        var running = report.RunAsync(CancellationToken.None);
        for (var looks = 0; !running.IsCompleted && looks < 400; looks++)
        {
            await Task.Delay(5);
            if (looks == 4) { during?.Invoke(); }
            time.Advance(TimeSpan.FromMilliseconds(250));
        }
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        // How long the report took by its own account, not by how far this loop then moved the clock.
        return report.Now().At - began;
    }

    [Fact]
    public async Task A_start_with_no_switch_no_record_and_no_relay_is_reported_as_serving_at_once()
    {
        pass = Pass(("typed-1", 100), ("typed-2", 200));
        var report = Report();

        var took = await RunAsync(report);

        var proof = report.Now();
        Assert.Equal(("0.1.2", "slots/0.1.2-" + new string('a', 64), "default", 4120, 638700000000000000), (proof.Version, proof.Folder, proof.Profile, proof.Pid, proof.Started));
        Assert.Equal((true, true, true, true, 2, 0), (proof.Final, proof.PipeAnswered, proof.StoresOpen, proof.Reattached, proof.Sessions, proof.Keepers));
        Assert.Empty(proof.Unresolved);
        // Reported, never required: the relay is still connecting, and the proof is final and serving.
        Assert.Equal(RelayState.Connecting, proof.Relay);
        Assert.True(proof.ToProof() is { Serving: true, RelayConnected: false });
        Assert.True(took < TimeSpan.FromSeconds(1), $"final after {took}");
        // Dark: nothing is written beside the record where the supervisor does not own updates.
        Assert.Equal(["slots"], Directory.GetFileSystemEntries(root).Select(Path.GetFileName));
        Assert.Contains("proof: serving", Assert.Single(logged));
    }

    [Theory]
    [InlineData("pipe")]
    [InlineData("stores")]
    [InlineData("sessions")]
    public async Task Each_thing_the_host_controls_is_required_and_what_is_missing_at_20_s_is_said(string missing)
    {
        (pipe, serving, pass) = (missing != "pipe", missing != "stores", missing == "sessions" ? null : pass);
        var report = Report();

        var took = await RunAsync(report);

        var proof = report.Now();
        Assert.Equal(ProofReport.Within, took);
        Assert.True(proof.Final);
        Assert.False(proof.ToProof().Serving);
        Assert.Equal((missing is not ("pipe" or "stores"), missing != "stores", missing is "pipe"), (proof.PipeAnswered, proof.StoresOpen, proof.Reattached));
        Assert.Contains("proof: not serving", Assert.Single(logged));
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

        // Serving from the first look, with the missing keeper named and the report not yet final.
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

        var took = await RunAsync(report, during: () => keepers.Add("headless-1"));

        Assert.True(took < TimeSpan.FromSeconds(3), $"final after {took}");
        Assert.True(report.Now() is { Final: true, Keepers: 1, Unresolved.Count: 0 });
    }

    [Fact]
    public async Task What_is_not_resolved_is_named_and_bounded_and_none_of_it_fails_the_proof()
    {
        pass = Pass([.. Enumerable.Range(0, 50).Select(i => ($"lost-{i}", (int?)null))]) with { Held = new DiscoveryHeld("copilot could not be listed", [AgentKind.Copilot]) };
        fault = "the account's store cannot open";
        cut = [new CutSend(7, ["typed-1"], time.GetUtcNow())];
        var report = Report();

        await RunAsync(report);

        var proof = report.Now();
        Assert.Equal(HostProof.MostUnresolved, proof.Unresolved.Count);
        Assert.Equal(["discovery held: copilot could not be listed", "inbox store: the account's store cannot open", "session lost-0: its process is unknown"], proof.Unresolved.Take(3));
        Assert.Equal("and 21 more", proof.Unresolved[^1]);
        Assert.Equal(cut, proof.CutSends);
        Assert.True(proof.ToProof().Serving);
    }

    [Fact]
    public async Task Where_the_supervisor_owns_updates_the_report_is_also_a_file_beside_the_record_replaced_by_the_next_start()
    {
        SupervisorOwns();
        File.WriteAllText(InstallStateFile.ProofPath(root, "default")!, "{\"version\":\"0.1.1\",\"pid\":1,\"final\":true,\"pipeAnswered\":true,\"storesOpen\":true,\"reattached\":true}");
        pass = Pass(("typed-1", 100), ("headless-1", 300));
        headless.Add("headless-1");
        var report = Report();
        HostProof? early = null;

        await RunAsync(report, during: () => { early = InstallStateFile.ReadProof(root, Seen); keepers.Add("headless-1"); });

        // Written before it is final, over what the last start left, so a supervisor with no pipe sees it as it comes.
        Assert.True(early is { Pid: 4120, Final: false, Keepers: 0 } && early.ToProof().Serving);
        Assert.Equal(["session headless-1: its keeper has not registered"], early!.Unresolved);
        var read = InstallStateFile.ReadProof(root, Seen)!;
        var said = report.Now();
        Assert.Equal((said.Version, said.Folder, said.Pid, said.Started, said.At, true, 2), (read.Version, read.Folder, read.Pid, read.Started, read.At, read.Final, read.Sessions));
        Assert.Equal(said.ToProof().Serving, read.ToProof().Serving);
        Assert.Equal(["host-proof.default.json", "slots", UpdateOwner.FileName], Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    // R8 P2 on #8510: a write that fails (the file held open for a moment) is tried again, so the supervisor is not left
    // reading the last start's report, and the final one is written once the file can be.
    [Fact]
    public async Task A_report_that_cannot_be_written_for_a_moment_is_written_once_it_can_be()
    {
        if (!OperatingSystem.IsWindows()) { return; } // holding the file stops its replacement only on Windows
        SupervisorOwns();
        var path = InstallStateFile.ProofPath(root, "default")!;
        File.WriteAllText(path, "{\"version\":\"0.1.1\",\"pid\":4120,\"started\":638700000000000000,\"final\":true}");
        pass = Pass(("typed-1", 100));
        var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var report = Report();

            await RunAsync(report, during: () => held.Dispose());

            var read = InstallStateFile.ReadProof(root, Seen)!;
            Assert.Equal(("0.1.2", true, true), (read.Version, read.Final, read.ToProof().Serving));
            Assert.Equal(["proof: the report beside the record could not be written; it is tried again at each look, and the pipe still answers it",
                "proof: the report beside the record is written again"], logged.Where(m => !m.StartsWith("proof: serving", StringComparison.Ordinal)));
        }
        finally { held.Dispose(); }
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

    // A store that blocks the headless read (InboxStore.Open waits on its mutex) leaves that session unread, never the
    // report late: the final one is still said at 20 s, naming what could not be read.
    [Fact]
    public async Task A_headless_read_that_blocks_does_not_hold_the_final_report_past_its_deadline()
    {
        pass = Pass(("headless-1", 300));
        blocked = new ManualResetEventSlim(false);
        try
        {
            var report = Report();

            var took = await RunAsync(report);

            Assert.Equal(ProofReport.Within, took);
            Assert.True(report.Now() is { Final: true } proof && proof.ToProof().Serving);
            Assert.Equal(["session headless-1: whether it is headless could not be read"], report.Now().Unresolved);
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
            keepers.Add("headless-1");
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

    // The probe the host runs against itself, against a real pipe in this process: a refusal is an answer too.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_hosts_own_probe_is_answered_by_a_pipe_that_serves_whatever_it_says(bool refuses)
    {
        var profile = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "abp-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            await using var server = LocalServer.Start(LocalEndpoint.For(profile),
                (_, _, _) => refuses ? throw new InvalidOperationException("refused: not for you") : Task.FromResult<object?>(new { ok = true }));

            Assert.True(await ProofReport.PipeAnswersAsync(profile, CancellationToken.None));
        }
        finally { Directory.Delete(profile, recursive: true); }
    }

    [Fact]
    public async Task Asked_on_the_pipe_the_answer_counts_as_the_pipe_answering_and_carries_the_relay_as_it_is_now()
    {
        pipe = false;
        var control = new HostControl(new HostControlOptions
        {
            Profile = "default", Folder = root, Version = "0.1.2", Running = new(false), Machine = new("machine", "Fixture", "windows", "0.1.2"),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { }, Stop = () => { }, Restart = () => { },
        });
        Assert.Null(await control.HandleAsync(new AgentPipeLaunchTests.Chan(), HostUpdateOps.Proof, default));
        var report = control.Proof = Report();
        // Any caller the pipe admits may read it, as host.status: the supervisor needs no standing the host does not yet give it.
        var handler = LocalApi.Handler(null!, control, new FixedCallerGuard(new Caller(CallerKind.Other, "a script")));

        var before = Assert.IsType<HostProof>(await handler(new AgentPipeLaunchTests.Chan(), HostUpdateOps.Proof, default));
        await RunAsync(report);
        relay = RelayState.Connected;
        var after = Assert.IsType<HostProof>(await handler(new AgentPipeLaunchTests.Chan(), HostUpdateOps.Proof, default));

        Assert.Equal((true, false, false, false), (before.PipeAnswered, before.StoresOpen, before.Reattached, before.Final));
        Assert.False(report.Now().PipeAnswered);
        Assert.Equal((true, true, true, RelayState.Connected), (after.PipeAnswered, after.StoresOpen, after.Final, after.Relay));
    }
}

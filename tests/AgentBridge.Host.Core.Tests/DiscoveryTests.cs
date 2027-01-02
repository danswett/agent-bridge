using System.Runtime.ExceptionServices;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Discovery;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Protocol;
using Xunit;

public class DiscoveryTests
{
    const string A = "11111111-1111-4111-8111-111111111111";
    const string B = "22222222-2222-4222-8222-222222222222";

    // An agent never installed is looked for on every pass, and a hook log never written read:
    // each absence was an exception, most of the host's 5 a second (#608).
    [Fact]
    public void Looking_for_an_agent_never_installed_and_a_hook_log_never_written_throws_nothing()
    {
        using var f = new Fixture();
        var thread = Environment.CurrentManagedThreadId;
        var thrown = new List<string>();
        void Count(object? sender, FirstChanceExceptionEventArgs e)
        {
            if (Environment.CurrentManagedThreadId == thread) { lock (thrown) { thrown.Add(e.Exception.GetType().Name); } }
        }
        CopilotDiscovery.Folder sessions, registrations;
        bool read;
        AppDomain.CurrentDomain.FirstChanceException += Count;
        try
        {
            sessions = CopilotDiscovery.ProbeFolder(Path.Combine(f.ClaudeHome, "sessions"));
            registrations = CopilotDiscovery.ProbeFolder(f.ClaudeRegistrations);
            read = new HookLogWatch(f.Runtime, "claude").Refresh();
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Count; }

        Assert.Equal((CopilotDiscovery.Folder.Absent, CopilotDiscovery.Folder.Absent, true), (sessions, registrations, read));
        Assert.Empty(thrown);
    }
    [Fact]
    public async Task A_Copilot_session_whose_lock_is_held_by_a_live_process_is_listed_with_its_workspace()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(A, lockPid: 100, name: "Plan the fixture");
        Fixture.Append(events, Copilot.User("hello", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();

        await source.RefreshAsync();

        var s = Assert.Single(source.Snapshot());
        Assert.Equal(A, s.Id);
        Assert.Equal(AgentKind.Copilot, s.Agent);
        Assert.Equal("Plan the fixture", s.Title);
        Assert.Equal("/work/repo", s.Cwd);
        Assert.Equal("octo/repo", s.Repository);
        Assert.Equal("main", s.Branch);
        Assert.Equal(100, s.ProcessId);
        Assert.Null(s.StartedAt);
    }

    [Fact]
    public async Task A_Copilot_lock_left_by_a_process_that_has_exited_is_not_a_session()
    {
        using var f = new Fixture();
        f.CopilotSession(A, lockPid: 100);
        f.Processes.Run(AgentKind.Copilot, 200);
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_resumed_Copilot_session_is_found_from_its_command_line_without_any_lock()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(A, lockPid: null);
        Fixture.Append(events, Copilot.User("resumed", 1));
        f.Processes.Run(AgentKind.Copilot, 300, $"copilot --resume --session-id {A}");
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(A, Assert.Single(source.Snapshot()).Id);
    }

    // #7432: the CLI relaunches itself (a /yolo toggle): the wrapper copilot.exe waits on a child copilot.exe given the same --session-id. One
    // session, its process the child; the wrapper is the session's too, so discovery holds nothing for it, whichever is listed first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_CLI_self_relaunch_under_one_session_id_is_one_session_and_holds_nothing(bool wrapperFirst)
    {
        using var f = new Fixture();
        f.CopilotSession(A, lockPid: 42120);
        var born = Fixture.T0.AddHours(-2);
        void Wrapper() => f.Processes.Run(AgentKind.Copilot, 7100, $"copilot --session-id {A} --banner -i go", born);
        void Child() => f.Processes.Run(AgentKind.Copilot, 42120, $"copilot --banner --yolo --session-id {A}", born.AddMinutes(30));
        if (wrapperFirst) { Wrapper(); Child(); } else { Child(); Wrapper(); }
        f.Processes.Relaunches[42120] = 7100;
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(A, Assert.Single(source.Snapshot()).Id);
        Assert.Equal(42120, source.ProcessOf(A)?.Id);
        Assert.Null(source.Held);
    }

    // #7432, failing closed: a wrapper that /resumed into another session (its lock there, its transcript newer) is that session's process,
    // never hidden as the child's.
    [Fact]
    public async Task A_relaunch_wrapper_that_resumed_another_session_keeps_it()
    {
        using var f = new Fixture();
        var born = Fixture.T0.AddHours(-2);
        f.CopilotSession(A, lockPid: 42120);
        var b = f.CopilotSession(B, lockPid: 7100, lockWrite: born.AddMinutes(1));
        Fixture.Append(b, Copilot.User("resumed", 1));
        File.SetLastWriteTimeUtc(b, Fixture.T0.UtcDateTime);
        f.Processes.Run(AgentKind.Copilot, 7100, $"copilot --session-id {A} --banner", born);
        f.Processes.Run(AgentKind.Copilot, 42120, $"copilot --banner --yolo --session-id {A}", born.AddMinutes(30));
        f.Processes.Relaunches[42120] = 7100;
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(7100, source.ProcessOf(B)?.Id);
        Assert.Equal(42120, source.ProcessOf(A)?.Id);
    }

    // #919: a /restart child that once held the wrapper's session (a historical lock there) but now resolves to another (its lock and
    // newer transcript): the wrapper is not the child's session, so it stays listed (or is held), never dropped unheld.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_restart_child_that_moved_to_another_session_never_hides_the_wrappers(bool wrapperFirst)
    {
        using var f = new Fixture();
        var born = Fixture.T0.AddHours(-2);
        f.CopilotSession(A, lockPid: 7100, lockWrite: born.AddMinutes(1));
        var old = Path.Combine(f.CopilotHome, "session-state", A, "inuse.42120.lock");
        File.WriteAllText(old, "42120");
        File.SetLastWriteTimeUtc(old, born.AddMinutes(31).UtcDateTime);
        var b = f.CopilotSession(B, lockPid: 42120, lockWrite: born.AddMinutes(40));
        Fixture.Append(b, Copilot.User("moved", 1));
        File.SetLastWriteTimeUtc(b, Fixture.T0.UtcDateTime);
        void Wrapper() => f.Processes.Run(AgentKind.Copilot, 7100, "copilot --log-dir D", born);
        void Child() => f.Processes.Run(AgentKind.Copilot, 42120, "copilot --log-dir D --yolo", born.AddMinutes(30));
        if (wrapperFirst) { Wrapper(); Child(); } else { Child(); Wrapper(); }
        f.Processes.Restarts[42120] = 7100;
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(42120, source.ProcessOf(B)?.Id);
        Assert.True(source.ProcessOf(A)?.Id == 7100 || source.Held is not null, "A is absent and unheld");
    }

    // #919: the same, but the child names the wrapper's session and holds no lock there: discovery puts it in the newer session it resumed,
    // so the wrapper's session is still the wrapper's.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_restart_child_named_without_a_lock_that_moved_on_never_hides_the_wrappers(bool wrapperFirst)
    {
        using var f = new Fixture();
        var born = Fixture.T0.AddHours(-2);
        f.CopilotSession(A, lockPid: 7100, lockWrite: born.AddMinutes(1));
        var b = f.CopilotSession(B, lockPid: 42120, lockWrite: born.AddMinutes(40));
        Fixture.Append(b, Copilot.User("moved", 1));
        File.SetLastWriteTimeUtc(b, Fixture.T0.UtcDateTime);
        void Wrapper() => f.Processes.Run(AgentKind.Copilot, 7100, "copilot --log-dir D", born);
        void Child() => f.Processes.Run(AgentKind.Copilot, 42120, $"copilot --log-dir D --yolo --session-id {A}", born.AddMinutes(30));
        if (wrapperFirst) { Wrapper(); Child(); } else { Child(); Wrapper(); }
        f.Processes.Restarts[42120] = 7100;
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(42120, source.ProcessOf(B)?.Id);
        Assert.True(source.ProcessOf(A)?.Id == 7100 || source.Held is not null, "A is absent and unheld");
    }

    // #919 positive: an in-place /restart without --session-id, the child back in the wrapper's session. The child owns it and nothing
    // holds discovery, whichever order the processes are listed in (a SessionSource that ignored CopilotRestartOf would hold).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unnamed_restart_shows_its_one_session_in_the_child_and_holds_nothing(bool wrapperFirst)
    {
        using var f = new Fixture();
        var born = Fixture.T0.AddHours(-2);
        var a = f.CopilotSession(A, lockPid: 7100, lockWrite: born.AddMinutes(1));
        var again = Path.Combine(f.CopilotHome, "session-state", A, "inuse.42120.lock");
        File.WriteAllText(again, "42120");
        File.SetLastWriteTimeUtc(again, born.AddMinutes(31).UtcDateTime);
        Fixture.Append(a, Copilot.User("restarted", 1));
        void Wrapper() => f.Processes.Run(AgentKind.Copilot, 7100, "copilot --log-dir D", born);
        void Child() => f.Processes.Run(AgentKind.Copilot, 42120, "copilot --log-dir D --yolo", born.AddMinutes(30));
        if (wrapperFirst) { Wrapper(); Child(); } else { Child(); Wrapper(); }
        f.Processes.Restarts[42120] = 7100;
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Null(source.Held);
        Assert.Equal(A, Assert.Single(source.Snapshot()).Id);
        Assert.Equal(42120, source.ProcessOf(A)?.Id);
    }

    // #919: a chain of unnamed restarts whose middle link holds no lock (7100 -> 42120 -> 50000, A locked by the first and last) is one
    // session in the last child, not the waiting first wrapper, in every listing order and whichever pid's lock is enumerated first.
    [Theory]
    [InlineData(7100, 42120, 50000, true)]
    [InlineData(7100, 42120, 50000, false)]
    [InlineData(50000, 42120, 7100, true)]
    [InlineData(50000, 42120, 7100, false)]
    public async Task An_unnamed_restart_chain_through_a_lockless_link_is_one_session_in_its_last_child(int top, int middle, int last, bool topFirst)
    {
        using var f = new Fixture();
        var born = Fixture.T0.AddHours(-2);
        var a = f.CopilotSession(A, lockPid: top, lockWrite: born.AddMinutes(1));
        var again = Path.Combine(f.CopilotHome, "session-state", A, $"inuse.{last}.lock");
        File.WriteAllText(again, $"{last}");
        File.SetLastWriteTimeUtc(again, born.AddMinutes(41).UtcDateTime);
        Fixture.Append(a, Copilot.User("restarted twice", 1));
        var runs = new List<Action>
        {
            () => f.Processes.Run(AgentKind.Copilot, top, "copilot --log-dir D", born),
            () => f.Processes.Run(AgentKind.Copilot, middle, "copilot --log-dir D --yolo", born.AddMinutes(20)),
            () => f.Processes.Run(AgentKind.Copilot, last, "copilot --log-dir D", born.AddMinutes(40)),
        };
        if (!topFirst) { runs.Reverse(); }
        runs.ForEach(r => r());
        f.Processes.Restarts[middle] = top;
        f.Processes.Restarts[last] = middle;
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Null(source.Held);
        Assert.Equal(A, Assert.Single(source.Snapshot()).Id);
        Assert.Equal(last, source.ProcessOf(A)?.Id);
    }

    // #919: log dirs compare as the platform's paths do, so /tmp/logs/A and /tmp/logs/a are two dirs on Linux, one on Windows.
    [Fact]
    public void Log_dirs_compare_by_the_platforms_path_case()
    {
        var windows = OperatingSystem.IsWindows();
        Assert.Equal(windows, CommandLine.SameLogDir("/tmp/logs/A", "/tmp/logs/a"));
        Assert.True(CommandLine.SameLogDir("/tmp/logs/a", "/tmp/logs/a"));
        Assert.Equal(windows, CommandLine.CopilotLogDir("copilot --log-dir /tmp/logs/A --log-dir=/tmp/logs/a") is not null);
    }

    public static IEnumerable<object[]> RelaunchShapes() =>
        from wrapperFirst in new[] { true, false }
        from childLockInA in new[] { true, false }
        from bNewer in new[] { true, false }
        from childNamed in new[] { true, false }
        select new object[] { wrapperFirst, childLockInA, bNewer, childNamed };

    // #919: one rule. Whatever session discovery shows the /restart child in, the wrapper is settled against that same session, so the
    // wrapper's live session A is hidden only when the child is shown in A; otherwise A stays the wrapper's or the source holds.
    [Theory]
    [MemberData(nameof(RelaunchShapes))]
    public async Task A_restart_wrapper_is_settled_against_the_session_the_child_is_shown_in(bool wrapperFirst, bool childLockInA, bool bNewer, bool childNamed)
    {
        using var f = new Fixture();
        var born = Fixture.T0.AddHours(-2);
        var a = f.CopilotSession(A, lockPid: 7100, lockWrite: born.AddMinutes(1));
        if (childLockInA)
        {
            var old = Path.Combine(f.CopilotHome, "session-state", A, "inuse.42120.lock");
            File.WriteAllText(old, "42120");
            File.SetLastWriteTimeUtc(old, born.AddMinutes(31).UtcDateTime);
        }
        var b = f.CopilotSession(B, lockPid: 42120, lockWrite: born.AddMinutes(40));
        Fixture.Append(a, Copilot.User("wrapper", 1));
        Fixture.Append(b, Copilot.User("child", 1));
        File.SetLastWriteTimeUtc(a, (bNewer ? born.AddMinutes(35) : Fixture.T0).UtcDateTime);
        File.SetLastWriteTimeUtc(b, (bNewer ? Fixture.T0 : born.AddMinutes(45)).UtcDateTime);
        var child = childNamed ? $"copilot --log-dir D --yolo --session-id {A}" : "copilot --log-dir D --yolo";
        void Wrapper() => f.Processes.Run(AgentKind.Copilot, 7100, "copilot --log-dir D", born);
        void Child() => f.Processes.Run(AgentKind.Copilot, 42120, child, born.AddMinutes(30));
        if (wrapperFirst) { Wrapper(); Child(); } else { Child(); Wrapper(); }
        f.Processes.Restarts[42120] = 7100;
        await using var source = f.Source();

        await source.RefreshAsync();

        var held = source.Held is not null;
        Assert.True(held || source.ProcessOf(A)?.Id is 7100 or 42120, "A is absent and unheld");
        Assert.True(held || source.ProcessOf(A)?.Id == 42120 || source.ProcessOf(B)?.Id == 42120, "the child is shown nowhere");
    }

    // #919 invariant, over every /restart chain of 1-4 links (each named or not, locked in A, in B or nowhere; B's transcript newest):
    // the session each live process resolves to (its lock, else its --session-id) is shown, or the source holds.
    [Fact]
    public async Task Every_restart_chain_keeps_each_live_session_shown_or_held()
    {
        (string? Named, string? Lock)[] kinds = [(null, A), (null, B), (A, null), (A, A), (A, B)];
        IEnumerable<(string? Named, string? Lock)[]> Chains(int n) =>
            n == 0 ? [[]] : from c in Chains(n - 1) from k in kinds select (c.Append(k).ToArray());
        var failures = new List<string>();
        foreach (var chain in Enumerable.Range(1, 4).SelectMany(Chains))
        {
            using var f = new Fixture();
            var born = Fixture.T0.AddHours(-2);
            foreach (var (id, at) in new[] { (A, Fixture.T0.AddMinutes(-10)), (B, Fixture.T0) })
            {
                var t = f.CopilotSession(id, lockPid: null);
                Fixture.Append(t, Copilot.User(id, 1));
                File.SetLastWriteTimeUtc(t, at.UtcDateTime);
            }
            for (var i = 0; i < chain.Length; i++)
            {
                var pid = 1000 + i;
                var start = born.AddMinutes(10 * i);
                if (chain[i].Lock is { } held)
                {
                    var file = Path.Combine(f.CopilotHome, "session-state", held, $"inuse.{pid}.lock");
                    File.WriteAllText(file, $"{pid}");
                    File.SetLastWriteTimeUtc(file, start.AddMinutes(1).UtcDateTime);
                }
                f.Processes.Run(AgentKind.Copilot, pid, chain[i].Named is { } n ? $"copilot --log-dir D --session-id {n}" : "copilot --log-dir D", start);
                if (i > 0) { f.Processes.Restarts[pid] = pid - 1; }
            }
            await using var source = f.Source();
            await source.RefreshAsync();
            string Short(string? id) => id is null ? "-" : id == A ? "A" : "B";
            var name = string.Join(" -> ", chain.Select(k => $"({Short(k.Named)},{Short(k.Lock)})"));
            foreach (var id in chain.Select(k => k.Lock ?? k.Named!).Distinct())
            {
                if (source.ProcessOf(id) is null && source.Held is null) { failures.Add($"{name}: {Short(id)} unheld"); }
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task A_Copilot_named_on_a_command_line_has_no_claimable_startedAt()
    {
        using var f = new Fixture();
        var startedAt = Fixture.T0.AddMinutes(-5);
        var events = f.CopilotSession(A, lockPid: null);
        Fixture.Append(events, Copilot.User("resumed", 1));
        f.Processes.Run(AgentKind.Copilot, 300, $"copilot --resume --session-id {A}", startedAt);
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Null(Assert.Single(source.Snapshot()).StartedAt);
    }

    [Fact]
    public async Task A_Copilot_session_found_only_by_its_lock_has_no_claimable_startedAt()
    {
        using var f = new Fixture();
        var startedAt = Fixture.T0.AddMinutes(-5);
        f.CopilotSession(A, lockPid: 301);
        f.Processes.Run(AgentKind.Copilot, 301, startedAt: startedAt);
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Null(Assert.Single(source.Snapshot()).StartedAt);
    }

    [Fact]
    public async Task A_Copilot_process_returning_to_a_session_does_not_reuse_its_old_startedAt()
    {
        using var f = new Fixture();
        var started = Fixture.T0.AddMinutes(-10);
        var a = f.CopilotSession(A, lockPid: 400, lockWrite: started.AddSeconds(1));
        Fixture.Append(a, Copilot.User("first", 1));
        File.SetLastWriteTimeUtc(a, started.AddSeconds(2).UtcDateTime);
        f.Processes.Run(AgentKind.Copilot, 400, $"copilot --session-id={A}", started);
        await using var source = f.Source();
        await source.RefreshAsync();

        var b = f.CopilotSession(B, lockPid: 400, lockWrite: started.AddMinutes(1));
        Fixture.Append(b, Copilot.User("second", 2));
        File.SetLastWriteTimeUtc(b, started.AddMinutes(5).UtcDateTime);
        await source.RefreshAsync();
        Assert.Equal(B, Assert.Single(source.Snapshot()).Id);

        Fixture.Append(a, Copilot.User("returned", 3));
        File.SetLastWriteTimeUtc(a, started.AddMinutes(10).UtcDateTime);
        await source.RefreshAsync();

        var resumed = Assert.Single(source.Snapshot());
        Assert.Equal(A, resumed.Id);
        Assert.Null(resumed.StartedAt);
    }

    [Fact]
    public async Task A_process_that_resumed_another_session_from_inside_the_CLI_is_shown_in_the_session_it_moved_to()
    {
        using var f = new Fixture();
        var started = Fixture.T0.AddMinutes(-10);
        // The command line still names A, where the CLI started; it then resumed B, whose
        // transcript it has been writing since under a lock of its own.
        var a = f.CopilotSession(A, lockPid: 400, lockWrite: started.AddSeconds(1));
        var b = f.CopilotSession(B, lockPid: 400, lockWrite: started.AddMinutes(1));
        Fixture.Append(a, Copilot.User("first", 1));
        File.SetLastWriteTimeUtc(a, started.AddSeconds(2).UtcDateTime);
        Fixture.Append(b, Copilot.User("second", 2));
        File.SetLastWriteTimeUtc(b, started.AddMinutes(5).UtcDateTime);
        f.Processes.Run(AgentKind.Copilot, 400, $"copilot --session-id={A}", started);
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(B, Assert.Single(source.Snapshot()).Id);
    }

    [Fact]
    public async Task A_pid_holding_locks_in_two_folders_shows_only_the_one_written_most_recently()
    {
        using var f = new Fixture();
        var a = f.CopilotSession(A, lockPid: 500);
        var b = f.CopilotSession(B, lockPid: 500);
        Fixture.Append(a, Copilot.User("old", 1));
        Fixture.Append(b, Copilot.User("new", 2));
        File.SetLastWriteTimeUtc(a, Fixture.T0.UtcDateTime);
        File.SetLastWriteTimeUtc(b, Fixture.T0.AddMinutes(1).UtcDateTime);
        f.Processes.Run(AgentKind.Copilot, 500);
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(B, Assert.Single(source.Snapshot()).Id);
    }

    [Fact]
    public async Task A_Copilot_session_that_has_not_written_a_transcript_yet_is_still_listed_as_idle()
    {
        using var f = new Fixture();
        f.CopilotSession(A, lockPid: 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();

        await source.RefreshAsync();

        var s = Assert.Single(source.Snapshot());
        Assert.Equal(SessionStatus.Idle, s.Status);
        Assert.Null(s.Activity.TurnCount);
    }

    [Fact]
    public async Task A_Claude_registration_is_a_session_while_its_process_runs_and_is_removed_when_it_exits()
    {
        using var f = new Fixture();
        var transcript = f.ClaudeTranscript(A);
        Fixture.Append(transcript, Claude.User("hi claude", 1));
        f.ClaudeRegistration(A, 700, transcript);
        f.Processes.Run(AgentKind.Claude, 700);
        await using var source = f.Source();
        await source.RefreshAsync();
        var subscription = source.Subscribe();

        var s = Assert.Single(source.Snapshot());
        Assert.Equal(AgentKind.Claude, s.Agent);
        Assert.Equal(700, s.ProcessId);

        f.Processes.Exit(AgentKind.Claude, 700);
        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
        Assert.Null(source.Get(A));
        var events = Drain(subscription);
        Assert.Equal(Events.SessionRemove, events[^1].Name);
        Assert.Equal(A, ((SessionRemoved)events[^1].Data).Id);
    }

    // #7796: /clear starts another session, under a new id, in the same Claude process, and the earlier registration has no ending.
    static void ClaudeRegistrationAt(Fixture f, string id, int pid, DateTimeOffset updated)
    {
        Directory.CreateDirectory(f.ClaudeRegistrations);
        File.WriteAllText(Path.Combine(f.ClaudeRegistrations, id + ".json"), new System.Text.Json.Nodes.JsonObject
        {
            ["SessionId"] = id, ["ProcessId"] = pid, ["TranscriptPath"] = f.ClaudeTranscript(id), ["WorkingDirectory"] = "/work/repo",
            ["Updated"] = updated.ToString("o"), ["HookStatus"] = "", ["HookStatusAt"] = "",
        }.ToJsonString());
    }

    [Fact]
    public async Task Of_two_Claude_registrations_naming_one_running_process_only_the_one_written_last_is_its_session()
    {
        using var f = new Fixture();
        ClaudeRegistrationAt(f, A, 700, Fixture.T0);
        f.Processes.Run(AgentKind.Claude, 700);
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.Equal(A, Assert.Single(source.Snapshot()).Id);

        // /clear: the same process registers a new session.
        ClaudeRegistrationAt(f, B, 700, Fixture.T0.AddMinutes(1));
        await source.RefreshAsync();
        var current = Assert.Single(source.Snapshot());
        Assert.Equal((B, 700), (current.Id, current.ProcessId));
        Assert.Null(source.Get(A));

        // Back to the first (/resume inside the CLI): it is written again, and is the session once more.
        ClaudeRegistrationAt(f, A, 700, Fixture.T0.AddMinutes(2));
        await source.RefreshAsync();
        Assert.Equal(A, Assert.Single(source.Snapshot()).Id);
    }

    [Fact]
    public async Task Two_Claude_processes_each_keep_their_own_session_whichever_was_written_last()
    {
        using var f = new Fixture();
        ClaudeRegistrationAt(f, A, 700, Fixture.T0);
        ClaudeRegistrationAt(f, B, 701, Fixture.T0.AddMinutes(1));
        f.Processes.Run(AgentKind.Claude, 700);
        f.Processes.Run(AgentKind.Claude, 701);
        await using var source = f.Source();
        await source.RefreshAsync();

        Assert.Equal([A, B], source.Snapshot().Select(s => s.Id).Order());
    }

    [Fact]
    public async Task A_Claude_session_with_no_hook_installed_is_found_from_Claude_Code_s_own_session_file_while_its_process_runs()
    {
        using var f = new Fixture();
        Fixture.Append(f.ClaudeTranscript(A), Claude.User("no hooks here", 1));
        f.ClaudeSessionFile(700, A);
        f.Processes.Run(AgentKind.Claude, 700);
        await using var source = f.Source();

        await source.RefreshAsync();

        var s = Assert.Single(source.Snapshot());
        Assert.Equal(AgentKind.Claude, s.Agent);
        Assert.Equal(700, s.ProcessId);
        Assert.Equal("no hooks here", s.Title);

        f.Processes.Exit(AgentKind.Claude, 700);
        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_Claude_session_file_older_than_the_process_now_holding_its_pid_or_not_interactive_or_misnamed_is_not_a_session()
    {
        using var f = new Fixture();
        // Left by a CLI that crashed at T0; pid 700 now belongs to one started an hour later.
        f.ClaudeSessionFile(700, A, startedAt: Fixture.T0);
        f.Processes.Run(AgentKind.Claude, 700, startedAt: Fixture.T0.AddHours(1));
        f.ClaudeSessionFile(701, B, kind: "sdk");
        f.Processes.Run(AgentKind.Claude, 701);
        f.ClaudeSessionFile(702, "33333333-3333-4333-8333-333333333333", fileName: "703.json");
        f.Processes.Run(AgentKind.Claude, 702);
        f.Processes.Run(AgentKind.Claude, 703);
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    // Claude Code 2.1.316's sessions/<pid>.json for the host's /usage probe, field for field as
    // rehearsal-m wrote it (E11), with its ids, machine and paths replaced: kind interactive,
    // entrypoint sdk-cli, and nothing about the probe's options.
    static void ClaudeUsageProbeFile(Fixture f, int pid, string cwd)
    {
        var dir = Path.Combine(f.ClaudeHome, "sessions");
        Directory.CreateDirectory(dir);
        var at = Fixture.T0.ToUnixTimeMilliseconds();
        var json = new System.Text.Json.Nodes.JsonObject
        {
            ["pid"] = pid,
            ["sessionId"] = B,
            ["cwd"] = cwd,
            ["startedAt"] = at,
            ["procStart"] = 134381435191194245,
            ["version"] = "2.1.316",
            ["peerProtocol"] = 1,
            ["peerFeatures"] = new System.Text.Json.Nodes.JsonArray("notify_idle", "artifact_yield"),
            ["kind"] = "interactive",
            ["entrypoint"] = "sdk-cli",
            ["pidDomain"] = "win32:machine",
            ["asksForConvertedSkills"] = new System.Text.Json.Nodes.JsonArray(),
            ["messagingSocketPath"] = @"\\.\pipe\LOCAL\cc-msg-0123456789abcdef",
            ["name"] = "usage-probe-e6",
            ["nameSource"] = "derived",
            ["nameSince"] = at,
            ["status"] = "idle",
            ["updatedAt"] = at - 73,
            ["statusUpdatedAt"] = at - 73,
        };
        File.WriteAllText(Path.Combine(dir, pid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json"), json.ToJsonString());
    }

    [Fact]
    public async Task The_hosts_usage_probe_is_no_session_though_Claude_Code_records_it_as_interactive()
    {
        using var f = new Fixture();
        ClaudeUsageProbeFile(f, 710, @"C:\Users\u\AppData\Local\AgentBridge\live\usage-probe");
        f.Processes.Run(AgentKind.Claude, 710, "\"C:\\Users\\u\\AppData\\Roaming\\npm\\\\node_modules\\@anthropic-ai\\claude-code\\bin\\claude.exe\"    -p /usage --safe-mode --no-session-persistence --output-format json");
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
        Assert.Null(source.Held);
    }

    [Fact]
    public async Task The_hosts_usage_probe_whose_session_file_is_caught_mid_write_holds_nothing()
    {
        using var f = new Fixture();
        var dir = Path.Combine(f.ClaudeHome, "sessions");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "714.json"), "{\"pid\":714,\"sessionId\":");
        f.Processes.Run(AgentKind.Claude, 714, "claude.exe -p /usage --safe-mode --no-session-persistence --output-format json");
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
        Assert.Null(source.Held);
    }

    [Fact]
    public async Task A_probe_whose_path_macOS_flattened_is_known_by_its_folder_and_a_session_elsewhere_ending_so_is_still_listed()
    {
        using var f = new Fixture();
        const string flattened = "/Volumes/Agent Tools/claude -p /usage --safe-mode --no-session-persistence --output-format json";
        ClaudeUsageProbeFile(f, 711, "/Users/u/Library/Application Support/AgentBridge/live/usage-probe/");
        f.Processes.Run(AgentKind.Claude, 711, flattened);
        await using var source = f.Source(probeRoots: ["/Users/u/Library/Application Support/AgentBridge"]);

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());

        f.ClaudeSessionFile(712, A);
        f.Processes.Run(AgentKind.Claude, 712, flattened);
        await source.RefreshAsync();

        Assert.Equal(712, Assert.Single(source.Snapshot()).ProcessId);
    }

    [Fact]
    public async Task A_flattened_session_quoting_the_probes_options_in_a_project_named_usage_probe_is_still_listed()
    {
        using var f = new Fixture();
        ClaudeUsageProbeFile(f, 713, "/Users/u/src/usage-probe");
        f.Processes.Run(AgentKind.Claude, 713, "/Volumes/Agent Tools/claude explain -p /usage --safe-mode --no-session-persistence --output-format json");
        await using var source = f.Source(probeRoots: ["/Users/u/Library/Application Support/AgentBridge"]);

        await source.RefreshAsync();

        Assert.Equal(713, Assert.Single(source.Snapshot()).ProcessId);
    }

    [Theory]
    [InlineData(@"C:\Users\u\AppData\Local\AgentBridge\live\usage-probe", true)]
    [InlineData("C:/users/u/appdata/local/agentbridge/live/usage-probe/", true)]
    [InlineData(@"C:\Users\u\AppData\Local\AgentBridge\usage-probe", false)]
    [InlineData(@"C:\Users\u\AppData\Local\AgentBridge\live\x\usage-probe", false)]
    [InlineData(@"C:\Users\u\AppData\Local\AgentBridge\..\usage-probe", false)]
    [InlineData(@"C:\src\live\usage-probe", false)]
    public void Only_a_usage_probe_folder_directly_in_a_profile_under_the_product_root_is_the_hosts(string cwd, bool hosts)
    {
        if (OperatingSystem.IsLinux() && cwd.StartsWith("C:/users", StringComparison.Ordinal)) { return; }
        Assert.Equal(hosts, ClaudeSessionDiscovery.IsProbeFolder(cwd, [@"C:\Users\u\AppData\Local\AgentBridge\"]));
    }

    [Fact]
    public async Task An_agent_ha_bridge_registration_wins_over_Claude_Code_s_own_file_for_the_same_session()
    {
        using var f = new Fixture();
        var transcript = f.ClaudeTranscript(A);
        Fixture.Append(transcript, Claude.User("both", 1));
        f.ClaudeRegistration(A, 700, transcript, hookStatus: "working", hookAt: Fixture.T0.AddMinutes(5));
        f.ClaudeSessionFile(700, A);
        f.Processes.Run(AgentKind.Claude, 700);
        await using var source = f.Source();

        await source.RefreshAsync();

        var s = Assert.Single(source.Snapshot());
        Assert.Equal(SessionStatus.Working, s.Status);
        Assert.NotNull(source.Files(A)?.Registration);
    }

    [Fact]
    public async Task A_Codex_session_run_without_the_daemon_is_found_from_the_terminal_holding_its_thread_lock()
    {
        using var f = new Fixture();
        Fixture.Append(f.CodexTranscript(A), Codex.Event(new { type = "user_message", message = "no hooks here" }, 1));
        var lockFile = f.CodexLock(A);
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon -c model_reasoning_summary=detailed");
        f.Processes.Holders[lockFile] = [800];
        await using var source = f.Source();

        await source.RefreshAsync();
        await source.RefreshAsync();

        var s = Assert.Single(source.Snapshot());
        Assert.Equal(AgentKind.Codex, s.Agent);
        Assert.Equal(800, s.ProcessId);
        // Asked once for the lock, not on every pass, while the process it named runs.
        Assert.Equal(1, f.Processes.HolderQueries);

        f.Processes.Exit(AgentKind.Codex, 800);
        File.Delete(lockFile);
        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_later_process_given_the_pid_of_a_Codex_lock_holder_is_asked_about_and_not_handed_the_session()
    {
        using var f = new Fixture();
        var lockFile = f.CodexLock(A);
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon", Fixture.T0.AddHours(-2));
        f.Processes.Holders[lockFile] = [800];
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.Single(source.Snapshot());

        // The holder exits leaving its lock behind, and a new Codex takes its pid.
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon", Fixture.T0.AddMinutes(-1));
        f.Processes.Holders.Remove(lockFile);
        await source.RefreshAsync();

        Assert.Equal(2, f.Processes.HolderQueries);
        // Nothing accounts for the newcomer, which holds discovery (#43) until its grace is up.
        Assert.Equal("an unrecognised codex process (pid 800)", source.Held?.Reason);
        f.Time.Advance(Unaccounted.Grace);
        await source.RefreshAsync();
        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_Codex_lock_holder_whose_command_line_cannot_be_read_names_no_session_until_it_can()
    {
        using var f = new Fixture();
        var lockFile = f.CodexLock(A);
        // Possibly the shared daemon: ending it would end every session it serves.
        f.Processes.Run(AgentKind.Codex, 900, commandLine: null);
        f.Processes.Holders[lockFile] = [900];
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.Empty(source.Snapshot());

        f.Processes.Run(AgentKind.Codex, 900, "codex.exe --no-daemon");
        await source.RefreshAsync();

        Assert.Equal(900, Assert.Single(source.Snapshot()).ProcessId);
    }

    [Fact]
    public async Task A_Codex_thread_lock_held_by_the_shared_daemon_or_by_two_terminals_names_no_session()
    {
        using var f = new Fixture();
        var daemonHeld = f.CodexLock(A);
        f.Processes.Run(AgentKind.Codex, 900, "\"C:\\Users\\me\\.codex\\packages\\app-server-daemon\\bin\\codex.exe\" app-server --listen unix:// --managed-daemon");
        f.Processes.Run(AgentKind.Codex, 901, "codex.exe");
        f.Processes.Holders[daemonHeld] = [900];
        var shared = f.CodexLock(B);
        f.Processes.Run(AgentKind.Codex, 902, "codex.exe --no-daemon");
        f.Processes.Holders[shared] = [901, 902];
        // Global options ahead of the subcommand still make it a server.
        var optioned = f.CodexLock("33333333-3333-4333-8333-333333333333");
        f.Processes.Run(AgentKind.Codex, 903, "codex.exe -c model=example app-server --listen stdio://");
        f.Processes.Holders[optioned] = [903];
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    [Fact(Skip = "quarantined: Restart Manager misses the held process within 30 s; https://github.com/danswett/agent-bridge/issues/6614")]
    [Trait("Category", "Process")]
    public async Task Windows_names_the_process_that_has_a_file_open_and_nobody_once_it_is_closed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var f = new Fixture();
        var path = f.CodexLock(A);
        var inspector = new SystemProcessInspector();

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.Contains(Environment.ProcessId, await FileHolderWait.UntilAsync(
                () => inspector.FileHolders(path), Environment.ProcessId, held: true));
        }

        Assert.DoesNotContain(Environment.ProcessId, await FileHolderWait.UntilAsync(
            () => inspector.FileHolders(path), Environment.ProcessId, held: false));
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task Windows_names_nobody_for_a_file_that_is_closed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var f = new Fixture();
        var path = f.CodexLock(A);
        var inspector = new SystemProcessInspector();

        Assert.DoesNotContain(Environment.ProcessId, await FileHolderWait.UntilAsync(
            () => inspector.FileHolders(path), Environment.ProcessId, held: false));
    }

    [Fact]
    public async Task An_ended_Codex_registration_is_not_a_session_even_while_its_process_still_runs()
    {
        using var f = new Fixture();
        f.CodexRegistration(A, 800, f.CodexTranscript(A), status: "ended", ended: true);
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon");
        // Its terminal still holding the thread's lock does not bring it back.
        f.Processes.Holders[f.CodexLock(A)] = [800];
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_Codex_lock_a_terminal_shares_with_the_daemon_or_an_unreadable_Codex_names_nobody_until_the_terminal_holds_it_alone()
    {
        using var f = new Fixture();
        var withDaemon = f.CodexLock(A);
        var withUnknown = f.CodexLock(B);
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon");
        f.Processes.Run(AgentKind.Codex, 801, "codex.exe --no-daemon");
        f.Processes.Run(AgentKind.Codex, 900, "codex.exe app-server --listen unix:// --managed-daemon");
        f.Processes.Run(AgentKind.Codex, 901, commandLine: null);
        f.Processes.Holders[withDaemon] = [900, 800];
        // A process that is not Codex (an indexer, a backup) holding it too is not a rival.
        f.Processes.Holders[withUnknown] = [801, 901, 4242];
        await using var source = f.Source();

        await source.RefreshAsync();
        Assert.Empty(source.Snapshot());

        // Nothing was bound, so once each terminal holds its lock alone it is found, on the
        // next look after Recheck.
        f.Processes.Holders[withDaemon] = [800];
        f.Processes.Holders[withUnknown] = [801, 4242];
        f.Time.Advance(CodexLockDiscovery.Recheck);
        await source.RefreshAsync();

        Assert.Equal([800, 801], source.Snapshot().Select(s => s.ProcessId!.Value).Order());
    }

    [Fact]
    public async Task A_Codex_terminal_that_lets_its_thread_go_or_comes_to_share_it_while_it_runs_is_no_longer_that_session()
    {
        using var f = new Fixture();
        var lockFile = f.CodexLock(A);
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon");
        f.Processes.Holders[lockFile] = [800];
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.Single(source.Snapshot());

        // Another terminal comes to hold it too, while the first keeps running. Neither is bound
        // now, so both hold discovery (#43) until their grace is up, and then it goes.
        f.Processes.Run(AgentKind.Codex, 801, "codex.exe --no-daemon");
        f.Processes.Holders[lockFile] = [800, 801];
        f.Time.Advance(CodexLockDiscovery.Recheck);
        await source.RefreshAsync();
        Assert.NotNull(source.Held);
        f.Time.Advance(Unaccounted.Grace);
        await source.RefreshAsync();
        Assert.Empty(source.Snapshot());

        // Or nobody does.
        f.Processes.Holders[lockFile] = [800];
        f.Time.Advance(CodexLockDiscovery.Recheck);
        await source.RefreshAsync();
        Assert.Single(source.Snapshot());
        f.Processes.Holders.Remove(lockFile);
        f.Time.Advance(CodexLockDiscovery.Recheck);
        await source.RefreshAsync();
        Assert.NotNull(source.Held);
        f.Time.Advance(Unaccounted.Grace);
        await source.RefreshAsync();
        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_Codex_lock_nobody_holds_is_asked_about_again_only_after_Recheck_or_once_another_terminal_runs()
    {
        using var f = new Fixture();
        var lockFile = f.CodexLock(A);
        // Only the daemon running: no terminal could hold a session's lock, so none is asked about.
        f.Processes.Run(AgentKind.Codex, 900, "codex.exe app-server --listen unix:// --managed-daemon");
        f.Processes.Holders[lockFile] = [900];
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.Equal(0, f.Processes.HolderQueries);

        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon");
        await source.RefreshAsync();
        await source.RefreshAsync();
        Assert.Equal(1, f.Processes.HolderQueries);

        f.Processes.Run(AgentKind.Codex, 801, "codex.exe --no-daemon");
        await source.RefreshAsync();
        Assert.Equal(2, f.Processes.HolderQueries);

        f.Time.Advance(CodexLockDiscovery.Recheck);
        await source.RefreshAsync();
        Assert.Equal(3, f.Processes.HolderQueries);
        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_Codex_terminal_holding_several_thread_locks_is_the_session_whose_rollout_is_its_own_thread_written_since_it_started()
    {
        using var f = new Fixture();
        const string Sub = "33333333-3333-4333-8333-333333333333";
        // Its own thread, a sub-agent's, and an old thread whose rollout it only touched.
        Fixture.Append(f.CodexTranscript(A), Meta(A, A, "user"), Codex.Event(new { type = "user_message", message = "mine" }, 10));
        Fixture.Append(f.CodexTranscript(Sub), Meta(Sub, A, "subagent"), Codex.Event(new { type = "user_message", message = "delegated" }, 11));
        Fixture.Append(f.CodexTranscript(B), Meta(B, B, "user"), Codex.Event(new { type = "user_message", message = "long ago" }, -7200));
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon", Fixture.T0.AddMinutes(-5));
        f.Processes.Holders[f.CodexLock(A)] = [800];
        f.Processes.Holders[f.CodexLock(Sub)] = [800];
        f.Processes.Holders[f.CodexLock(B)] = [800];
        await using var source = f.Source();

        await source.RefreshAsync();

        var s = Assert.Single(source.Snapshot());
        Assert.Equal((A, 800), (s.Id, s.ProcessId!.Value));

        // Two that could each be its own: neither is taken, and once the terminal's grace for
        // holding discovery (#43) is up, nor is A kept.
        Fixture.Append(f.CodexTranscript(B), Codex.Event(new { type = "user_message", message = "again" }, 20));
        f.Time.Advance(CodexLockDiscovery.Recheck);
        await source.RefreshAsync();
        Assert.Equal("an unrecognised codex process (pid 800)", source.Held?.Reason);
        f.Time.Advance(Unaccounted.Grace);
        await source.RefreshAsync();
        Assert.Empty(source.Snapshot());

        static string Meta(string id, string session, string threadSource) =>
            Codex.Line("session_meta", new { id, session_id = session, thread_source = threadSource, source = threadSource == "user" ? (object)"cli" : new { subagent = "review" } }, 0);
    }

    [Fact]
    public async Task A_Codex_terminal_holding_only_a_sub_agents_lock_is_not_that_sub_agents_session()
    {
        using var f = new Fixture();
        const string Sub = "33333333-3333-4333-8333-333333333333";
        Fixture.Append(f.CodexTranscript(A), Codex.Line("session_meta", new { id = A, session_id = A, thread_source = "user", source = "cli" }, 0));
        Fixture.Append(f.CodexTranscript(Sub), Codex.Line("session_meta", new { id = Sub, session_id = A, thread_source = "subagent", source = new { subagent = "review" } }, 1));
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon");
        f.Processes.Run(AgentKind.Codex, 900, "codex.exe app-server --listen unix:// --managed-daemon");
        // Its own thread's lock is shared, so names nobody; the sub-agent's is its alone.
        f.Processes.Holders[f.CodexLock(A)] = [800, 900];
        f.Processes.Holders[f.CodexLock(Sub)] = [800];
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_Codex_rollout_whose_last_record_is_larger_than_one_read_still_tells_when_it_was_written()
    {
        using var f = new Fixture();
        const string Sub = "33333333-3333-4333-8333-333333333333";
        Fixture.Append(f.CodexTranscript(A), Codex.Line("session_meta", new { id = A, session_id = A, thread_source = "user", source = "cli" }, 0),
            Codex.Item(new { type = "function_call_output", call_id = "c1", output = new string('x', 300 * 1024) }, 10));
        Fixture.Append(f.CodexTranscript(Sub), Codex.Line("session_meta", new { id = Sub, session_id = A, thread_source = "subagent", source = new { subagent = "review" } }, 1));
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon", Fixture.T0.AddMinutes(-5));
        f.Processes.Holders[f.CodexLock(A)] = [800];
        f.Processes.Holders[f.CodexLock(Sub)] = [800];
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(A, Assert.Single(source.Snapshot()).Id);
    }

    [Theory]
    [InlineData("codex.exe --no-daemon -c model_reasoning_summary=detailed -- \"Launch test: exec this.\"", true)]
    [InlineData("codex.exe --no-daemon -c model_reasoning_summary=detailed resume 01a1897d-fd4f-7a93-8e0f-e0ed9760aa6e", true)]
    [InlineData("codex.exe --no-daemon fork --last", true)]
    [InlineData("codex.exe --no-daemon \"exec the plan\"", true)]
    [InlineData("codex.exe -m exec", true)]
    [InlineData("codex.exe", true)]
    [InlineData("codex.exe --no-daemon exec \"do it\"", false)]
    [InlineData("codex.exe --no-daemon -c k=v e \"do it\"", false)]
    [InlineData("codex.exe review --uncommitted", false)]
    [InlineData("codex.exe migrate-rollouts", false)]
    [InlineData("codex.exe -c model=example app-server --listen stdio://", false)]
    [InlineData("node /usr/lib/node_modules/@openai/codex/bin/codex.js", true)]
    [InlineData("node.exe C:\\npm\\node_modules\\@openai\\codex\\bin\\codex.js resume --last", true)]
    [InlineData("node /usr/lib/node_modules/@openai/codex/bin/codex.js exec \"do it\"", false)]
    [InlineData("node --no-warnings /usr/lib/node_modules/@openai/codex/bin/codex.js mcp-server", false)]
    [InlineData("node --require /work/preload.cjs /usr/lib/node_modules/@openai/codex/bin/codex.js exec \"do it\"", false)]
    [InlineData("node -r /work/preload.cjs /usr/lib/node_modules/@openai/codex/bin/codex.js resume --last", true)]
    [InlineData(null, false)]
    public void A_Codex_terminal_is_the_interactive_CLI_not_a_headless_run_or_a_server(string? commandLine, bool terminal) =>
        Assert.Equal(terminal, CodexLockDiscovery.IsTerminal(commandLine));

    [Fact]
    public async Task A_headless_Codex_run_holding_a_thread_lock_is_not_a_session()
    {
        using var f = new Fixture();
        f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon exec \"summarise the repo\"");
        f.Processes.Holders[f.CodexLock(A)] = [800];
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_registration_filed_under_another_session_name_is_ignored()
    {
        using var f = new Fixture();
        f.ClaudeRegistration(A, 700, f.ClaudeTranscript(A), fileName: B + ".json");
        f.Processes.Run(AgentKind.Claude, 700);
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public async Task A_Claude_registration_without_a_transcript_path_finds_its_transcript_by_session_id()
    {
        using var f = new Fixture();
        Fixture.Append(f.ClaudeTranscript(A), Claude.User("found by id", 1));
        f.ClaudeRegistration(A, 700, transcript: null);
        f.Processes.Run(AgentKind.Claude, 700);
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal("found by id", Assert.Single(source.Snapshot()).Title);
    }

    [Fact]
    public async Task A_lock_written_before_the_process_now_holding_its_pid_started_is_not_that_process_session()
    {
        using var f = new Fixture();
        // A's lock is a dead CLI's leftover from T0; pid 100 now belongs to a CLI that
        // started an hour later and whose own session is B.
        var stale = f.CopilotSession(A, lockPid: 100, lockWrite: Fixture.T0);
        var current = f.CopilotSession(B, lockPid: 100, lockWrite: Fixture.T0.AddHours(1).AddSeconds(5));
        Fixture.Append(current, Copilot.User("current", 1));
        Fixture.Append(stale, Copilot.User("stale", 2));
        File.SetLastWriteTimeUtc(current, Fixture.T0.AddHours(1).AddMinutes(1).UtcDateTime);
        File.SetLastWriteTimeUtc(stale, Fixture.T0.AddHours(2).UtcDateTime);
        f.Processes.Run(AgentKind.Copilot, 100, commandLine: null, startedAt: Fixture.T0.AddHours(1));
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(B, Assert.Single(source.Snapshot()).Id);
    }

    [Fact]
    public async Task A_registration_older_than_the_process_now_holding_its_pid_is_not_live()
    {
        using var f = new Fixture();
        f.ClaudeRegistration(A, 700, f.ClaudeTranscript(A));
        // The registration was last written at T0; pid 700 now belongs to a process that
        // started an hour later, so it cannot be the session that wrote it.
        f.Processes.Run(AgentKind.Claude, 700, startedAt: Fixture.T0.AddHours(1));
        f.CodexRegistration(B, 800, f.CodexTranscript(B));
        f.Processes.Run(AgentKind.Codex, 800, startedAt: Fixture.T0.AddHours(1));
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    [Fact]
    public void The_Copilot_session_id_is_read_from_the_options_and_not_from_a_prompt_that_mentions_one()
    {
        Assert.Equal(A, CommandLine.CopilotSessionId($"copilot --session-id {A} --model x"));
        Assert.Equal(A, CommandLine.CopilotSessionId($"\"C:\\Program Files\\copilot.exe\" --session-id={A}"));
        Assert.Null(CommandLine.CopilotSessionId($"copilot -p \"resume --session-id {A} please\""));
        Assert.Null(CommandLine.CopilotSessionId($"copilot --session-id {A} --session-id {B}"));
        Assert.Null(CommandLine.CopilotSessionId("copilot --session-id not-a-uuid"));
    }

    [Fact]
    public void Node_and_bun_hosted_agents_are_candidates_on_every_platform_and_recognised_by_their_script()
    {
        Assert.Contains("node", SystemProcessInspector.CandidateNames("copilot"));
        Assert.Contains("bun", SystemProcessInspector.CandidateNames("claude"));
        Assert.True(SystemProcessInspector.IsAgentScript(AgentKind.Copilot, "copilot",
            "\"C:\\Program Files\\nodejs\\node.exe\" C:\\Users\\u\\AppData\\Roaming\\npm\\node_modules\\@github\\copilot\\index.js --session-id x"));
        Assert.True(SystemProcessInspector.IsAgentScript(AgentKind.Codex, "codex", "node /usr/lib/node_modules/@openai/codex/bin/codex.js"));
        Assert.False(SystemProcessInspector.IsAgentScript(AgentKind.Copilot, "copilot", "node C:\\work\\server.js --mention copilot"));
    }

    [Fact]
    public void This_platforms_command_line_reader_reads_a_live_process_and_answers_null_for_a_dead_one()
    {
        var own = SystemProcessInspector.ReadCommandLine(Environment.ProcessId);

        Assert.Contains("testhost", own, StringComparison.OrdinalIgnoreCase);
        Assert.Null(SystemProcessInspector.ReadCommandLine(int.MaxValue - 7));
    }

    internal static List<SessionEvent> Drain(SessionSubscription subscription)
    {
        var events = new List<SessionEvent>();
        while (subscription.Events.TryRead(out var e)) { events.Add(e); }
        return events;
    }

    [Theory]
    [InlineData(null, 2, false, false)] // opened: this user's (or readable anyway)
    [InlineData(5, 2, false, true)] // refused, another session: another user's
    [InlineData(5, 1, false, false)] // refused on this desktop: maybe runas from here
    [InlineData(87, 2, false, false)] // another error says nothing about the owner
    [InlineData(5, null, false, false)] // the session could not be read
    [InlineData(5, null, true, true)] // refused, then gone: not running
    public void A_process_is_another_users_only_when_this_user_may_not_open_it_and_it_is_off_this_desktop(int? openError, int? session, bool gone, bool expected)
    {
        Assert.Equal(expected, ProcessOwnership.AnotherUsers(openError, session, gone, ownSession: 1));
    }

    [Fact]
    public void Another_users_unreadable_agents_are_left_out_of_the_scan_while_doubtful_ones_stay()
    {
        var theirs = new HashSet<int> { 10, 11, 12 };
        var listing = new SystemProcessInspector.ListedProcess[]
        {
            new("copilot", 10, null, null), // another user's executable
            new("node", 11, null, null), // another user's runtime
            new("bun", 12, null, null), // another user's runtime
            new("copilot", 20, null, null), // unreadable, ownership inconclusive or this desktop
            new("node", 21, null, null), // unreadable runtime, ownership inconclusive
            new("copilot", 30, null, "copilot --resume x"), // readable: never asked about
        };
        var asked = new List<int>();

        var (observation, kept) = SystemProcessInspector.Classify(AgentKind.Copilot, "copilot", listing, listed: true, windows: true,
            id => { asked.Add(id); return theirs.Contains(id); });

        Assert.Equal([20, 30], observation.Processes.Select(p => p.Id));
        Assert.Equal([21], observation.Unidentified.Select(p => p.Id));
        Assert.True(observation.Known);
        Assert.Equal([20, 21, 30], kept.Select(p => p.Id));
        Assert.DoesNotContain(30, asked);
    }

    [Fact]
    public void An_npm_loader_is_left_out_when_its_agent_executable_is_listed()
    {
        var t = DateTimeOffset.Parse("2026-11-01T00:54:42Z", System.Globalization.CultureInfo.InvariantCulture);
        const string Loader = @"""C:\Program Files\nodejs\node.exe"" C:\Users\u\AppData\Roaming\npm/node_modules/@github/copilot/npm-loader.js";
        const string Native = @"C:\Users\u\AppData\Roaming\npm\node_modules\@github\copilot\node_modules\@github\copilot-win32-x64\copilot.exe";
        var listing = new SystemProcessInspector.ListedProcess[]
        {
            new("copilot", 9456, t.AddMilliseconds(300), Native, Parent: 9992),
            new("node", 9992, t, Loader), // started by hand: no --session-id, no lock of its own (#153)
            new("copilot", 3796, t.AddMinutes(20).AddMilliseconds(300), Native + " --session-id 73d96826", Parent: 1600),
            // a launch's, as the launcher's shell wrote it
            new("node", 1600, t.AddMinutes(20), @"""node""   ""C:\Users\u\AppData\Roaming\npm\\node_modules\@github\copilot\npm-loader.js"" --session-id 73d96826"),
            new("node", 4000, t.AddMinutes(30), Loader), // a loader with no executable: Copilot run in node itself
            new("copilot", 5100, t.AddMinutes(40), Native, Parent: 5000),
            new("node", 5000, t.AddMinutes(41), Loader), // took the id of 5100's loader, which has gone
            new("copilot", 6100, t.AddMinutes(50), Native, Parent: 6000),
            new("node", 6000, t.AddMinutes(50).AddMilliseconds(500), Loader), // the same, half a second later
            // a session run in node that starts a second, native one: two sessions, not a loader
            new("copilot", 7100, t.AddMinutes(60).AddSeconds(5), Native, Parent: 7000),
            new("node", 7000, t.AddMinutes(60), @"node C:\Users\u\AppData\Roaming\npm\node_modules\@github\copilot\index.js"),
        };

        var (observation, _) = SystemProcessInspector.Classify(AgentKind.Copilot, "copilot", listing, listed: true, windows: true, _ => false);

        Assert.Equal([9456, 3796, 4000, 5100, 5000, 6100, 6000, 7100, 7000], observation.Processes.Select(p => p.Id));
        Assert.True(observation.Known);
        Assert.Equal([(9456, 9992), (3796, 1600)], observation.CopilotLoaderOf.Select(l => (l.Key, l.Value.Id)).OrderBy(l => l.Key == 3796));
        Assert.Empty(observation.CopilotLauncherOf);

        var codex = new SystemProcessInspector.ListedProcess[]
        {
            new("codex", 2192, t.AddMilliseconds(400), @"C:\Users\u\AppData\Roaming\npm\node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\codex\codex.exe", Parent: 3256),
            new("node", 3256, t, @"""C:\Program Files\nodejs\node.exe"" C:\Users\u\AppData\Roaming\npm/node_modules/@openai/codex/bin/codex.js"),
        };
        Assert.Equal([2192], SystemProcessInspector.Classify(AgentKind.Codex, "codex", codex, listed: true, windows: true, _ => false)
            .Observation.Processes.Select(p => p.Id));
    }

    // Found in review (#437): npx, bunx, pnpm dlx and a version manager's shim read as an
    // interactive Codex. Above an interactive executable they launched, they are told apart;
    // a Codex above one, started through its shell tool, is not a wrapper.
    [Fact]
    public void A_launcher_above_an_interactive_codex_executable_is_told_apart_from_its_session()
    {
        var t = DateTimeOffset.Parse("2026-11-01T00:54:42Z", System.Globalization.CultureInfo.InvariantCulture);
        const string Native = @"C:\Users\u\AppData\Local\npm-cache\_npx\0a1b\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\codex\codex.exe";
        const string Loader = @"""C:\Program Files\nodejs\node.exe"" C:\Users\u\AppData\Local\npm-cache\_npx\0a1b\node_modules\@openai\codex\bin\codex.js";
        const string Unix = "/home/u/.npm/_npx/0a1b/node_modules/@openai/codex-linux-x64/vendor/x86_64-unknown-linux-musl/codex/codex";
        const string Npx = @"""C:\Program Files\nodejs\node.exe"" ""C:\Program Files\nodejs\node_modules\npm\bin\npx-cli.js"" -y @openai/codex@latest";
        var listing = new SystemProcessInspector.ListedProcess[]
        {
            // npx, then a shell, then npm's loader, then the executable
            new("codex", 100, t.AddSeconds(2), Native, Parent: 101, Ancestors: [101, 102, 103]),
            new("node", 101, t.AddSeconds(1), Loader),
            new("node", 103, t, Npx),
            new("codex", 200, t.AddSeconds(2), "/home/u/.bun/install/cache/@openai/codex-linux-x64/vendor/x86_64-unknown-linux-musl/codex/codex",
                Parent: 201, Ancestors: [201]),
            new("bun", 201, t, "bun x @openai/codex"),
            // a version manager's shim, itself named codex
            new("codex", 300, t.AddSeconds(2), Native, Parent: 301, Ancestors: [301, 302, 9]),
            new("node", 301, t.AddSeconds(1), Loader),
            new("codex", 302, t, @"C:\Users\u\AppData\Local\Volta\bin\codex.exe", Parent: 9, Ancestors: [9]),
            // what an `exec` run's launcher launched is no session
            new("codex", 400, t.AddSeconds(2), Native + " exec list", Parent: 401, Ancestors: [401]),
            new("node", 401, t, Npx + " exec list"),
            // a pid above that started after the executable went to another process
            new("codex", 500, t, Native, Parent: 501, Ancestors: [501]),
            new("node", 501, t.AddSeconds(5), Npx),
            // one whose start cannot be read is not known to have launched anything
            new("codex", 600, t.AddSeconds(2), Native, Parent: 601, Ancestors: [601]),
            new("node", 601, null, Npx),
            // an interactive Codex that started another through its shell tool is still a session
            new("codex", 700, t.AddSeconds(2), Native, Parent: 701, Ancestors: [701, 702]),
            new("codex", 702, t, Native, Parent: 9, Ancestors: [9]),
            // shims and npx elsewhere; a Homebrew install is Codex itself, and a wrapper not
            // known as one, or one whose command line cannot be read, may be the session
            new("codex", 800, t.AddSeconds(2), Unix, Parent: 801, Ancestors: [801]),
            new("codex", 801, t, "/home/u/.volta/bin/codex"),
            new("codex", 810, t.AddSeconds(2), Unix, Parent: 811, Ancestors: [811]),
            new("codex", 811, t, "/home/u/.asdf/shims/codex"),
            new("codex", 820, t.AddSeconds(2), Unix, Parent: 821, Ancestors: [821]),
            new("codex", 821, t, "/home/u/.local/share/mise/shims/codex"),
            new("codex", 830, t.AddSeconds(2), Native, Parent: 831, Ancestors: [831]),
            new("codex", 831, t, @"C:\Users\u\scoop\shims\codex.exe"),
            new("codex", 840, t.AddSeconds(2), Unix, Parent: 841, Ancestors: [841]),
            new("codex", 841, t, "/opt/homebrew/bin/codex"),
            new("codex", 850, t.AddSeconds(2), Unix, Parent: 851, Ancestors: [851]),
            new("codex", 851, t, "/home/u/tools/codex-wrapper"),
            new("codex", 860, t.AddSeconds(2), Unix, Parent: 861, Ancestors: [861]),
            new("codex", 861, t, null),
            new("codex", 870, t.AddSeconds(2), Unix, Parent: 871, Ancestors: [871, 872]),
            new("node", 871, t, "node /usr/local/lib/node_modules/npm/bin/npx-cli.js -y @openai/codex"),
            // a native Codex built under a folder named shims is no shim
            new("codex", 880, t.AddSeconds(2), Unix, Parent: 881, Ancestors: [881]),
            new("codex", 881, t, "/home/u/work/shims/codex/target/release/codex"),
            new("codex", 890, t.AddSeconds(2), Unix, Parent: 891, Ancestors: [891]),
            new("codex", 891, t, "/home/u/.volta/bin/tools/codex"),
        };

        var (observation, _) = SystemProcessInspector.Classify(AgentKind.Codex, "codex", listing, listed: true, windows: true, _ => false);

        Assert.Equal([100, 103, 200, 201, 300, 302, 400, 401, 500, 501, 600, 601, 700, 702, 800, 801, 810, 811, 820, 821, 830, 831, 840, 841, 850, 851, 860, 861, 870, 871, 880, 881, 890, 891], observation.Processes.Select(p => p.Id).Order());
        Assert.Equal([103, 201, 302, 801, 811, 821, 831, 871], observation.Launchers.Order());
    }

    // Found in review (#437): on Windows a parent's pid outlives it. Another waiting Codex's child
    // took the pid of this executable's exited parent, and the walk went on up to that Codex,
    // which was then taken for this one's launcher and its hold dropped.
    [Fact]
    public void An_executables_ancestry_ends_at_a_process_that_started_after_the_one_below_it()
    {
        var t = DateTimeOffset.Parse("2026-11-01T00:54:42Z", System.Globalization.CultureInfo.InvariantCulture);
        var parents = new Dictionary<int, int> { [2] = 3, [5] = 6, [6] = 7, [7] = 8, [8] = 9, [10] = 11, [11] = 10 };
        var starts = new Dictionary<int, DateTimeOffset>
        {
            [2] = t.AddSeconds(20), // the pid of the executable's exited parent, taken by W's child
            [3] = t, // W, a Codex waiting on its question
            [5] = t.AddSeconds(5), [6] = t.AddSeconds(1), [7] = t.AddHours(-1), // a shell, npx, a terminal
            [9] = t.AddHours(-2), // above one whose start cannot be read
            [10] = t, [11] = t, // a loop
        };
        int[] Walk(int parent, DateTimeOffset? started) => SystemProcessInspector.Ancestors(parent, started,
            pid => parents.TryGetValue(pid, out var p) ? p : null, pid => starts.TryGetValue(pid, out var s) ? s : null);

        Assert.Empty(Walk(2, t.AddSeconds(10)));
        Assert.Equal([5, 6, 7], Walk(5, t.AddSeconds(10)));
        Assert.Empty(Walk(5, null));
        Assert.Equal([10, 11], Walk(10, t));
    }

    [Fact]
    public void VS_Codes_copilot_shim_is_left_out_when_the_real_cli_it_started_is_listed()
    {
        // node-b's processes (#615): Agency runs Copilot through VS Code's shim, which starts the
        // real CLI with the same arguments. The CLI holds the session's lock; the shim held
        // discovery for two minutes on every launch and every restart.
        var t = DateTimeOffset.Parse("2026-11-03T21:08:13.123Z", System.Globalization.CultureInfo.InvariantCulture);
        const string Shim = @"""C:\Program Files\Microsoft VS Code\bin\copilot-shim\copilot.exe""";
        const string Cli = @"""C:\Users\u\AppData\Local\GitHubCopilotCLI\copilot.exe""";
        static string Args(int n) => $@" --log-dir C:\Users\u\AppData\Local\agency\logs\session_{n}";
        var listing = new SystemProcessInspector.ListedProcess[]
        {
            new("copilot", 17444, t, Shim + Args(1), Parent: 19304), // its parent is agency.exe
            new("copilot", 2076, t.AddMilliseconds(18), Cli + Args(1), Parent: 17444),
            new("copilot", 37460, t.AddHours(3), Shim + Args(2), Parent: 54020),
            new("copilot", 25204, t.AddHours(3).AddMilliseconds(17), Cli + Args(2), Parent: 37460),
            new("copilot", 56232, t.AddHours(9), Shim + Args(3), Parent: 35068),
            new("copilot", 57740, t.AddHours(9).AddMilliseconds(19), Cli + Args(3), Parent: 56232),
            new("copilot", 32264, t.AddHours(9).AddMinutes(4), Shim + Args(4), Parent: 25968),
            new("copilot", 30240, t.AddHours(9).AddMinutes(4).AddMilliseconds(20), Cli + Args(4), Parent: 32264),
        };

        var (observation, kept) = SystemProcessInspector.Classify(AgentKind.Copilot, "copilot", listing, listed: true, windows: true, _ => false);

        Assert.Equal([2076, 25204, 57740, 30240], observation.Processes.Select(p => p.Id));
        Assert.True(observation.Known);
        Assert.Equal(listing.Select(p => p.Id), kept.Select(p => p.Id));
    }

    // #7432: a Copilot whose one Copilot child names the same --session-id, and started no earlier, relaunched itself into that child; both
    // stay listed. Another id, a child older than it, two such children, or a start time unknown is no relaunch.
    [Fact]
    public void A_copilot_relaunched_into_a_child_with_its_session_id_is_read_as_one()
    {
        var t = DateTimeOffset.Parse("2026-12-14T15:42:00Z", System.Globalization.CultureInfo.InvariantCulture);
        const string Cli = @"C:\Users\u\AppData\Local\GitHubCopilotCLI\copilot.exe";
        const string X = "fda163a6-d439-416d-b081-2789c3aba15b", Y = "9838438a-039c-46c8-8fbf-98da076e4d51";
        var listing = new SystemProcessInspector.ListedProcess[]
        {
            new("copilot", 7100, t, $"{Cli} --session-id {X} --banner -i go", Parent: 29692),
            new("copilot", 42120, t.AddMinutes(30), $"{Cli} --banner --yolo --session-id {X}", Parent: 7100),
            new("copilot", 200, t, $"{Cli} --session-id {X}", Parent: 1), // another id below it
            new("copilot", 201, t.AddMinutes(1), $"{Cli} --session-id {Y}", Parent: 200),
            new("copilot", 300, t.AddMinutes(5), $"{Cli} --session-id {Y}", Parent: 1), // a child older than it
            new("copilot", 301, t, $"{Cli} --yolo --session-id {Y}", Parent: 300),
            new("copilot", 400, t, $"{Cli} --session-id {Y}", Parent: 1), // two such children
            new("copilot", 401, t.AddMinutes(1), $"{Cli} --yolo --session-id {Y}", Parent: 400),
            new("copilot", 402, t.AddMinutes(1), $"{Cli} --yolo --session-id {Y}", Parent: 400),
            new("copilot", 500, null, $"{Cli} --session-id {Y}", Parent: 1), // no start time to tell
            new("copilot", 501, t, $"{Cli} --yolo --session-id {Y}", Parent: 500),
        };

        var (observation, _) = SystemProcessInspector.Classify(AgentKind.Copilot, "copilot", listing, listed: true, windows: true, _ => false);

        Assert.Equal(listing.Select(p => p.Id), observation.Processes.Select(p => p.Id));
        Assert.Equal(new Dictionary<int, int> { [42120] = 7100 }, observation.CopilotRelaunchOf);
    }

    // #919: an in-place /restart of a copilot started with no --session-id: the old copilot.exe stays, waiting on its one child, which
    // keeps the --log-dir. Read as a restart: the edge joins the two for discovery and counting, but unlike an id relaunch (#7432) it
    // never vouches for a lock holder, since a shared dir is not proof. Another dir, two such children, an unknown start, an older
    // child, a wrapper with a --session-id (ids decide: different ones under one dir are two sessions), or a --log-dir seen only
    // after `--` or inside a prompt is no restart.
    [Fact]
    public void A_copilot_restarted_in_place_into_a_child_with_its_log_dir_is_read_as_one()
    {
        var t = DateTimeOffset.Parse("2026-11-02T21:08:10Z", System.Globalization.CultureInfo.InvariantCulture);
        const string Cli = @"C:\Users\u\AppData\Local\GitHubCopilotCLI\copilot.exe";
        const string Dir = @"C:\Users\u\AppData\Local\agency\logs\session_20261102_130810_19304";
        const string X = "fda163a6-d439-416d-b081-2789c3aba15b", Y = "9838438a-039c-46c8-8fbf-98da076e4d51";
        var listing = new SystemProcessInspector.ListedProcess[]
        {
            new("copilot", 2076, t, $"{Cli} --log-dir {Dir}", Parent: 19304),
            new("copilot", 31164, t.AddDays(3), $"{Cli} --log-dir={Dir}\\ --yolo", Parent: 2076),
            new("copilot", 200, t, $"{Cli} --log-dir {Dir}", Parent: 1), // another dir below it
            new("copilot", 201, t.AddMinutes(1), $"{Cli} --log-dir {Dir}_2", Parent: 200),
            new("copilot", 300, t, $"{Cli} --log-dir {Dir}", Parent: 1), // two such children
            new("copilot", 301, t.AddMinutes(1), $"{Cli} --log-dir {Dir}", Parent: 300),
            new("copilot", 302, t.AddMinutes(1), $"{Cli} --log-dir {Dir}", Parent: 300),
            new("copilot", 400, null, $"{Cli} --log-dir {Dir}", Parent: 1), // no start time to tell
            new("copilot", 401, t, $"{Cli} --log-dir {Dir}", Parent: 400),
            new("copilot", 500, t.AddMinutes(5), $"{Cli} --log-dir {Dir}", Parent: 1), // a child older than it
            new("copilot", 501, t, $"{Cli} --log-dir {Dir}", Parent: 500),
            new("copilot", 600, t, $"{Cli} --session-id {X} --log-dir {Dir}", Parent: 1), // ids differ, the dir is the same
            new("copilot", 601, t.AddMinutes(1), $"{Cli} --session-id {Y} --log-dir {Dir}", Parent: 600),
            new("copilot", 700, t, $"{Cli} --session-id {X} --log-dir {Dir}", Parent: 1), // an id above, none below
            new("copilot", 701, t.AddMinutes(1), $"{Cli} --log-dir {Dir}", Parent: 700),
            new("copilot", 800, t, $"{Cli} --log-dir {Dir}", Parent: 1), // the dir only after `--`
            new("copilot", 801, t.AddMinutes(1), $"{Cli} -- --log-dir={Dir}", Parent: 800),
            new("copilot", 900, t, $"{Cli} --log-dir {Dir}", Parent: 1), // the dir only inside a prompt
            new("copilot", 901, t.AddMinutes(1), $"{Cli} -p \"--log-dir={Dir}\"", Parent: 900),
            new("copilot", 1000, t, $"{Cli} --log-dir {Dir}_3", Parent: 1), // the real dir comes first; the prompt's is ignored
            new("copilot", 1001, t.AddMinutes(1), $"{Cli} --log-dir {Dir}_3 -i \"--log-dir={Dir}\"", Parent: 1000),
        };

        var (observation, _) = SystemProcessInspector.Classify(AgentKind.Copilot, "copilot", listing, listed: true, windows: true, _ => false);

        Assert.Equal(listing.Select(p => p.Id), observation.Processes.Select(p => p.Id));
        Assert.Equal(new Dictionary<int, int> { [31164] = 2076, [1001] = 1000 }, observation.CopilotRestartOf);
        Assert.Empty(observation.CopilotRelaunchOf);
    }

    [Fact]
    public void A_copilot_that_is_not_its_childs_launcher_stays_counted()
    {
        var t = DateTimeOffset.Parse("2026-11-03T21:08:13.123Z", System.Globalization.CultureInfo.InvariantCulture);
        const string Shim = @"""C:\Program Files\Microsoft VS Code\bin\copilot-shim\copilot.exe""";
        const string Cli = @"""C:\Users\u\AppData\Local\GitHubCopilotCLI\copilot.exe""";
        const string Args = @" --log-dir C:\Users\u\AppData\Local\agency\logs\session_1";
        var listing = new SystemProcessInspector.ListedProcess[]
        {
            new("copilot", 100, t, Shim + Args, Parent: 1), // its CLI has gone, or not started yet
            new("copilot", 200, t, Shim + Args, Parent: 1),
            new("copilot", 201, t.AddMilliseconds(18), Cli + " --resume", Parent: 200), // a CLI started for something else
            new("copilot", 300, t.AddMinutes(1), Shim + Args, Parent: 1), // took the id of 301's launcher, which has gone
            new("copilot", 301, t, Cli + Args, Parent: 300),
            new("copilot", 400, null, Shim + Args, Parent: 1), // no start time to tell
            new("copilot", 401, t, Cli + Args, Parent: 400),
            // a real CLI that starts another with the same arguments: either may hold a session
            new("copilot", 500, t, Cli + Args, Parent: 1),
            new("copilot", 501, t.AddMilliseconds(18), Cli + Args, Parent: 500),
            new("copilot", 510, t, Cli, Parent: 1),
            new("copilot", 511, t.AddMilliseconds(18), Cli, Parent: 510),
            new("copilot", 600, t, "copilot" + Args, Parent: 1), // started by bare name: nothing says it is the shim
            new("copilot", 601, t.AddMilliseconds(18), Cli + Args, Parent: 600),
        };

        var (observation, _) = SystemProcessInspector.Classify(AgentKind.Copilot, "copilot", listing, listed: true, windows: true, _ => false);

        Assert.Equal([100, 200, 201, 300, 301, 400, 401, 500, 501, 510, 511, 600, 601], observation.Processes.Select(p => p.Id));
        // #919: a CLI with no --session-id waiting on one younger child under the same --log-dir is the /restart shape, so 500/501
        // and 600/601 are each read as one restarted session; both stay counted.
        Assert.Equal(new Dictionary<int, int> { [501] = 500, [601] = 600 }, observation.CopilotRestartOf);
        Assert.Empty(observation.CopilotRelaunchOf);

        var codex = new SystemProcessInspector.ListedProcess[]
        {
            new("codex", 700, t, @"C:\a\copilot-shim\codex.exe --cd x"),
            new("codex", 701, t.AddMilliseconds(18), @"C:\b\codex.exe --cd x", Parent: 700),
        };
        Assert.Equal([700, 701], SystemProcessInspector.Classify(AgentKind.Codex, "codex", codex, listed: true, windows: true, _ => false)
            .Observation.Processes.Select(p => p.Id));
    }

    [Fact]
    public void A_loader_run_through_npms_bin_link_is_recognised_by_what_the_link_points_at()
    {
        var links = new Dictionary<string, string>
        {
            ["/usr/local/bin/codex"] = "/usr/local/lib/node_modules/@openai/codex/bin/codex.js",
            ["/usr/local/bin/copilot"] = "/usr/local/lib/node_modules/@github/copilot/npm-loader.js",
            ["/usr/local/bin/other"] = "/usr/local/lib/node_modules/@openai/codex/index.js",
        };
        string? Resolve(string path) => links.TryGetValue(path, out var target) ? target : null;

        Assert.True(SystemProcessInspector.IsLoaderScript(AgentKind.Codex, "node /usr/local/bin/codex", Resolve));
        Assert.True(SystemProcessInspector.IsLoaderScript(AgentKind.Copilot, "node /usr/local/bin/copilot --banner", Resolve));
        Assert.False(SystemProcessInspector.IsLoaderScript(AgentKind.Codex, "node /usr/local/bin/other", Resolve));
        // A link that cannot be followed is not taken for a loader: the process stays counted.
        Assert.False(SystemProcessInspector.IsLoaderScript(AgentKind.Codex, "node /opt/bin/codex", Resolve));
        // Only the script node runs counts, not a loader's path later on its command line.
        Assert.False(SystemProcessInspector.IsLoaderScript(AgentKind.Copilot,
            @"node C:\npm\node_modules\@github\copilot\index.js -p ""see C:\npm\node_modules\@github\copilot\npm-loader.js""", Resolve));
        Assert.True(SystemProcessInspector.IsLoaderScript(AgentKind.Copilot,
            @"node --no-warnings C:\npm\node_modules\@github\copilot\npm-loader.js --session-id x", Resolve));
    }

    [Fact]
    public void A_real_bin_link_to_the_loader_is_followed()
    {
        var root = Directory.CreateTempSubdirectory("loader-link").FullName;
        try
        {
            var script = Path.Combine(root, "node_modules", "@openai", "codex", "bin", "codex.js");
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            File.WriteAllText(script, "");
            var link = Path.Combine(root, "codex");
            try { File.CreateSymbolicLink(link, script); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // Windows without the privilege
            Assert.True(SystemProcessInspector.IsLoaderScript(AgentKind.Codex, $"node \"{link}\""));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Ownership_is_only_consulted_on_Windows()
    {
        var listing = new SystemProcessInspector.ListedProcess[] { new("node", 11, null, null) };

        var (observation, _) = SystemProcessInspector.Classify(AgentKind.Copilot, "copilot", listing, listed: true, windows: false,
            _ => throw new InvalidOperationException("ownership is a Windows question"));

        Assert.Equal([11], observation.Unidentified.Select(p => p.Id));
        Assert.False(observation.Known);
    }

    [Fact]
    public void This_users_own_process_is_never_taken_for_another_users()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.False(ProcessOwnership.AnotherUsers(Environment.ProcessId));
    }

    // Convert to headless: the npm loader behind the console's Copilot is left out while its child runs and listed again as it exits,
    // forwarding the same --session-id; seen behind the console before the exit, it is the console still, not another holder.
    [Fact]
    public void A_console_launcher_left_exiting_is_not_another_holder()
    {
        using var f = new Fixture();
        const string Id = "5b6c7d8e-9f0a-4b1c-8d2e-3f4a5b6c7d8e";
        var t = DateTimeOffset.UtcNow.AddMinutes(-5);
        const string Native = @"C:\Users\u\AppData\Roaming\npm\node_modules\@github\copilot\node_modules\@github\copilot-win32-x64\copilot.exe";
        SystemProcessInspector.ListedProcess loader = new("node", 9100, t, $@"node C:\Users\u\AppData\Roaming\npm\node_modules\@github\copilot\npm-loader.js --session-id {Id}");
        SystemProcessInspector.ListedProcess child = new("copilot", 9200, t.AddMilliseconds(300), $"{Native} --session-id {Id}", Parent: 9100);
        AgentProcessObservation Observe(params SystemProcessInspector.ListedProcess[] listing) =>
            SystemProcessInspector.Classify(AgentKind.Copilot, "copilot", listing, listed: true, windows: true, _ => false).Observation;
        var console = new HashSet<SessionProcess> { new(9200, child.StartedAt) };

        Assert.Null(CopilotDiscovery.OtherHolder(f.CopilotHome, Id, Observe(child, loader), console));
        Assert.Null(CopilotDiscovery.OtherHolder(f.CopilotHome, Id, Observe(loader), console));
        Assert.Equal("other-holder", CopilotDiscovery.OtherHolder(f.CopilotHome, Id, Observe(loader), new HashSet<SessionProcess> { new(9200, child.StartedAt) }));
    }

    [Fact]
    public void A_shim_pid_a_later_loader_reuses_is_not_the_console()
    {
        using var f = new Fixture();
        const string Id = "5b6c7d8e-9f0a-4b1c-8d2e-3f4a5b6c7d8e";
        var t = DateTimeOffset.UtcNow.AddMinutes(-30);
        const string Shim = @"C:\Users\u\AppData\Roaming\npm\node_modules\@github\copilot\copilot-shim\copilot.exe";
        const string Native = @"C:\Users\u\AppData\Roaming\npm\node_modules\@github\copilot\node_modules\@github\copilot-win32-x64\copilot.exe";
        static SystemProcessInspector.ListedProcess Loader(int pid, DateTimeOffset at) =>
            new("node", pid, at, $@"node C:\Users\u\AppData\Roaming\npm\node_modules\@github\copilot\npm-loader.js --session-id {Id}");
        AgentProcessObservation Observe(params SystemProcessInspector.ListedProcess[] listing) =>
            SystemProcessInspector.Classify(AgentKind.Copilot, "copilot", listing, listed: true, windows: true, _ => false).Observation;
        var cli = new SystemProcessInspector.ListedProcess("copilot", 9200, t.AddMilliseconds(300), $"{Native} --session-id {Id}", Parent: 9150);
        var console = new HashSet<SessionProcess> { new(9200, cli.StartedAt) };

        Assert.Null(CopilotDiscovery.OtherHolder(f.CopilotHome, Id, Observe(Loader(9100, t), new("copilot", 9150, t.AddMilliseconds(100), $"{Shim} --session-id {Id}", Parent: 9100), cli), console));
        Assert.Contains(console, c => c.Id == 9100);

        var later = t.AddMinutes(10);
        var shim2 = new SystemProcessInspector.ListedProcess("copilot", 9150, later.AddMilliseconds(100), $"{Shim} --session-id {Id}", Parent: 9300);
        var cli2 = new SystemProcessInspector.ListedProcess("copilot", 9400, later.AddMilliseconds(300), $"{Native} --session-id {Id}", Parent: 9150);
        Assert.Equal("other-holder", CopilotDiscovery.OtherHolder(f.CopilotHome, Id, Observe(Loader(9300, later), shim2, cli2), console));
        Assert.DoesNotContain(console, c => c.Id == 9300);
        Assert.Equal("other-holder", CopilotDiscovery.OtherHolder(f.CopilotHome, Id, Observe(Loader(9300, later)), console));
    }

    [Theory]
    [InlineData("copilot --resume 5B6C7D8E-9F0A-4B1C-8D2E-3F4A5B6C7D8E", "5b6c7d8e-9f0a-4b1c-8d2e-3f4a5b6c7d8e")]
    [InlineData("copilot --resume=5b6c7d8e-9f0a-4b1c-8d2e-3f4a5b6c7d8e --model x", "5b6c7d8e-9f0a-4b1c-8d2e-3f4a5b6c7d8e")]
    [InlineData("copilot --resume", "")]
    [InlineData("copilot --resume --model x", "")]
    [InlineData("copilot --continue", "")]
    [InlineData("copilot --resume 5b6c7d8e-9f0a-4b1c-8d2e-3f4a5b6c7d8e --resume 11111111-1111-4111-8111-111111111111", "")]
    [InlineData("copilot --model x", null)]
    public void A_resume_names_its_session_or_reads_as_unknown(string commandLine, string? target) =>
        Assert.Equal(target, CopilotDiscovery.ResumeTarget(commandLine));
}

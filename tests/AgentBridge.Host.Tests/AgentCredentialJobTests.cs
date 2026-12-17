using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// design/agent-principals.md §3.4, "Session job": a caller whose parent chain no longer reaches the session's root (a shell whose parent
// exited) is still accepted when it is a member of the job the host made for that launch. The ancestor rule is unchanged, and a job
// is never trusted by name: the host asks about this credential's own job, for this credential's own root, for this caller.
public sealed class AgentCredentialJobTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abjob-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset CallerStarted = Started.AddMinutes(5);

    public AgentCredentialJobTests() => Directory.CreateDirectory(root);

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    // The job service as a test sees it: what was enrolled, what is a member, and every question asked.
    sealed class FakeJobs : ISessionJobs
    {
        public readonly List<(string Key, int Pid, DateTimeOffset Started)> Enrolled = [];
        public readonly HashSet<(string Key, int Pid)> Members = [];
        public readonly List<(string Key, int RootPid, DateTimeOffset RootStarted, int Pid, DateTimeOffset? Started)> Asked = [];
        public readonly List<string> Released = [];
        // What the host would still hold: like the real service, a release before the job exists releases nothing.
        public readonly HashSet<string> Held = [];
        public Exception? EnrollFails, ReleaseFails, ContainsFails;
        public Action? DuringEnroll;

        public void Enroll(string key, int processId, DateTimeOffset startedAt)
        {
            DuringEnroll?.Invoke();
            if (EnrollFails is not null) { throw EnrollFails; }
            Enrolled.Add((key, processId, startedAt));
            Held.Add(key);
        }

        public void Release(string key) { Released.Add(key); Held.Remove(key); if (ReleaseFails is not null) { throw ReleaseFails; } }

        public bool Contains(string key, int rootPid, DateTimeOffset rootStartedAt, int processId, DateTimeOffset? startedAt)
        {
            Asked.Add((key, rootPid, rootStartedAt, processId, startedAt));
            if (ContainsFails is not null) { throw ContainsFails; }
            return Enrolled.Any(e => e.Key == key && e.Pid == rootPid && e.Started == rootStartedAt) && Members.Contains((key, processId));
        }
    }

    // A tool shell whose parent has exited: the chain stops at it and never reaches the session root.
    static ProcessAncestry Orphan(int pid = 300, bool complete = true) => new([new PeerProcess(pid, CallerStarted, "pwsh.exe")], complete);

    static ProcessAncestry Inside() => new([new PeerProcess(300, CallerStarted, "pwsh.exe"), new PeerProcess(100, Started, "agent.exe")], true);

    AgentCredentials Store(ISessionJobs? jobs, List<string>? lines = null, Func<int, DateTimeOffset, bool>? alive = null) =>
        new(root, "machine1", log: lines is null ? null : lines.Add, rootAlive: alive, jobs: jobs);

    // A launch the host bound to its process, enrolled in a job whose member is the orphan caller (pid 300).
    static (string Token, string Key) Launched(AgentCredentials store, FakeJobs jobs, string session = "sess-1", string launch = "launch-1", int rootPid = 100)
    {
        var token = store.Prepare(session, launch)!;
        store.Bind(launch, rootPid, Started);
        var key = jobs.Enrolled.Single(e => e.Pid == rootPid).Key;
        jobs.Members.Add((key, 300));
        return (token, key);
    }

    // H2 (Eng ruling, Dec 14): a headless launch's token is issued under its launch's provisional session, bound to the keeper at spawn, and
    // answers nothing until the keeper names its session; naming takes the session (another credential of it is revoked) once, in one save.
    [Fact]
    public void A_headless_token_answers_nothing_until_named_then_takes_the_session_once()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        var provisional = "h" + Guid.NewGuid().ToString("N");
        var token = store.PrepareHeadless(provisional, provisional, 1)!;
        store.Bind(provisional, 100, Started);
        Assert.Null(store.Check(token, Inside()).Accepted);
        var (older, _) = Launched(store, jobs, session: "sess-h", launch: "launch-old", rootPid: 150);

        Assert.True(store.NameLaunched(provisional, "sess-h"));
        Assert.Equal("sess-h", store.Check(token, Inside()).Accepted?.Session);
        Assert.Equal("sess-h", Store(new FakeJobs()).Check(token, Inside()).Accepted?.Session);
        Assert.Null(store.Check(older, new([new PeerProcess(300, CallerStarted, "pwsh.exe"), new PeerProcess(150, Started, "agent.exe")], true)).Accepted);
        Assert.False(store.NameLaunched(provisional, "sess-other"));
        Assert.Equal("sess-h", store.Check(token, Inside()).Accepted?.Session);
        Assert.Throws<ArgumentException>(() => store.PrepareHeadless(Guid.NewGuid().ToString("D"), "x", 1));
    }

    // #7424 (#7337 P3): a token never bound to a keeper (a replayed launch prepares one, then answers with the session its first keeper named)
    // is never named: naming it would revoke the live, keeper-bound credential of that session for one bound to nothing.
    [Fact]
    public void An_unbound_headless_token_is_never_named_and_the_sessions_live_credential_stands()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        var (live, liveKey) = Launched(store, jobs, session: "sess-live", launch: "launch-live", rootPid: 150);
        var liveTree = new ProcessAncestry([new PeerProcess(300, CallerStarted, "pwsh.exe"), new PeerProcess(150, Started, "agent.exe")], true);
        var provisional = "h" + Guid.NewGuid().ToString("N");
        store.PrepareHeadless(provisional, provisional, 1);

        Assert.False(store.NameLaunched(provisional, "sess-live"));
        Assert.Equal("sess-live", store.Check(live, liveTree).Accepted?.Session);
        Assert.DoesNotContain(liveKey, jobs.Released);
    }

    // Eng's (2), (4), (6): named and bound to the keeper, the token answers only inside the keeper's tree, only with the launch's read scope,
    // and is revoked once the keeper has exited.
    [Fact]
    public void A_named_headless_token_answers_only_inside_the_keepers_tree_with_read_scope_and_dies_with_the_keeper()
    {
        var alive = true;
        var store = new AgentCredentials(root, "machine1", jobs: new FakeJobs(), rootAlive: (_, _) => alive, rootGone: (_, _) => !alive);
        var provisional = "h" + Guid.NewGuid().ToString("N");
        var token = store.PrepareHeadless(provisional, provisional, 1)!;
        store.Bind(provisional, 100, Started);
        Assert.True(store.NameLaunched(provisional, "sess-k"));

        Assert.Equal((AgentProtocol.ScopeRead, 1), (store.Check(token, Inside()).Accepted?.Scope, store.Check(token, Inside()).Accepted?.Depth));
        // Eng's #7509 (2): exactly a console launch's credential, scope and depth, nothing wider.
        var console = store.Prepare("sess-console", "launch-console", 1)!;
        store.Bind("launch-console", 100, Started);
        var consoleAccepted = store.Check(console, Inside()).Accepted!;
        Assert.Equal((consoleAccepted.Scope, consoleAccepted.Depth), (store.Check(token, Inside()).Accepted?.Scope, store.Check(token, Inside()).Accepted?.Depth));
        var stranger = new ProcessAncestry([new PeerProcess(300, CallerStarted, "pwsh.exe"), new PeerProcess(999, Started, "other.exe")], true);
        Assert.Null(store.Check(token, stranger).Accepted);

        alive = false;
        Assert.Null(store.Check(token, Inside()).Accepted);
        alive = true;
        Assert.Null(store.Check(token, Inside()).Accepted);
    }

    // Unnamed after its commit window (120 s), the token is gone and can no longer be named; a token given up or revoked answers nothing.
    [Fact]
    public void An_unnamed_headless_token_expires_and_a_given_up_or_revoked_one_answers_nothing()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
        var store = new AgentCredentials(root, "machine1", time: time, jobs: new FakeJobs());
        var late = "h" + Guid.NewGuid().ToString("N");
        store.PrepareHeadless(late, late, 1);
        store.Bind(late, 100, Started);
        time.Advance(AgentCredentials.HeadlessCommit + TimeSpan.FromSeconds(1));
        Assert.False(store.NameLaunched(late, "sess-late"));

        var dropped = "h" + Guid.NewGuid().ToString("N");
        var droppedToken = store.PrepareHeadless(dropped, dropped, 1)!;
        store.Bind(dropped, 100, Started);
        store.AbandonUnnamed(dropped);
        Assert.False(store.NameLaunched(dropped, "sess-d"));
        Assert.Null(store.Check(droppedToken, Inside()).Accepted);

        var revoked = "h" + Guid.NewGuid().ToString("N");
        var revokedToken = store.PrepareHeadless(revoked, revoked, 1)!;
        store.Bind(revoked, 100, Started);
        Assert.True(store.NameLaunched(revoked, "sess-r"));
        store.RevokeLaunch(revoked);
        Assert.Null(store.Check(revokedToken, Inside()).Accepted);
    }

    // Eng's H2 hold condition (2), Dec 14: naming is atomic. A save that fails mid-naming leaves the session's old credential intact (still
    // answering, its job still held) and the headless token unnamed, in memory and on disk; the next naming then binds the new one fully.
    [AgentBridge.Transport.Tests.WindowsFact("a held file fails the save only on Windows")]
    public void A_naming_whose_save_fails_leaves_the_old_credential_intact_and_the_next_binds_the_new_one_fully()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        var (older, olderKey) = Launched(store, jobs, session: "sess-a", launch: "launch-old", rootPid: 150);
        var olderTree = new ProcessAncestry([new PeerProcess(300, CallerStarted, "pwsh.exe"), new PeerProcess(150, Started, "agent.exe")], true);
        var provisional = "h" + Guid.NewGuid().ToString("N");
        var token = store.PrepareHeadless(provisional, provisional, 1)!;
        store.Bind(provisional, 100, Started);

        using (new FileStream(Path.Combine(root, AgentCredentials.FileName), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<Exception>(() => store.NameLaunched(provisional, "sess-a"));
        }
        Assert.Equal("sess-a", store.Check(older, olderTree).Accepted?.Session);
        Assert.DoesNotContain(olderKey, jobs.Released);
        Assert.Null(store.Check(token, Inside()).Accepted);
        Assert.Equal("sess-a", Store(new FakeJobs()).Check(older, olderTree).Accepted?.Session);

        Assert.True(store.NameLaunched(provisional, "sess-a"));
        Assert.Equal("sess-a", store.Check(token, Inside()).Accepted?.Session);
        Assert.Null(store.Check(older, olderTree).Accepted);
        Assert.Contains(olderKey, jobs.Released);
    }

    // Eng's H2 hold condition (2): an unnamed headless token does not survive a host restart. Its launch's pending start is gone with the old
    // host, so nothing can name it: the restarted store drops it at load rather than holding it for its commit window.
    [Fact]
    public void A_host_restart_drops_an_unnamed_headless_token()
    {
        var store = Store(new FakeJobs());
        var provisional = "h" + Guid.NewGuid().ToString("N");
        var token = store.PrepareHeadless(provisional, provisional, 1)!;
        store.Bind(provisional, 100, Started);
        var named = "h" + Guid.NewGuid().ToString("N");
        var namedToken = store.PrepareHeadless(named, named, 1)!;
        store.Bind(named, 100, Started);
        Assert.True(store.NameLaunched(named, "sess-n"));

        var lines = new List<string>();
        var restarted = Store(new FakeJobs(), lines);
        Assert.False(restarted.NameLaunched(provisional, "sess-late"));
        Assert.Null(restarted.Check(token, Inside()).Accepted);
        Assert.Equal("sess-n", restarted.Check(namedToken, Inside()).Accepted?.Session);
        Assert.Contains(lines, l => l.Contains("did not survive a host restart", StringComparison.Ordinal));
        Assert.DoesNotContain(provisional, File.ReadAllText(Path.Combine(root, AgentCredentials.FileName)));
    }

    [Fact]
    public void A_caller_whose_chain_does_not_reach_the_root_but_who_is_in_the_sessions_job_is_accepted()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        var (token, key) = Launched(store, jobs);
        var decision = store.Check(token, Orphan());
        Assert.NotNull(decision.Accepted);
        Assert.Equal("sess-1", decision.Accepted!.Session);
        // It asked about this credential's own job, for this credential's recorded root, for this exact caller (pid and start time).
        Assert.Equal((key, 100, Started, 300, (DateTimeOffset?)CallerStarted), Assert.Single(jobs.Asked));
        Assert.NotEqual(token, key);
    }

    [Fact]
    public void A_caller_in_neither_the_chain_nor_the_job_is_refused_and_logged()
    {
        var jobs = new FakeJobs();
        var lines = new List<string>();
        var store = Store(jobs, lines);
        var (token, _) = Launched(store, jobs);
        var decision = store.Check(token, Orphan(pid: 999));
        Assert.Null(decision.Accepted);
        Assert.Equal("callerOutsideSession: the session's process is absent from the caller's ancestry and membership in its session Job could not be verified; a matching token alone does not identify the caller", decision.Refusal);
        Assert.Contains(lines, l => l.Contains(decision.Refusal!, StringComparison.Ordinal));
        Assert.All(lines, l => Assert.DoesNotContain(token, l));
    }

    [Fact]
    public void A_child_that_broke_away_from_the_job_has_only_the_ancestor_rule()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        var (token, key) = Launched(store, jobs);
        jobs.Members.Remove((key, 300));
        Assert.Null(store.Check(token, Orphan()).Accepted);
        Assert.NotNull(store.Check(token, Inside()).Accepted);
    }

    [Fact]
    public void Another_sessions_job_never_admits_a_caller_to_this_one()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        var (first, _) = Launched(store, jobs, "sess-1", "launch-1", rootPid: 100);
        var second = store.Prepare("sess-2", "launch-2")!;
        store.Bind("launch-2", 200, Started);
        var keyOfSecond = jobs.Enrolled.Single(e => e.Pid == 200).Key;
        jobs.Members.Remove((jobs.Enrolled.Single(e => e.Pid == 100).Key, 300));
        jobs.Members.Add((keyOfSecond, 300));
        var decision = store.Check(first, Orphan());
        Assert.Null(decision.Accepted);
        Assert.StartsWith("callerOutsideSession:", decision.Refusal);
        Assert.Equal("sess-2", store.Check(second, Orphan()).Accepted!.Session);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("enrollment failed")]
    [InlineData("membership unreadable")]
    public void An_unverified_job_reports_the_missing_proof_without_claiming_known_nonmembership(string what)
    {
        var jobs = new FakeJobs();
        if (what == "enrollment failed") { jobs.EnrollFails = new InvalidOperationException("fixture"); }
        var store = Store(what == "unavailable" ? null : jobs);
        var token = store.Prepare("sess-1", "launch-1")!;
        store.Bind("launch-1", 100, Started);
        if (what == "membership unreadable") { jobs.ContainsFails = new InvalidOperationException("fixture"); }

        var decision = store.Check(token, Orphan());

        Assert.Null(decision.Accepted);
        Assert.StartsWith("callerOutsideSession:", decision.Refusal);
        Assert.Contains("membership in its session Job could not be verified", decision.Refusal);
        Assert.NotNull(store.Check(token, Inside()).Accepted);
    }

    [Fact]
    public void A_job_never_makes_up_for_a_partial_ancestry_or_a_dead_root()
    {
        var jobs = new FakeJobs();
        var alive = true;
        var store = Store(jobs, alive: (_, _) => alive);
        var (token, _) = Launched(store, jobs);
        var partial = store.Check(token, Orphan(complete: false));
        Assert.Null(partial.Accepted);
        Assert.Equal("credential presented from outside its session: the caller's ancestry could only be read in part", partial.Refusal);
        Assert.Empty(jobs.Asked);
        alive = false;
        Assert.Null(store.Check(token, Orphan()).Accepted);
    }

    [Fact]
    public void A_caller_without_a_start_time_is_not_asked_about_by_pid_alone()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        var (token, _) = Launched(store, jobs);
        Assert.Null(store.Check(token, new ProcessAncestry([new PeerProcess(300, null, "pwsh.exe")], true)).Accepted);
        Assert.Empty(jobs.Asked);
    }

    [Fact]
    public void A_launch_that_never_bound_is_never_enrolled_and_a_failed_enrolment_does_not_fail_the_launch()
    {
        var jobs = new FakeJobs { EnrollFails = new InvalidOperationException("no job") };
        var lines = new List<string>();
        var store = Store(jobs, lines);
        var token = store.Prepare("sess-1", "launch-1")!;
        Assert.Empty(jobs.Enrolled);
        store.Bind("launch-1", 100, Started);
        Assert.Contains(lines, l => l.Contains("session job") && l.Contains("InvalidOperationException"));
        Assert.NotNull(store.Check(token, Inside()).Accepted);
        Assert.Null(store.Check(token, Orphan()).Accepted);
        store.Abandon("launch-1");
        Assert.Empty(jobs.Enrolled);
    }

    [Fact]
    public void A_job_that_cannot_be_read_never_admits_a_caller()
    {
        var jobs = new FakeJobs();
        var lines = new List<string>();
        var store = Store(jobs, lines);
        var (token, _) = Launched(store, jobs);
        jobs.ContainsFails = new InvalidOperationException("no job");
        Assert.Null(store.Check(token, Orphan()).Accepted);
        Assert.Contains(lines, l => l.Contains("could not be read") && l.Contains("InvalidOperationException"));
        Assert.NotNull(store.Check(token, Inside()).Accepted);
    }

    [Fact]
    public void A_job_that_cannot_be_let_go_never_leaves_a_revoked_credential_on_disk()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        Launched(store, jobs);
        jobs.ReleaseFails = new InvalidOperationException("no job");
        Assert.True(store.Revoke("sess-1", "a person revoked it"));
        Assert.Equal(0, store.Count);
        Assert.Equal(0, Store(null).Count);
    }

    [Fact]
    public void A_job_is_let_go_when_its_credential_is_revoked_replaced_or_its_session_ends()
    {
        var jobs = new FakeJobs();
        var alive = true;
        var store = Store(jobs, alive: (_, _) => alive);
        var (_, first) = Launched(store, jobs, "sess-1", "launch-1", rootPid: 100);
        Assert.True(store.Revoke("sess-1", "a person revoked it"));
        Assert.Equal([first], jobs.Released);

        var (_, second) = Launched(store, jobs, "sess-2", "launch-2", rootPid: 200);
        store.Prepare("sess-2", "launch-3");
        Assert.Contains(second, jobs.Released);

        var (token, third) = Launched(store, jobs, "sess-3", "launch-4", rootPid: 300);
        alive = false;
        Assert.Null(store.Check(token, Inside(rootPid: 300)).Accepted);
        Assert.Contains(third, jobs.Released);
    }

    static ProcessAncestry Inside(int rootPid) => new([new PeerProcess(900, CallerStarted, "pwsh.exe"), new PeerProcess(rootPid, Started, "agent.exe")], true);

    [Fact]
    public void A_credential_revoked_while_its_job_is_being_made_leaves_no_job_held()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        store.Prepare("sess-1", "launch-1");
        jobs.DuringEnroll = () => store.Revoke("sess-1", "a person revoked it");
        store.Bind("launch-1", 100, Started);
        Assert.Single(jobs.Enrolled);
        Assert.Empty(jobs.Held);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void A_restarted_host_enrols_the_live_roots_again_and_never_a_dead_or_unbound_one()
    {
        var jobs = new FakeJobs();
        var store = Store(jobs);
        var (_, live) = Launched(store, jobs, "sess-live", "launch-live", rootPid: 100);
        var (_, dead) = Launched(store, jobs, "sess-dead", "launch-dead", rootPid: 200);
        store.Prepare("sess-unbound", "launch-unbound");

        var after = new FakeJobs();
        var lines = new List<string>();
        var restarted = new AgentCredentials(root, "machine1", log: lines.Add, rootAlive: (pid, _) => pid == 100, jobs: after);
        Assert.Equal([(live, 100, Started)], after.Enrolled);
        Assert.DoesNotContain(after.Enrolled, e => e.Key == dead);
        Assert.Equal(3, restarted.Count);

        // A failure to enrol is logged, never thrown: the restarted host still starts.
        var failing = new FakeJobs { EnrollFails = new InvalidOperationException("no job") };
        var again = new AgentCredentials(root, "machine1", log: lines.Add, rootAlive: (pid, _) => pid == 100, jobs: failing);
        Assert.Equal(3, again.Count);
        Assert.Contains(lines, l => l.Contains("session job") && l.Contains("InvalidOperationException"));
    }

    [Fact]
    public void A_refusal_logs_the_callers_chain_as_image_names_and_pids_and_nothing_else()
    {
        var lines = new List<string>();
        var store = Store(null, lines);
        var token = store.Prepare("sess-1", "launch-1")!;
        store.Bind("launch-1", 100, Started);
        var chain = new ProcessAncestry([new(300, CallerStarted, @"C:\Program Files\Tools\pwsh.exe"), new(200, CallerStarted, "C:\\Users\\someone\\evil\nname.exe -Command secret"), new(150, null, null)], true);
        Assert.Null(store.Check(token, chain).Accepted);
        var line = Assert.Single(lines, l => l.Contains("outside its session"));
        Assert.Contains("caller chain 300 pwsh.exe <- 200 evilname.exe-Commandsecret <- 150 ?", line);
        Assert.DoesNotContain("Program Files", line);
        Assert.DoesNotContain("someone", line);
        Assert.DoesNotContain(token, line);
        Assert.DoesNotContain('\n', line);
        // A long chain is bounded.
        lines.Clear();
        store.Check(token, new ProcessAncestry([.. Enumerable.Range(1, 40).Select(i => new PeerProcess(1000 + i, CallerStarted, "x.exe"))], true));
        var bounded = Assert.Single(lines, l => l.Contains("outside its session"));
        Assert.Contains("1012 x.exe <- ...", bounded);
        Assert.DoesNotContain("1013", bounded);
    }

    [Fact]
    public void A_token_value_never_reaches_the_job_service_or_the_log()
    {
        var jobs = new FakeJobs();
        var lines = new List<string>();
        var store = Store(jobs, lines);
        var (token, key) = Launched(store, jobs);
        store.Check(token, Orphan());
        Assert.DoesNotContain(token, key);
        Assert.All(lines, l => Assert.DoesNotContain(token, l));
        Assert.Matches("^[0-9A-F]{64}$", key);
    }
}

using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

[Trait("Category", "Network")]
[Trait("Category", "Process")]
[Collection(WallClockTimingCollection.Name)]
public sealed class AgentLaunchWorktreeFlowTests : LaunchFlowFixture
{
    const string Principal = "agent:test/parent";
    // Every launch here creates a real git worktree, which a loaded release runner can take past the fixture's 10 s (#9040;
    // trains 50723290100 and 50751316476). Each use is an upper bound, so a longer one only slows a failure.
    static new readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    LaunchService Service(bool isolated = true, int limit = 10, Func<WorkspaceConfig, WorktreeResult, string, string?>? check = null, string? workspaceDirectory = null,
        int queueMax = 32, TimeSpan? queueWait = null, TimeProvider? time = null)
    {
        var audit = new AgentAuditLog(Path.Combine(f.Root, "audit-profile"));
        return Launcher(Config(c => c with
        {
            Workspaces = [new("App", workspaceDirectory ?? app, isolated)], WorktreeLimit = limit, QueueMax = queueMax, QueueWait = queueWait ?? TimeSpan.FromMinutes(10),
        }),
            agentWorktreeCheck: check ?? AgentLaunchWorktreeCheck.Check, time: time,
            agentWorktreeRefusalAudit: (request, principal, reason) => audit.Append(
                new("local", request.ToString("D"), principal, [], LaunchProtocol.Launch, "local", "refused", reason)));
    }

    JsonElement Audit() => JsonSerializer.Deserialize<JsonElement>(Assert.Single(File.ReadAllLines(
        Assert.Single(Directory.GetFiles(Path.Combine(f.Root, "audit-profile", AgentAuditLog.FolderName), "launches-*.jsonl"))).Skip(1)));

    LaunchRequest Request() => new()
    {
        Request = Guid.NewGuid().ToString("D"), Agent = "claude", Workspace = "App",
        Permissions = LaunchProtocol.Ask, Prompt = "fixture prompt",
    };

    void Repository(string? configuration = null)
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        Git(f.Root, "init", "-q", "-b", "main", app);
        File.WriteAllText(Path.Combine(app, "README.md"), "fixture\n");
        if (configuration is not null)
        {
            var path = configuration == ".claude" ? Path.Combine(app, ".claude", "settings.json") : Path.Combine(app, configuration);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}");
        }
        Commit();
    }

    void Commit()
    {
        Git(app, "add", ".");
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "fixture");
    }

    [Theory]
    [InlineData(".claude")]
    [InlineData(".mcp.json")]
    public async Task An_agent_launch_with_project_configuration_is_refused_and_only_its_new_tree_is_removed(string configuration)
    {
        Repository(configuration);
        var older = Worktrees.Create(app, Config());
        Assert.Null(older.Problem);
        var service = Service();

        var result = await service.LaunchAsync(Request(), Principal);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("project configuration", result.Reason);
        Assert.Empty(starter.Specs);
        Assert.True(Directory.Exists(older.Worktree));
        Assert.Equal([older.Worktree], Directory.GetDirectories(Path.Combine(f.Root, "wt")));
        Assert.True(File.Exists(Path.Combine(app, configuration)) || Directory.Exists(Path.Combine(app, configuration)));
        Assert.Equal(Principal, Audit().GetProperty("principal").GetString());
        Assert.Equal(result.Reason, Audit().GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_refused_request_is_not_checked_twice_and_does_not_fill_the_worktree_cap()
    {
        Repository(".mcp.json");
        var service = Service(limit: 1);
        var request = Request();
        var first = await service.LaunchAsync(request, Principal);

        Assert.Equal(LaunchOutcome.Refused, first.Outcome);
        Assert.Equal(first, await service.LaunchAsync(request, Principal));
        Assert.Empty(Directory.GetDirectories(Path.Combine(f.Root, "wt")));
        Assert.Equal(request.Request, Audit().GetProperty("request").GetString());
        File.Delete(Path.Combine(app, ".mcp.json"));
        Commit();

        var next = await service.LaunchAsync(Request(), Principal);

        Assert.Equal(LaunchOutcome.Started, next.Outcome);
        await Unlocked(Assert.Single(starter.Specs).WorkingDirectory);
    }

    [Theory]
    [InlineData("agent:test/parent", true, null)]
    [InlineData("person-device", false, ".mcp.json")]
    [InlineData("person-device", true, ".mcp.json")]
    public async Task A_clean_agent_tree_launches_and_person_launches_keep_their_existing_behavior(string peer, bool isolated, string? configuration)
    {
        Repository(configuration);

        var service = Service(isolated);
        var result = await service.LaunchAsync(Request(), peer);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal(peer.StartsWith("agent:", StringComparison.Ordinal),
            service.IsAgentLaunched(result.Session!, source.ProcessOf(result.Session!)));
        var directory = Assert.Single(starter.Specs).WorkingDirectory;
        if (isolated) { Assert.True(Worktrees.IsManaged(directory)); Assert.NotEqual(app, directory); }
        else { Assert.Equal(app, directory); }
        if (isolated) { await Unlocked(directory); }
    }

    Task Unlocked(string directory) => WaitAsync(() => Task.FromResult(
        !File.Exists(Path.Combine(Worktrees.AdminFolder(directory)!, "locked"))));

    // S3 row 3: a slot proof runs once, after the launch's tree is made (every awaited step) and before the process starts. A refusal,
    // a throw or evidence that lapsed by the start starts nothing and removes the new tree; a passing proof starts the launch. The
    // queue deadline wins: one that passes during the proof is queue-timeout. #7492: evidence whose window passed only through the
    // host's own waits (`unavailable`, at the look before the starter or the starter's last look) is proved again once, by a fresh
    // challenge; that answer decides, and a second lapse, a kill switch or a deadline is never proved again.
    [Theory]
    [InlineData("pass", null, null, 1)]
    [InlineData("caller-ended", null, "caller-ended", 1)]
    [InlineData("throw", null, "unavailable", 1)]
    [InlineData("lapsed", "pass", null, 2)]
    [InlineData("lapsed", "lapsed", "unavailable", 2)]
    [InlineData("lapsed", "caller-ended", "caller-ended", 2)]
    [InlineData("lapsed", "throw", "unavailable", 2)]
    [InlineData("lapsed", "starter-lapse", "unavailable", 2)]
    [InlineData("starter-lapse", "pass", null, 2)]
    [InlineData("lock-lapse", "pass", null, 2)]
    [InlineData("lock-lapse", "lapsed", "unavailable", 2)]
    [InlineData("starter-lapse", "lapsed", "unavailable", 2)]
    [InlineData("starter-lapse", "kill-switch", "kill-switch", 2)]
    [InlineData("starter-lapse", "deadline", "queue-timeout", 2)]
    [InlineData("late-kill", "pass", "kill-switch", 1)]
    [InlineData("deadline", "pass", "queue-timeout", 1)]
    [InlineData("late-deadline", "pass", "queue-timeout", 1)]
    public async Task A_slot_proof_runs_after_the_tree_is_made_is_proved_again_at_most_once_and_a_refusal_starts_nothing(string answer, string? second, string? refused, int proofs)
    {
        Repository();
        var service = Service();
        var request = Request();
        var calls = 0;
        var treesAtProof = -1;
        Assert.True(service.RequireSlotProof(Guid.Parse(request.Request!), _ =>
        {
            var shape = ++calls == 1 ? answer : second ?? "pass";
            var looks = 0;
            treesAtProof = Directory.GetDirectories(Path.Combine(f.Root, "wt")).Length;
            if (shape == "deadline") { clock.Advance(TimeSpan.FromMinutes(11)); }
            return shape == "throw" ? throw new InvalidOperationException("fixture")
                : Task.FromResult(new SlotProof(shape is "pass" or "lapsed" or "late-kill" or "late-deadline" or "deadline" or "starter-lapse" or "lock-lapse" ? null : shape, shape == "lapsed" ? () => "unavailable" : shape == "late-kill" ? () => "kill-switch"
                    : shape == "starter-lapse" ? () => ++looks <= 2 ? null : "unavailable" // fresh at both of the launcher's looks, lapsed at the starter's
                    : shape == "lock-lapse" ? () => ++looks == 1 ? null : "unavailable" // lapsed between the launcher's two looks
                    : shape == "late-deadline" ? () => { clock.Advance(TimeSpan.FromMinutes(11)); return "unavailable"; } : null));
        }));
        Assert.False(service.RequireSlotProof(Guid.Parse(request.Request!), _ => Task.FromResult(new SlotProof(null))));

        var result = await service.LaunchAsync(request, Principal);

        Assert.Equal((proofs, 1), (calls, treesAtProof));
        if (refused is null)
        {
            Assert.Equal(LaunchOutcome.Started, result.Outcome);
            await Unlocked(Assert.Single(starter.Specs).WorkingDirectory);
            return;
        }
        if (refused == "queue-timeout") { Assert.Equal((LaunchOutcome.Failed, "queue-timeout"), (result.Outcome, result.Code)); }
        else
        {
            Assert.Equal(new LaunchResult(LaunchOutcome.Refused, refused), result);
            Assert.Equal(refused, Audit().GetProperty("reason").GetString());
        }
        Assert.Empty(starter.Specs);
        await WaitAsync(() => Task.FromResult(Directory.GetDirectories(Path.Combine(f.Root, "wt")).Length == 0));
    }

    static readonly IReadOnlyList<string> TrustRows = ["Confirm folder trust", "Do you trust the files in this folder?", "❯ 1. Yes", "  3. No (Esc)"];

    LaunchRequest Copilot() => Request() with { Agent = "copilot" };

    // A first agent launch left asking whether to trust its folder; the next two then wait, one at the slot and one queued behind it.
    async Task<(LaunchService Service, Task<LaunchResult> Waiting, Task<LaunchResult> Queued)> HeldAsync(int queueMax = 32, TimeSpan? queueWait = null,
        Func<string?>? waitingDispatch = null, Func<string?>? queuedDispatch = null)
    {
        Repository();
        starter.Registers = false;
        screens.Rows = TrustRows;
        // The project configuration check lists Claude's files only; Copilot's trust question is the one under test.
        var service = Service(check: (_, _, _) => null, queueMax: queueMax, queueWait: queueWait);
        var first = await service.LaunchAsync(Copilot(), Principal);
        Assert.True(first.Outcome == LaunchOutcome.Unconfirmed, first.Reason);
        var (second, third) = (Copilot(), Copilot());
        Task<LaunchResult> Launch(LaunchRequest r, Func<string?>? dispatch) =>
            dispatch is null ? service.LaunchAsync(r, Principal) : service.LaunchAsync(r, Principal, dispatch);
        var waiting = Launch(second, waitingDispatch);
        await WaitForLogAsync($"launch {second.Request![..8]}: waiting to start");
        var queued = Launch(third, queuedDispatch);
        await WaitForLogAsync($"launch {third.Request![..8]}: queued at position 1");
        return (service, waiting, queued);
    }

    void AnswerTrust()
    {
        screens.Rows = CopilotReady;
        starter.Registers = true;
        starter.Register(starter.Specs[0]);
    }

    // #5551 S3: the time stands still here, so no deadline can pass: each settles on its next look, not at queue-timeout.
    // A grant revoked while its launch holds the turn behind a trust question is refused at once; the one behind still starts once it clears.
    [Fact]
    public async Task A_grant_revoked_while_waiting_behind_a_trust_question_is_refused_and_the_next_still_starts()
    {
        var revoked = false;
        var (service, waiting, queued) = await HeldAsync(waitingDispatch: () => revoked ? "grant-revoked" : null, queuedDispatch: () => null);
        var notStarted = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        service.RequestNotStarted += notStarted.Enqueue;
        revoked = true;
        Assert.Equal(new LaunchResult(LaunchOutcome.Refused, "grant-revoked"), await waiting.WaitAsync(Patience));
        Assert.Single(notStarted);
        Assert.Single(starter.Specs);
        Assert.False(queued.IsCompleted);

        AnswerTrust();
        Assert.Equal(LaunchOutcome.Started, (await queued.WaitAsync(Patience)).Outcome);
        Assert.Equal(2, starter.Specs.Count);
        foreach (var spec in starter.Specs) { await Unlocked(spec.WorkingDirectory); }
    }

    // #5551 S3: the launch kill switch turned off settles every queued agent launch, the one holding the turn and the one behind it.
    [Fact]
    public async Task The_kill_switch_turned_off_refuses_every_queued_agent_launch_with_nothing_started()
    {
        var off = false;
        string? Dispatch() => off ? "kill-switch" : null;
        var (service, waiting, queued) = await HeldAsync(waitingDispatch: Dispatch, queuedDispatch: Dispatch);
        var notStarted = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        service.RequestNotStarted += notStarted.Enqueue;
        off = true;
        var refused = new LaunchResult(LaunchOutcome.Refused, "kill-switch");
        Assert.Equal(refused, await waiting.WaitAsync(Patience));
        Assert.Equal(refused, await queued.WaitAsync(Patience));
        Assert.Equal(2, notStarted.Count);
        Assert.Single(starter.Specs);
    }

    // #5551 S3: a queued launch whose caller's credential is revoked (FleetGrantLaunch.Check's "policy") leaves the queue; the one ahead still starts.
    [Fact]
    public async Task A_queued_launch_whose_caller_credential_is_revoked_is_refused_and_leaves_the_queue()
    {
        var live = true;
        var (service, waiting, queued) = await HeldAsync(queueMax: 1, waitingDispatch: () => null, queuedDispatch: () => live ? null : "policy");
        live = false;
        Assert.Equal(new LaunchResult(LaunchOutcome.Refused, "policy"), await queued.WaitAsync(Patience));
        Assert.False(waiting.IsCompleted);
        // Its place is given up: with room for one, the next queues rather than being refused queue-full.
        var next = Copilot();
        var after = service.LaunchAsync(next, Principal);
        await WaitForLogAsync($"launch {next.Request![..8]}: queued at position 1");

        AnswerTrust();
        // Both start through real git worktree work that a loaded runner can take well past Patience over
        // (https://github.com/danswett/agent-bridge/issues/8032); the wait only bounds a failure.
        var gitPatience = TimeSpan.FromSeconds(90);
        Assert.Equal(LaunchOutcome.Started, (await waiting.WaitAsync(gitPatience)).Outcome);
        Assert.Equal(LaunchOutcome.Started, (await after.WaitAsync(gitPatience)).Outcome);
        Assert.Equal(3, starter.Specs.Count);
        foreach (var spec in starter.Specs) { await Unlocked(spec.WorkingDirectory); }
    }

    // Live workspaces: a checked launch is held to the workspace it was settled on. One made isolated, or moved to another folder,
    // between settling and dispatch, or while the launch prepares (its account check), is refused as "workspace" rather than started
    // in the folder or isolation it no longer has.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_checked_launch_whose_workspace_changes_after_it_was_settled_is_refused_workspace(bool moved, bool preparing)
    {
        Repository();
        IReadOnlyList<WorkspaceConfig> live = [new("App", app, false)];
        void Change() => live = [moved ? new("App", api, false) : new("App", app, true)];
        var service = Launcher(Config(c => c with { Workspaces = live }), currentWorkspaces: () => live,
            account: new ChangingAccount(() => { if (preparing) { Change(); } }));

        var result = await service.LaunchAsync(Copilot(), "person-device", () => { if (!preparing) { Change(); } return null; });

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Equal("workspace", result.Reason);
        Assert.Empty(starter.Specs);
    }

    sealed class ChangingAccount(Action change) : AgentBridge.Host.Delivery.ILaunchAccount
    {
        public Task<AgentBridge.Host.Delivery.LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken)
        { change(); return Task.FromResult(AgentBridge.Host.Delivery.LaunchAccount.Allowed("fake-account")); }
    }

    // #5551 S3: a dispatch check that throws just as the turn is granted refuses that launch as a no-start and hands the turn on.
    // A person's launch holds the slot and the agent launch ahead holds the turn; refused, it frees the turn.
    [Fact]
    public async Task A_dispatch_check_throwing_as_the_turn_is_granted_refuses_and_hands_the_turn_on()
    {
        Repository();
        screens.Rows = CopilotReady;
        var service = Service(check: (_, _, _) => null);
        var (held, gate) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var person = Task.Run(() => service.LaunchAsync(Copilot(), "person-device", () => { held.TrySetResult(); gate.Task.Wait(Patience); return "test-finished"; }));
        await held.Task.WaitAsync(Patience);
        var (ahead, mid, next) = (Copilot(), Copilot(), Copilot());
        var aheadOut = false;
        var first = service.LaunchAsync(ahead, Principal, () => aheadOut ? "ahead-refused" : null);
        await WaitForLogAsync($"launch {ahead.Request![..8]}: waiting to start");
        var armed = false;
        var (reached, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var queued = service.LaunchAsync(mid, Principal, () =>
        {
            if (!armed) { return null; }
            reached.TrySetResult();
            release.Task.Wait(Patience);
            throw new InvalidOperationException("unreadable authority");
        });
        await WaitForLogAsync($"launch {mid.Request![..8]}: queued at position 1");
        var after = service.LaunchAsync(next, Principal);
        await WaitForLogAsync($"launch {next.Request![..8]}: queued at position 2");
        var notStarted = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        service.RequestNotStarted += notStarted.Enqueue;
        armed = true;
        await reached.Task.WaitAsync(Patience);
        aheadOut = true;
        gate.TrySetResult();
        Assert.Equal("test-finished", (await person.WaitAsync(Patience)).Reason);
        // The one ahead is refused and gives up its turn, which goes to the launch whose check is mid-call.
        Assert.Equal("ahead-refused", (await first.WaitAsync(Patience)).Reason);
        release.TrySetResult();

        Assert.Equal(new LaunchResult(LaunchOutcome.Refused, "the machine couldn't start the session") { Code = "start-failed" }, await queued.WaitAsync(Patience));
        Assert.Equal(LaunchOutcome.Started, (await after.WaitAsync(Patience)).Outcome);
        Assert.Contains(Guid.Parse(mid.Request), notStarted);
        await Unlocked(Assert.Single(starter.Specs).WorkingDirectory);
    }

    // #5551 S3: an agent launch holding its turn while a person's launch has the start slot is still rechecked; revoked, it is refused
    // at once and its turn goes to the next, which starts once the person's launch is done.
    [Fact]
    public async Task A_grant_revoked_while_its_launch_waits_for_the_start_slot_is_refused_and_hands_the_turn_on()
    {
        Repository();
        screens.Rows = CopilotReady;
        var service = Service(check: (_, _, _) => null);
        var (held, gate) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var person = Task.Run(() => service.LaunchAsync(Copilot(), "person-device", () => { held.TrySetResult(); gate.Task.Wait(Patience * 3); return "test-finished"; }));
        await held.Task.WaitAsync(Patience);
        var (ahead, next) = (Copilot(), Copilot());
        var revoked = false;
        var first = service.LaunchAsync(ahead, Principal, () => revoked ? "grant-revoked" : null);
        await WaitForLogAsync($"launch {ahead.Request![..8]}: waiting to start: another launch is starting");
        var seen = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        var after = service.LaunchAsync(next, Principal, () => { seen.Enqueue(LaunchService.WaitingLook); return null; });
        await WaitForLogAsync($"launch {next.Request![..8]}: queued at position 1");
        var notStarted = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        service.RequestNotStarted += notStarted.Enqueue;
        revoked = true;

        Assert.Equal(new LaunchResult(LaunchOutcome.Refused, "grant-revoked"), await first.WaitAsync(Patience));
        Assert.Equal([Guid.Parse(ahead.Request)], notStarted);
        await WaitForLogAsync($"launch {next.Request![..8]}: waiting to start: another launch is starting");
        // It looks at least once while the slot is held before the person's launch lets it go.
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); seen.IsEmpty && waited.Elapsed < Patience;) { await Task.Delay(10); }
        Assert.False(person.IsCompleted);
        gate.TrySetResult();
        Assert.Equal("test-finished", (await person.WaitAsync(Patience)).Reason);
        Assert.Equal(LaunchOutcome.Started, (await after.WaitAsync(Patience)).Outcome);
        // Its looks while it waited are marked as looks; the check at the slot, which decides the start, is not.
        Assert.Contains(true, seen);
        Assert.False(seen.Last());
        Assert.False(LaunchService.WaitingLook);
        await Unlocked(Assert.Single(starter.Specs).WorkingDirectory);
    }

    // #5551: a trust question holds agent launches, in order, until it is answered; none is refused busy. A person's still is.
    [Fact]
    public async Task A_trust_question_holds_agent_launches_in_order_until_it_is_answered()
    {
        var (service, waiting, queued) = await HeldAsync();
        Assert.Equal(LaunchOutcome.Busy, (await service.LaunchAsync(Copilot(), "person-device")).Outcome);
        Assert.Single(starter.Specs);
        Assert.False(waiting.IsCompleted || queued.IsCompleted);

        screens.Rows = CopilotReady;
        starter.Registers = true;
        starter.Register(starter.Specs[0]);
        var (second, third) = (await waiting.WaitAsync(Patience), await queued.WaitAsync(Patience));
        Assert.Equal((LaunchOutcome.Started, LaunchOutcome.Started), (second.Outcome, third.Outcome));
        Assert.Equal([second.Session, third.Session], starter.Specs.Skip(1).Select(s => s.Arguments[s.Arguments.ToList().IndexOf("--session-id") + 1]));
        foreach (var spec in starter.Specs) { await Unlocked(spec.WorkingDirectory); }
    }

    // #5551: beyond the queue's bound a launch is refused queue-full; at the deadline, waiting and queued launches fail queue-timeout, with nothing started.
    // At 121 s the question has gone stale as well: a hold that clears only after the deadline still never starts it.
    [Theory]
    [InlineData(61)]
    [InlineData(121)]
    public async Task A_full_queue_refuses_queue_full_and_its_deadline_fails_queue_timeout_with_nothing_started(int seconds)
    {
        var (service, waiting, queued) = await HeldAsync(queueMax: 1, queueWait: TimeSpan.FromMinutes(1), waitingDispatch: () => null, queuedDispatch: () => null);
        var notStarted = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        service.RequestNotStarted += notStarted.Enqueue;
        Assert.Equal(new LaunchResult(LaunchOutcome.Refused, "queue-full") { Code = "queue-full" }, await service.LaunchAsync(Copilot(), Principal));

        clock.Advance(TimeSpan.FromSeconds(seconds));
        var timedOut = new LaunchResult(LaunchOutcome.Failed, "queue-timeout") { Code = "queue-timeout" };
        Assert.Equal(timedOut, await waiting.WaitAsync(Patience));
        Assert.Equal(timedOut, await queued.WaitAsync(Patience));
        Assert.Single(starter.Specs);
        // Each told as a proven no-start, which settles a role launch's live-cap reservation (FleetRoleLaunchAdapter).
        Assert.Equal(3, notStarted.Count);
    }

    // #5551: the start slot held past an agent launch's deadline (here by a person's launch) fails it queue-timeout, never a late start.
    [Fact]
    public async Task An_agent_launch_still_waiting_for_the_start_slot_at_its_deadline_fails_queue_timeout()
    {
        Repository();
        var service = Service(check: (_, _, _) => null, queueWait: TimeSpan.FromMinutes(1));
        var (reached, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var person = Task.Run(() => service.LaunchAsync(Copilot(), "person-device", () =>
        {
            reached.TrySetResult();
            release.Task.Wait(Patience);
            return "test-finished";
        }));
        await reached.Task.WaitAsync(Patience);
        var agent = Copilot();
        var waiting = service.LaunchAsync(agent, Principal);
        await WaitForLogAsync($"launch {agent.Request![..8]}: waiting to start");
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(new LaunchResult(LaunchOutcome.Failed, "queue-timeout") { Code = "queue-timeout" }, await waiting.WaitAsync(Patience));
        release.TrySetResult();
        Assert.Equal("test-finished", (await person.WaitAsync(Patience)).Reason);
        Assert.Empty(starter.Specs);
    }

    // The fixture's clock with its wall time set back by Skew, as a person or time sync may set the machine's; its timestamps keep going.
    sealed class Skewed(TimeProvider inner) : TimeProvider
    {
        public TimeSpan Skew;
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + Skew;
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => inner.CreateTimer(callback, state, dueTime, period);
    }

    // #5551: the wall clock set back an hour while a launch is queued does not lengthen its wait: it fails queue-timeout at its own minute.
    [Fact]
    public async Task A_clock_set_back_while_queued_does_not_extend_an_agent_launchs_deadline()
    {
        Repository();
        starter.Registers = false;
        screens.Rows = TrustRows;
        var skewed = new Skewed(clock);
        var service = Service(check: (_, _, _) => null, queueWait: TimeSpan.FromMinutes(1), time: skewed);
        Assert.Equal(LaunchOutcome.Unconfirmed, (await service.LaunchAsync(Copilot(), Principal)).Outcome);
        var (second, third) = (Copilot(), Copilot());
        var waiting = service.LaunchAsync(second, Principal);
        await WaitForLogAsync($"launch {second.Request![..8]}: waiting to start");
        clock.Advance(TimeSpan.FromSeconds(30));
        var queued = service.LaunchAsync(third, Principal);
        await WaitForLogAsync($"launch {third.Request![..8]}: queued at position 1");
        skewed.Skew = -TimeSpan.FromHours(1);
        // The second's minute ends and the third, 31 s into its own, takes the turn behind the same question.
        clock.Advance(TimeSpan.FromSeconds(31));
        var timedOut = new LaunchResult(LaunchOutcome.Failed, "queue-timeout") { Code = "queue-timeout" };
        Assert.Equal(timedOut, await waiting.WaitAsync(Patience));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(timedOut, await queued.WaitAsync(Patience));
        Assert.Single(starter.Specs);
    }

    [Fact]
    public async Task A_thrown_worktree_check_is_an_audited_refusal_and_removes_the_new_tree()
    {
        Repository();

        var result = await Service(check: (_, _, _) => throw new InvalidOperationException("private exception text"))
            .LaunchAsync(Request(), Principal);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("check could not be completed", result.Reason);
        Assert.Empty(starter.Specs);
        Assert.Empty(Directory.GetDirectories(Path.Combine(f.Root, "wt")));
        Assert.Equal(result.Reason, Audit().GetProperty("reason").GetString());
        Assert.DoesNotContain("private", Audit().GetRawText());
    }

    [Fact]
    public async Task An_agent_cannot_launch_without_creating_a_fresh_isolated_tree()
    {
        Repository();

        var result = await Service(isolated: false).LaunchAsync(Request(), Principal);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("fresh isolated worktree", result.Reason);
        Assert.Equal("workspace", result.Code);
        Assert.Empty(starter.Specs);
        Assert.False(Directory.Exists(Path.Combine(f.Root, "wt")));
        Assert.Equal("refused", Audit().GetProperty("outcome").GetString());
    }

    [Fact]
    public void Cleanup_cannot_remove_a_tree_created_for_another_launch_or_a_fabricated_result()
    {
        Repository();
        var request = Guid.NewGuid();
        var older = Worktrees.Create(app, Config(), launchRequest: request);
        Assert.Null(older.Problem);

        Assert.Contains("not created by this launch", Worktrees.DiscardCreated(older, Guid.NewGuid()));
        Assert.Contains("not created by this launch", Worktrees.DiscardCreated(older with { }, request));
        Assert.True(File.Exists(Path.Combine(older.Worktree!, "README.md")));
        Assert.True(Worktrees.IsManaged(older.Worktree!));
    }

    [Fact]
    public async Task A_refused_tree_that_gained_local_data_is_retained_without_deleting_that_data()
    {
        Repository();
        string? tree = null;

        var result = await Service(check: (_, created, _) =>
        {
            tree = created.Worktree!;
            File.WriteAllText(Path.Combine(tree, "local-data.txt"), "preserve");
            return "Fixture refusal.";
        }).LaunchAsync(Request(), Principal);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("retained", result.Reason);
        Assert.Empty(starter.Specs);
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(tree!, "local-data.txt")));
        Assert.Equal("refused", Audit().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task A_tree_created_without_the_approved_subdirectory_is_removed_and_the_launch_is_audited()
    {
        Repository();
        var workspace = Directory.CreateDirectory(Path.Combine(app, "uncommitted-subdirectory")).FullName;

        var result = await Service(workspaceDirectory: workspace).LaunchAsync(Request(), Principal);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("not created", result.Reason);
        Assert.Empty(starter.Specs);
        Assert.Empty(Directory.GetDirectories(Path.Combine(f.Root, "wt")));
        Assert.True(Directory.Exists(workspace));
        Assert.Equal(result.Reason, Audit().GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_checkout_hook_commit_is_retained_when_its_project_configuration_refuses_the_launch()
    {
        Repository();
        var hook = Path.Combine(app, ".git", "hooks", "post-checkout");
        Git(app, "config", "core.hooksPath", Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\nprintf '%s\\n' '{}' > .mcp.json\ngit add -- .mcp.json\ngit -c user.name=t -c user.email=t@example.com commit -qm hook\n");
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }

        var result = await Service().LaunchAsync(Request(), Principal);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("project configuration", result.Reason);
        Assert.Contains("retained", result.Reason);
        Assert.Empty(starter.Specs);
        var tree = Assert.Single(Directory.GetDirectories(Path.Combine(f.Root, "wt")));
        Assert.Equal("{}\n", File.ReadAllText(Path.Combine(tree, ".mcp.json")));
        Assert.Equal("refused", Audit().GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_root_substituted_during_creation_cannot_authorize_removal_of_an_older_same_base_tree(bool link)
    {
        Repository();
        var older = Worktrees.Create(app, Config());
        Assert.Null(older.Problem);
        var olderTree = Assert.IsType<string>(older.Worktree);
        var contents = File.ReadAllText(Path.Combine(olderTree, "README.md"));
        var marker = Path.Combine(Worktrees.AdminFolder(olderTree)!, Worktrees.Marker);
        File.WriteAllText(marker, "older tree marker");
        var swapped = Path.Combine(f.Root, "substituted-root.txt");
        var script = Path.Combine(f.Root, "substitute-root.ps1");
        File.WriteAllText(script, $$"""
            param([string]$Target)
            $ErrorActionPreference = 'Stop'
            $older = '{{olderTree.Replace("'", "''")}}'
            [System.IO.Directory]::Move($Target, "$Target-retained")
            if ({{(link ? "$true" : "$false")}}) {
                if ($IsWindows) { New-Item -ItemType Junction -Path $Target -Target $older | Out-Null }
                else { [System.IO.Directory]::CreateSymbolicLink($Target, $older) | Out-Null }
            } else { [System.IO.Directory]::Move($older, $Target) }
            [System.IO.File]::WriteAllText('{{swapped.Replace("'", "''")}}', $Target)
            """);
        var hook = Path.Combine(app, ".git", "hooks", "post-checkout");
        Git(app, "config", "core.hooksPath", Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, $"#!/bin/sh\nroot=\"$(pwd -P)\"\ncd ..\npwsh -NoProfile -NonInteractive -File '{script.Replace("'", "'\\''")}' \"$root\"\n");
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }

        var result = await Service(check: (_, _, _) => "Fixture creation-time refusal.").LaunchAsync(Request(), Principal);

        var target = File.ReadAllText(swapped);
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("retained", result.Reason);
        Assert.Empty(starter.Specs);
        Assert.Equal(contents, File.ReadAllText(Path.Combine(link ? olderTree : target, "README.md")));
        Assert.Equal("older tree marker", File.ReadAllText(marker));
        Assert.Equal("refused", Audit().GetProperty("outcome").GetString());
    }
}

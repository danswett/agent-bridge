using AgentBridge.Protocol;
using Xunit;

// Work a Copilot session started that outlives its own turn: background agents and shells.
// Event shapes follow real transcripts; every line here is invented.
public class BackgroundTests
{
    const string Id = "55555555-5555-4555-8555-555555555555";

    sealed class Session_ : IAsyncDisposable
    {
        public readonly Fixture F = new();
        public readonly string Events;
        public readonly AgentBridge.Host.Core.SessionSource Source;

        public Session_(long tailBytes = 4 * 1024 * 1024)
        {
            Events = F.CopilotSession(Id, 100);
            F.Processes.Run(AgentKind.Copilot, 100);
            Source = F.Source(tailBytes);
        }

        public async Task<Session> After(params string[] lines)
        {
            Fixture.Append(Events, lines);
            await Source.RefreshAsync();
            return Source.Get(Id)!;
        }

        public async ValueTask DisposeAsync()
        {
            await Source.DisposeAsync();
            F.Dispose();
        }
    }

    // The main agent starts a background task agent with the task tool and ends its turn.
    static string[] Delegate(string callId, string agentId, int s, string mode = "background") =>
    [
        Copilot.User("delegate it", s), Copilot.TurnStart(s + 1), Copilot.Assistant("", s + 2, tools: [callId]),
        Copilot.ToolStart(callId, "task", new { name = "helper", description = "Help out", mode }, s + 2),
        Copilot.SubagentStarted(callId, agentId, s + 2, mode), Copilot.ToolDone(callId, s + 3), Copilot.TurnEnd(s + 3), Copilot.TurnStart(s + 4),
        Copilot.User("the task prompt", s + 4, agentId), Copilot.TurnStart(s + 4, agentId),
        Copilot.Assistant("Started it in the background.", s + 5), Copilot.TurnEnd(s + 6),
    ];

    [Fact]
    public async Task A_background_agent_counts_from_its_start_until_its_own_turn_ends_without_asking_for_tools()
    {
        await using var s = new Session_();

        var started = await s.After(Delegate("t1", "a1", 1));
        Assert.Equal(SessionStatus.Idle, started.Status);
        Assert.Equal(Fixture.T0.AddSeconds(7), started.StatusSince);
        Assert.Equal(new Background { Agents = 1 }, started.Activity.Background);

        // A round of tools ends a turn of the agent's but not its work.
        var between = await s.After(Copilot.Assistant("", 10, tools: ["s1"], agentId: "a1"),
            Copilot.ToolStart("s1", "view", new { path = "/work" }, 10, "a1"), Copilot.ToolDone("s1", 11, agentId: "a1"), Copilot.TurnEnd(12, "a1"));
        Assert.Equal(new Background { Agents = 1 }, between.Activity.Background);

        var finished = await s.After(Copilot.TurnStart(13, "a1"), Copilot.Assistant("Here is what I found.", 14, agentId: "a1"), Copilot.TurnEnd(15, "a1"));
        Assert.Null(finished.Activity.Background);
        Assert.Equal(SessionStatus.Idle, finished.Status);
        Assert.Equal(Fixture.T0.AddSeconds(7), finished.StatusSince);
        // Visible, so it moves updatedAt, to when the agent stopped.
        Assert.Equal(Fixture.T0.AddSeconds(15), finished.UpdatedAt);

        var completed = await s.After(Copilot.SubagentCompleted("t1", "a1", 15), Copilot.AgentIdle("a1", 75));
        Assert.Null(completed.Activity.Background);
        Assert.Equal(Fixture.T0.AddSeconds(15), completed.UpdatedAt);
    }

    // Owner P0 (Dec 12): end-when-idle ended paired readers in the gap between their background sub-agent finishing and the
    // reader taking its result. Until the starter takes the notice, the session still waits on that agent, for a bounded time.
    [Fact]
    public async Task A_finished_background_agent_counts_until_its_notice_is_taken_or_the_owed_limit_passes()
    {
        await using var s = new Session_();
        // The fixture's clock reads T0 + 1 h and only moves forward: these events are stamped just before it.
        const int B = 3570;
        await s.After(Delegate("t1", "a1", B));

        var finished = await s.After(Copilot.TurnStart(B + 13, "a1"), Copilot.Assistant("Here is what I found.", B + 14, agentId: "a1"), Copilot.TurnEnd(B + 15, "a1"));
        Assert.Equal((SessionStatus.Idle, new Background { Agents = 1 }), (finished.Status, finished.Activity.Background));

        var taken = await s.After(Copilot.SubagentCompleted("t1", "a1", B + 15), Copilot.AgentIdle("a1", B + 16));
        Assert.Null(taken.Activity.Background);

        // A notice that never comes: counted only until the limit, then the session reads idle with nothing new written.
        await s.After(Copilot.User("one more thing", B + 20, "a1"), Copilot.TurnStart(B + 20, "a1"), Copilot.Assistant("Done again.", B + 21, agentId: "a1"), Copilot.TurnEnd(B + 22, "a1"));
        Assert.Equal(new Background { Agents = 1 }, (await s.After()).Activity.Background);
        s.F.Time.SetUtcNow(Fixture.T0.AddSeconds(B + 22) + Limits.BackgroundNoticeOwed - TimeSpan.FromMilliseconds(1));
        Assert.Equal(new Background { Agents = 1 }, (await s.After()).Activity.Background);
        s.F.Time.SetUtcNow(Fixture.T0.AddSeconds(B + 22) + Limits.BackgroundNoticeOwed);
        Assert.Null((await s.After()).Activity.Background);
    }

    [Fact]
    public async Task A_completion_written_again_at_shutdown_does_not_count_down_an_agent_still_working()
    {
        await using var s = new Session_();

        await s.After([.. Delegate("t1", "a1", 1), .. Delegate("t2", "a2", 20)]);
        var one = await s.After(Copilot.Assistant("Done.", 40, agentId: "a1"), Copilot.TurnEnd(41, "a1"), Copilot.SubagentCompleted("t1", "a1", 41));
        Assert.Equal(new Background { Agents = 1 }, one.Activity.Background);

        // Copilot writes subagent.completed again for every agent it still tracks as the
        // session shuts down; a count would have gone to zero here with a2 still running.
        var duplicate = await s.After(Copilot.SubagentCompleted("t1", "a1", 50));
        Assert.Equal(new Background { Agents = 1 }, duplicate.Activity.Background);

        var shutdown = await s.After(Copilot.SubagentCompleted("t2", "a2", 50), Copilot.Event("session.shutdown", new { shutdownType = "routine" }, 50));
        Assert.Null(shutdown.Activity.Background);
    }

    [Fact]
    public async Task A_background_agent_woken_by_a_message_counts_again_until_its_own_turn_ends_though_nothing_else_says_so()
    {
        await using var s = new Session_();

        await s.After(Delegate("t1", "a1", 1));
        var idle = await s.After(Copilot.Assistant("Report.", 10, agentId: "a1"), Copilot.TurnEnd(11, "a1"),
            Copilot.SubagentCompleted("t1", "a1", 11), Copilot.AgentIdle("a1", 12));
        Assert.Null(idle.Activity.Background);

        // write_agent: the message arrives stamped with the agent's id. Copilot writes no
        // second subagent.started or subagent.completed for this run, and its agent_idle
        // notification can come an hour and a half late or not at all.
        var woken = await s.After(Copilot.User("one more thing", 30, "a1"), Copilot.TurnStart(30, "a1"));
        Assert.Equal(new Background { Agents = 1 }, woken.Activity.Background);
        Assert.Equal(SessionStatus.Idle, woken.Status);

        var working = await s.After(Copilot.Assistant("", 31, tools: ["s2"], agentId: "a1"), Copilot.ToolStart("s2", "edit", new { path = "/x" }, 31, "a1"),
            Copilot.ToolDone("s2", 32, agentId: "a1"), Copilot.TurnEnd(33, "a1"));
        Assert.Equal(new Background { Agents = 1 }, working.Activity.Background);

        var done = await s.After(Copilot.TurnStart(34, "a1"), Copilot.Assistant("Did the one more thing.", 35, agentId: "a1"), Copilot.TurnEnd(36, "a1"));
        Assert.Null(done.Activity.Background);
    }

    [Fact]
    public async Task A_late_idle_notification_for_an_earlier_run_does_not_end_the_run_after_it()
    {
        await using var s = new Session_();

        await s.After([.. Delegate("t1", "a1", 1), Copilot.Assistant("Report.", 10, agentId: "a1"), Copilot.TurnEnd(11, "a1"), Copilot.SubagentCompleted("t1", "a1", 11)]);
        // Woken before the parent took the first run's notification: it then arrives in
        // the middle of the second run, which is waiting on a long tool.
        var woken = await s.After(Copilot.User("one more thing", 20, "a1"), Copilot.TurnStart(20, "a1"), Copilot.Assistant("", 21, tools: ["s1"], agentId: "a1"),
            Copilot.ToolStart("s1", "powershell", new { command = "dotnet test" }, 21, "a1"), Copilot.AgentIdle("a1", 25));
        Assert.Equal(new Background { Agents = 1 }, woken.Activity.Background);

        var done = await s.After(Copilot.ToolDone("s1", 90, agentId: "a1"), Copilot.TurnEnd(90, "a1"), Copilot.TurnStart(91, "a1"),
            Copilot.Assistant("Tests pass.", 92, agentId: "a1"), Copilot.TurnEnd(93, "a1"), Copilot.AgentIdle("a1", 95));
        Assert.Null(done.Activity.Background);

        // Each run's notification is spent once: a third run is not ended by the second's.
        var third = await s.After(Copilot.User("and another", 100, "a1"), Copilot.TurnStart(100, "a1"), Copilot.Assistant("", 101, tools: ["s2"], agentId: "a1"));
        Assert.Equal(new Background { Agents = 1 }, third.Activity.Background);
    }

    [Fact]
    public async Task An_agent_that_aborts_or_shuts_down_on_its_own_stops_without_ending_the_sessions_other_work()
    {
        await using var s = new Session_();

        var before = await s.After([.. Delegate("t1", "a1", 1), .. Delegate("t2", "a2", 20), Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 30)]);
        Assert.Equal(new Background { Agents = 2, Shells = 1 }, before.Activity.Background);

        var aborted = await s.After(Copilot.Event("abort", new { reason = "user initiated" }, 40, agentId: "a1"));
        Assert.Equal(new Background { Agents = 1, Shells = 1 }, aborted.Activity.Background);

        var shut = await s.After(Copilot.Event("session.shutdown", new { shutdownType = "routine" }, 41, agentId: "a2"));
        Assert.Equal(new Background { Shells = 1 }, shut.Activity.Background);
        Assert.Equal(SessionStatus.Idle, shut.Status);
    }

    [Fact]
    public void Tracking_stays_bounded_however_many_agents_and_shells_a_long_session_starts()
    {
        var work = new AgentBridge.Host.Core.Parsing.BackgroundWork();
        var at = Fixture.T0;
        for (var i = 0; i < 5000; i++)
        {
            at = at.AddSeconds(1);
            work.KnowMode($"sync-call-{i}", $"sync-{i}", background: false);
            work.AgentStarted($"call-{i}", $"agent-{i}", at);
            work.AgentTurnEnded($"agent-{i}", at);
            work.ShellStarted($"shell-{i}", at);
        }

        Assert.True(work.Tracked <= 3 * 256, $"{work.Tracked} ids held");
        Assert.Equal((0, 256), work.Running(null));
    }

    [Fact]
    public async Task An_agent_idle_notification_alone_also_ends_a_run()
    {
        await using var s = new Session_();

        var started = await s.After(Delegate("t1", "a1", 1));
        Assert.Equal(new Background { Agents = 1 }, started.Activity.Background);
        var idle = await s.After(Copilot.AgentIdle("a1", 20));

        Assert.Null(idle.Activity.Background);
    }

    [Fact]
    public async Task A_sync_agent_is_the_sessions_own_work_and_never_background()
    {
        await using var s = new Session_();

        var s1 = await s.After([.. Delegate("t0", "a0", 1), Copilot.User("go", 11), Copilot.TurnStart(12), Copilot.ToolStart("t1", "task", new { mode = "sync" }, 13),
            Copilot.SubagentStarted("t1", "a1", 13, mode: "sync"), Copilot.User("prompt", 14, "a1"), Copilot.TurnStart(14, "a1")]);

        Assert.Equal(SessionStatus.Working, s1.Status);
        Assert.Equal(new Background { Agents = 1 }, s1.Activity.Background);
    }

    [Fact]
    public async Task An_agent_whose_start_is_before_the_parsed_window_is_still_known_by_its_mode()
    {
        await using var s = new Session_(tailBytes: 4096);
        var filler = Enumerable.Range(0, 8).Select(i => Copilot.Assistant(new string('x', 1000), 10 + i)).ToArray();

        var s1 = await s.After([
            .. Delegate("t1", "a1", 1), Copilot.ToolStart("t2", "task", new { mode = "sync" }, 8), Copilot.SubagentStarted("t2", "a2", 8, mode: "sync"),
            .. filler,
            Copilot.TurnStart(30, "a1"), Copilot.Assistant("", 30, tools: ["s1"], agentId: "a1"),
            Copilot.TurnStart(31, "a2"), Copilot.Assistant("", 31, tools: ["s2"], agentId: "a2"),
        ]);

        Assert.Equal(new Background { Agents = 1 }, s1.Activity.Background);
    }

    [Fact]
    public async Task A_turn_that_reads_an_idle_agent_and_then_replies_with_nothing_to_run_leaves_the_session_idle()
    {
        await using var s = new Session_();
        await s.After([.. Delegate("t1", "a1", 1), Copilot.Assistant("Report.", 10, agentId: "a1"), Copilot.TurnEnd(11, "a1")]);

        var idle = await s.After(Copilot.TurnStart(20), Copilot.AgentIdle("a1", 20), Copilot.Assistant("", 20, tools: ["r1"]),
            Copilot.ToolStart("r1", "read_agent", new { agent_id = "a1" }, 20), Copilot.ToolDone("r1", 20),
            Copilot.Assistant("The helper is done.", 25), Copilot.TurnEnd(25));

        Assert.Equal(SessionStatus.Idle, idle.Status);
        Assert.Equal(Fixture.T0.AddSeconds(25), idle.StatusSince);
    }

    [Fact]
    public async Task Background_shells_count_from_their_start_until_they_complete_are_stopped_or_are_notified()
    {
        await using var s = new Session_();

        var s1 = await s.After(Copilot.User("run things", 1), Copilot.TurnStart(2),
            Copilot.ToolResult("c1", "<command started in background with shellId: build>", 3),
            Copilot.ToolResult("c2", "Building...\n<command with shellId: 7 is still running after 30 seconds. The command is still running. You will be automatically notified when it completes.>", 4),
            Copilot.ToolResult("c3", "<command with shellId: watch moved to background by the user. You will be automatically notified when it completes.>", 5),
            Copilot.Assistant("All three are running.", 6), Copilot.TurnEnd(7));
        Assert.Equal(SessionStatus.Idle, s1.Status);
        Assert.Equal(new Background { Shells = 3 }, s1.Activity.Background);

        var s2 = await s.After(Copilot.ShellCompleted("build", 20));
        Assert.Equal(new Background { Shells = 2 }, s2.Activity.Background);
        Assert.Equal(Fixture.T0.AddSeconds(20), s2.UpdatedAt);

        var s3 = await s.After(Copilot.ToolResult("c4", "<command with id: watch stopped>", 21));
        Assert.Equal(new Background { Shells = 1 }, s3.Activity.Background);

        var s4 = await s.After(Copilot.ToolResult("c5", "Built.\n<shellId: 7 completed with exit code 0>", 22));
        Assert.Null(s4.Activity.Background);
    }

    [Fact]
    public async Task Markers_quoted_in_output_a_subagents_shells_and_detached_services_are_not_counted()
    {
        await using var s = new Session_();
        await s.After(Copilot.ToolResult("c0", "<command started in background with shellId: real>", 1));

        var s1 = await s.After(
            // A command printing a transcript back: markers inside its output are text.
            Copilot.ToolResult("c1", "line one\n<command started in background with shellId: quoted>\n<shellId: real completed with exit code 0>\nlast line", 2),
            Copilot.ToolResult("c2", "<command started in background with shellId: sub>", 3, agentId: "a9"),
            Copilot.ToolResult("c3", "<command started in detached background with shellId: server>", 4));

        Assert.Equal(new Background { Shells = 1 }, s1.Activity.Background);
    }

    [Fact]
    public async Task Work_started_by_a_CLI_process_that_has_since_been_replaced_no_longer_counts()
    {
        await using var s = new Session_();

        var before = await s.After([.. Delegate("t1", "a1", 1), Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 8)]);
        Assert.Equal(new Background { Agents = 1, Shells = 1 }, before.Activity.Background);

        // The CLI exits without writing anything and a new one resumes the session. Nothing
        // the old one started can ever report back.
        s.F.Processes.Exit(AgentKind.Copilot, 100);
        s.F.Processes.Run(AgentKind.Copilot, 200, startedAt: Fixture.T0.AddSeconds(60));
        s.F.CopilotSession(Id, 200, lockWrite: Fixture.T0.AddSeconds(61));
        var after = await s.After(Copilot.Event("session.resume", new { resumeTime = Copilot.At(61) }, 61));
        Assert.Equal(200, after.ProcessId);
        Assert.Null(after.Activity.Background);

        var mine = await s.After(Copilot.ToolResult("c2", "<command started in background with shellId: ci>", 70));
        Assert.Equal(new Background { Shells = 1 }, mine.Activity.Background);
    }

    [Fact]
    public async Task A_shell_that_never_reported_back_stops_counting_once_it_is_older_than_the_stale_limit_with_no_new_events()
    {
        await using var s = new Session_();
        var started = await s.After(Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 8));
        Assert.Equal(new Background { Shells = 1 }, started.Activity.Background);

        // Both clocks count from the host first seeing the mark, so the limit passes only after a full limit watched.
        s.F.Time.Advance(Limits.BackgroundShellStale - TimeSpan.FromMinutes(10));
        await s.Source.RefreshAsync();
        Assert.Equal(new Background { Shells = 1 }, s.Source.Get(Id)!.Activity.Background);

        // Only the clock moved: nothing was written to the transcript.
        s.F.Time.Advance(TimeSpan.FromMinutes(20));
        await s.Source.RefreshAsync();
        Assert.Null(s.Source.Get(Id)!.Activity.Background);
    }

    [Fact]
    public async Task A_shell_announced_again_counts_from_its_latest_mark_so_a_live_long_command_stays_counted()
    {
        await using var s = new Session_();
        await s.After(Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 8));

        // The command keeps saying it is still running, every three hours: eight hours in all, twice the limit,
        // and never more than three hours since its latest mark.
        foreach (var hours in new[] { 3, 6, 7 })
        {
            await s.After(Copilot.ToolResult("c" + hours, "<command with shellId: ci is still running after 30 seconds. The command is still running. You will be automatically notified when it completes.>", hours * 3600));
        }
        s.F.Time.Advance(TimeSpan.FromHours(7)); // the fixture's clock started at hour 1: now is hour 8
        await s.Source.RefreshAsync();
        Assert.Equal(new Background { Shells = 1 }, s.Source.Get(Id)!.Activity.Background);

        // Silent from then on, it goes the same way once its latest mark is the limit old.
        s.F.Time.Advance(Limits.BackgroundShellStale);
        await s.Source.RefreshAsync();
        Assert.Null(s.Source.Get(Id)!.Activity.Background);
    }

    [Fact]
    public async Task The_limit_is_exact_a_shell_counts_up_to_the_limit_less_a_millisecond_and_not_at_the_limit()
    {
        await using var s = new Session_();
        // The mark's own time is the fixture clock's start, so both clocks count the same age from zero.
        await s.After(Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 3600));

        s.F.Time.Advance(Limits.BackgroundShellStale - TimeSpan.FromMilliseconds(1));
        await s.Source.RefreshAsync();
        Assert.Equal(new Background { Shells = 1 }, s.Source.Get(Id)!.Activity.Background);

        s.F.Time.Advance(TimeSpan.FromMilliseconds(1));
        await s.Source.RefreshAsync();
        Assert.Null(s.Source.Get(Id)!.Activity.Background);
    }

    [Fact]
    public async Task A_Claude_run_in_background_command_is_never_refreshed_so_it_ages_out_while_an_agent_End_still_sees_it()
    {
        const string ClaudeId = "c1a0de00-0000-4000-8000-000000000031";
        using var f = new Fixture();
        var transcript = f.ClaudeTranscript(ClaudeId);
        f.ClaudeRegistration(ClaudeId, 900, transcript);
        f.Processes.Run(AgentKind.Claude, 900);
        var started = System.Text.Json.Nodes.JsonNode.Parse(Claude.ToolResult("bash1", 3))!.AsObject();
        started["toolUseResult"] = new System.Text.Json.Nodes.JsonObject { ["backgroundTaskId"] = "bg1" };
        Fixture.Append(transcript, Claude.User("go", 1),
            Claude.Assistant(2, "tool_use", Claude.ToolUse("bash1", "Bash", new System.Text.Json.Nodes.JsonObject { ["command"] = "sleep 99999", ["run_in_background"] = true })),
            started.ToJsonString());
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.Equal(new Background { Shells = 1 }, source.Get(ClaudeId)!.Activity.Background);

        // Claude writes no "still running" mark: nothing refreshes it, so after the limit it is no longer shown...
        f.Time.Advance(Limits.BackgroundShellStale + TimeSpan.FromMinutes(1));
        await source.RefreshAsync();
        var aged = source.Get(ClaudeId)!;
        Assert.Null(aged.Activity.Background);
        // ...but an agent's End still sees it.
        Assert.Equal(new Background { Shells = 1 }, aged.BackgroundUnaged);
    }

    // Claude's TaskStop kills a background command and writes no task-notification for it, so only its result says it is gone (#1396: finished
    // sessions read SHELL on Home Assistant for hours). A stop counts only when it succeeded: a task_type of local_bash, a task_id, a result.
    static string TaskStopResult(string toolId, int s, string? taskId, string taskType = "local_bash", bool error = false, bool withResult = true)
    {
        var result = System.Text.Json.Nodes.JsonNode.Parse(Claude.ToolResult(toolId, s, error))!.AsObject();
        if (withResult)
        {
            result["toolUseResult"] = new System.Text.Json.Nodes.JsonObject
            { ["message"] = "Successfully stopped task", ["task_id"] = taskId, ["task_type"] = taskType, ["command"] = "sleep 99999" };
        }
        return result.ToJsonString();
    }

    static string BackgroundStart(string toolId, int s, string shell)
    {
        var started = System.Text.Json.Nodes.JsonNode.Parse(Claude.ToolResult(toolId, s))!.AsObject();
        started["toolUseResult"] = new System.Text.Json.Nodes.JsonObject { ["backgroundTaskId"] = shell };
        return started.ToJsonString();
    }

    static string BackgroundCall(string toolId, int s) =>
        Claude.Assistant(s, "tool_use", Claude.ToolUse(toolId, "Bash", new System.Text.Json.Nodes.JsonObject { ["command"] = "sleep 99999", ["run_in_background"] = true }));

    async Task<(Fixture F, AgentBridge.Host.Core.SessionSource Source, string Transcript)> ClaudeWithShells(string id, params string[] shells)
    {
        var f = new Fixture();
        var transcript = f.ClaudeTranscript(id);
        f.ClaudeRegistration(id, 900, transcript);
        f.Processes.Run(AgentKind.Claude, 900);
        Fixture.Append(transcript, Claude.User("go", 1));
        var n = 2;
        foreach (var shell in shells) { Fixture.Append(transcript, BackgroundCall("b" + shell, n++), BackgroundStart("b" + shell, n++, shell)); }
        var source = f.Source();
        await source.RefreshAsync();
        return (f, source, transcript);
    }

    [Fact]
    public async Task A_successful_TaskStop_of_a_Claude_background_command_ends_it_so_the_session_is_no_longer_waiting_on_it()
    {
        const string ClaudeId = "c1a0de00-0000-4000-8000-000000000041";
        var (f, source, transcript) = await ClaudeWithShells(ClaudeId, "bg1");
        using var _ = f;
        await using var __ = source;
        Assert.Equal(new Background { Shells = 1 }, source.Get(ClaudeId)!.Activity.Background);

        Fixture.Append(transcript, TaskStopResult("stop1", 10, "bg1"));
        await source.RefreshAsync();

        var s = source.Get(ClaudeId)!;
        Assert.Null(s.Activity.Background);
        Assert.Null(s.BackgroundUnaged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_TaskStop_fixture_ends_a_shell_on_initial_and_incremental_reads(bool incremental)
    {
        const string ClaudeId = "c1a0de00-0000-4000-8000-000000000044";
        using var f = new Fixture();
        var transcript = f.ClaudeTranscript(ClaudeId);
        f.ClaudeRegistration(ClaudeId, 900, transcript);
        f.Processes.Run(AgentKind.Claude, 900);
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "claude", "taskstop-local-bash.jsonl"));
        await using var source = f.Source();
        if (incremental)
        {
            Fixture.Append(transcript, lines[..3]);
            await source.RefreshAsync();
            Assert.Equal(new Background { Shells = 1 }, source.Get(ClaudeId)!.Activity.Background);
        }
        Fixture.Append(transcript, incremental ? lines[3..] : lines);
        await source.RefreshAsync();

        var session = source.Get(ClaudeId)!;
        Assert.Equal(SessionStatus.Idle, session.Status);
        Assert.Null(session.Activity.Background);
        Assert.Null(session.BackgroundUnaged);
    }

    [Theory]
    [InlineData("unknown", "local_bash", false, true)]
    [InlineData("bg1", "local_agent", false, true)]
    [InlineData("bg1", "", false, true)]
    [InlineData("bg1", "local_bash", true, false)]
    [InlineData("bg1", "local_bash", true, true)]
    [InlineData("", "local_bash", false, true)]
    [InlineData(null, "local_bash", false, true)]
    public async Task A_stop_that_is_not_a_successful_local_bash_stop_of_a_known_command_changes_nothing(string? taskId, string taskType, bool error, bool withResult)
    {
        const string ClaudeId = "c1a0de00-0000-4000-8000-000000000042";
        var (f, source, transcript) = await ClaudeWithShells(ClaudeId, "bg1");
        using var _ = f;
        await using var __ = source;

        Fixture.Append(transcript, TaskStopResult("stop1", 10, taskId, taskType, error, withResult));
        await source.RefreshAsync();

        Assert.Equal(new Background { Shells = 1 }, source.Get(ClaudeId)!.Activity.Background);
    }

    [Fact]
    public async Task Stopping_one_command_twice_ends_only_that_command_and_leaves_the_others_counted()
    {
        const string ClaudeId = "c1a0de00-0000-4000-8000-000000000043";
        var (f, source, transcript) = await ClaudeWithShells(ClaudeId, "bg1", "bg2");
        using var _ = f;
        await using var __ = source;
        Assert.Equal(new Background { Shells = 2 }, source.Get(ClaudeId)!.Activity.Background);

        Fixture.Append(transcript, TaskStopResult("stop1", 20, "bg1"), TaskStopResult("stop2", 21, "bg1"));
        await source.RefreshAsync();

        Assert.Equal(new Background { Shells = 1 }, source.Get(ClaudeId)!.Activity.Background);
    }

    [Fact]
    public async Task A_stale_shell_leaves_the_shown_background_but_the_unaged_count_keeps_it_for_an_agent_End()
    {
        await using var s = new Session_();
        var fresh = await s.After(Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 8));
        Assert.Null(fresh.BackgroundUnaged); // nothing aged out: the one count is the shown one

        s.F.Time.Advance(Limits.BackgroundShellStale + TimeSpan.FromMinutes(1));
        await s.Source.RefreshAsync();
        var stale = s.Source.Get(Id)!;
        Assert.Null(stale.Activity.Background);
        Assert.Equal(new Background { Shells = 1 }, stale.BackgroundUnaged);
        Assert.DoesNotContain("BackgroundUnaged", System.Text.Json.JsonSerializer.Serialize(stale, ProtocolJson.Options));
    }

    [Fact]
    public async Task The_last_aged_out_shell_completing_clears_the_unaged_count_in_the_snapshot_the_stuck_turn_timer_reads()
    {
        await using var s = new Session_();
        await s.After(Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 8));
        s.F.Time.Advance(Limits.BackgroundShellStale + TimeSpan.FromMinutes(1));
        await s.Source.RefreshAsync();
        var before = Assert.Single(s.Source.Snapshot());
        Assert.Equal(new Background { Shells = 1 }, before.BackgroundUnaged);

        // Nothing shown moves when an already-hidden shell ends; the host-only count must still (#8174 review).
        Fixture.Append(s.Events, Copilot.ShellCompleted("ci", (int)(Limits.BackgroundShellStale + TimeSpan.FromMinutes(1)).TotalSeconds + 1));
        await s.Source.RefreshAsync();
        Assert.Null(s.Source.GetUnbudgeted(Id)!.BackgroundUnaged);
        var after = Assert.Single(s.Source.Snapshot());
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before, ProtocolJson.Options), System.Text.Json.JsonSerializer.Serialize(after, ProtocolJson.Options));
        Assert.Null(after.BackgroundUnaged);
        Assert.Null(s.Source.Get(Id)!.BackgroundUnaged);
    }

    [Fact]
    public async Task A_clock_step_alone_never_makes_a_running_shell_stale_it_fails_toward_counted()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        var clock = new SteppableClock(Fixture.T0.AddHours(1));
        await using var source = new AgentBridge.Host.Core.SessionSource(f.Options(), f.Processes, clock);
        Fixture.Append(events, Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 8));
        await source.RefreshAsync();
        Assert.Equal(new Background { Shells = 1 }, source.Get(Id)!.Activity.Background);

        // The wall clock jumps ten hours (a resumed VM, a time sync); the host's own monotonic clock does not.
        clock.Step(TimeSpan.FromHours(10));
        await source.RefreshAsync();
        Assert.Equal(new Background { Shells = 1 }, source.Get(Id)!.Activity.Background);

        // Only when the host has itself watched the limit pass, with no new mark, does it stop counting.
        clock.Advance(Limits.BackgroundShellStale + TimeSpan.FromMinutes(1));
        await source.RefreshAsync();
        Assert.Null(source.Get(Id)!.Activity.Background);
    }

    [Fact]
    public async Task A_shell_dropped_for_age_counts_again_when_the_wall_clock_steps_back_with_no_new_events()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        var clock = new SteppableClock(Fixture.T0.AddHours(1));
        await using var source = new AgentBridge.Host.Core.SessionSource(f.Options(), f.Processes, clock);
        Fixture.Append(events, Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 8));
        await source.RefreshAsync();

        clock.Advance(Limits.BackgroundShellStale + TimeSpan.FromMinutes(1));
        await source.RefreshAsync();
        Assert.Null(source.Get(Id)!.Activity.Background); // dropped: nothing shown counts it now

        // The wall clock is corrected backwards: the mark is young again by it, and the shell counts, rebuilt without any event.
        clock.Step(TimeSpan.FromHours(-3));
        await source.RefreshAsync();
        Assert.Equal(new Background { Shells = 1 }, source.Get(Id)!.Activity.Background);
        Assert.Null(source.Get(Id)!.BackgroundUnaged);
    }

    // A wall clock and a monotonic one kept apart: time passing moves both (Advance), a clock step moves only the wall clock (Step).
    sealed class SteppableClock(DateTimeOffset start) : TimeProvider
    {
        DateTimeOffset _wall = start;
        long _ticks;
        public override DateTimeOffset GetUtcNow() => _wall;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan by) { _wall += by; _ticks += by.Ticks; }
        public void Step(TimeSpan by) => _wall += by;
    }

    [Fact]
    public async Task A_stale_shell_leaves_a_working_agent_and_a_fresh_shell_counted()
    {
        await using var s = new Session_();
        await s.After([.. Delegate("t1", "a1", 1), Copilot.ToolResult("c1", "<command started in background with shellId: old>", 8)]);
        await s.After(Copilot.ToolResult("c2", "<command started in background with shellId: fresh>", 7000));

        s.F.Time.Advance(Limits.BackgroundShellStale);
        await s.Source.RefreshAsync();

        Assert.Equal(new Background { Agents = 1, Shells = 1 }, s.Source.Get(Id)!.Activity.Background);
    }

    [Fact]
    public async Task A_host_that_starts_after_the_CLI_was_replaced_does_not_count_the_old_CLIs_work()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 200, lockWrite: Fixture.T0.AddSeconds(61));
        Fixture.Append(events, [.. Delegate("t1", "a1", 1), Copilot.ToolResult("c1", "<command started in background with shellId: ci>", 8),
            Copilot.Event("session.resume", new { resumeTime = Copilot.At(61) }, 61), Copilot.ToolResult("c2", "<command started in background with shellId: mine>", 70)]);
        f.Processes.Run(AgentKind.Copilot, 200, startedAt: Fixture.T0.AddSeconds(60));
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal(new Background { Shells = 1 }, source.Get(Id)!.Activity.Background);
    }

    // #4571: a host's own clock decides when a shell is old, and that clock started again with the host, so an update
    // restart made every old shell that never reported back count for another full limit (ghost "shell" sessions).
    const string Started = "<command started in background with shellId: ci>";
    const string StillRunning = "<command with shellId: ci is still running after 30 seconds. The command is still running. You will be automatically notified when it completes.>";
    static string StatePath(Fixture f) => Path.Combine(f.Root, "profile", "sessions-listed.json");

    [Fact]
    public async Task A_shell_that_aged_out_stays_aged_after_a_host_restart_instead_of_counting_for_another_limit()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using (var before = f.Source(stateFile: StatePath(f)))
        {
            Fixture.Append(events, [Copilot.ToolResult("c1", Started, 8)]);
            await before.RefreshAsync();
            Assert.Equal(new Background { Shells = 1 }, before.Get(Id)!.Activity.Background);
            f.Time.Advance(Limits.BackgroundShellStale + TimeSpan.FromMinutes(10));
            await before.RefreshAsync();
            Assert.Null(before.Get(Id)!.Activity.Background);
        }

        // The host restarts: a new source with no memory, the same transcript, process and clock.
        await using var after = f.Source(stateFile: StatePath(f));
        await after.RefreshAsync();

        Assert.Null(after.Get(Id)!.Activity.Background);
        Assert.Equal(SessionStatus.Idle, after.Get(Id)!.Status);
    }

    [Fact]
    public async Task A_shell_not_yet_aged_before_a_restart_still_counts_until_the_new_host_has_watched_the_limit_itself()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using (var before = f.Source(stateFile: StatePath(f)))
        {
            Fixture.Append(events, [Copilot.ToolResult("c1", Started, 8)]);
            await before.RefreshAsync();
            f.Time.Advance(Limits.BackgroundShellStale - TimeSpan.FromMinutes(10));
            await before.RefreshAsync();
            Assert.Equal(new Background { Shells = 1 }, before.Get(Id)!.Activity.Background);
        }

        await using var after = f.Source(stateFile: StatePath(f));
        await after.RefreshAsync();
        Assert.Equal(new Background { Shells = 1 }, after.Get(Id)!.Activity.Background);

        // The wall clock says the limit has passed, but this host has watched only twenty minutes of it: still counted, as before.
        f.Time.Advance(TimeSpan.FromMinutes(20));
        await after.RefreshAsync();
        Assert.Equal(new Background { Shells = 1 }, after.Get(Id)!.Activity.Background);
    }

    [Fact]
    public async Task A_shell_that_aged_out_counts_again_after_a_restart_when_its_command_says_it_is_still_running()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using (var before = f.Source(stateFile: StatePath(f)))
        {
            Fixture.Append(events, [Copilot.ToolResult("c1", Started, 8)]);
            await before.RefreshAsync();
            f.Time.Advance(Limits.BackgroundShellStale + TimeSpan.FromMinutes(10));
            await before.RefreshAsync();
            Assert.Null(before.Get(Id)!.Activity.Background);
        }

        // Now is hour 5 and ten minutes of the fixture's clock (it started at hour 1).
        Fixture.Append(events, [Copilot.ToolResult("c2", StillRunning, 5 * 3600 + 590)]);
        await using var after = f.Source(stateFile: StatePath(f));
        await after.RefreshAsync();

        Assert.Equal(new Background { Shells = 1 }, after.Get(Id)!.Activity.Background);
    }

    [Fact]
    public async Task A_state_file_with_a_malformed_aged_shell_list_is_ignored_and_the_shell_counts_as_before()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        Fixture.Append(events, [Copilot.ToolResult("c1", Started, 8)]);
        f.Time.Advance(Limits.BackgroundShellStale + TimeSpan.FromMinutes(10));
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath(f))!);
        File.WriteAllText(StatePath(f), "{\"sessions\":[{\"id\":\"" + Id + "\",\"agent\":\"copilot\",\"agedShells\":\"nope\"},{\"id\":\"" + Id + "x\",\"agent\":\"copilot\",\"agedShells\":[{\"shell\":7,\"mark\":\"not a time\"}]}]}");
        await using var source = f.Source(stateFile: StatePath(f));

        await source.RefreshAsync();

        Assert.Equal(new Background { Shells = 1 }, source.Get(Id)!.Activity.Background);
    }
}

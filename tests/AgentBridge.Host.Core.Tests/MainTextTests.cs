using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Host.Core.Transcripts;
using Xunit;

public class MainTextTests
{
    static TranscriptParser Parser(string provider, SessionState state, Fixture f) => provider switch
    {
        "Copilot" => new CopilotParser(state, f.Time),
        "Claude" => new ClaudeParser(state, f.Time),
        _ => new CodexParser(state, f.Time),
    };

    static string Reply(string provider, string id, string text) => provider switch
    {
        "Copilot" => Copilot.Assistant(text, 2),
        "Claude" => Claude.AssistantMessage(id, 2, "end_turn", Claude.Text(text)),
        _ => Codex.Event(new { type = "item_completed", turn_id = "turn", item = new { type = "AgentMessage", id, content = new[] { new { type = "Text", text } } } }, 2),
    };

    static string Prompt(string provider) => provider switch
    {
        "Copilot" => Copilot.User("Question", 1),
        "Claude" => Claude.User("Question", 1),
        _ => Codex.Event(new { type = "user_message", message = "Question", turn_id = "turn" }, 1),
    };

    [Theory]
    [InlineData("Copilot")]
    [InlineData("Claude")]
    [InlineData("Codex")]
    public void Publications_are_record_occurrences_not_display_counts_text_time_or_native_ids(string provider)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "transcript.jsonl");
        var state = new SessionState();
        var parser = Parser(provider, state, f);
        var publications = new List<MainTextPublication>();
        parser.MainTextPublished += publications.Add;
        var tail = new TranscriptTail(path, f.Options());
        Fixture.Append(path, Prompt(provider), Reply(provider, "a", "Same"));
        tail.Read(parser);
        var prompts = state.Prompts;
        var turn = state.ResponseTurn;
        Fixture.Append(path, Reply(provider, "a", "changed"), Reply(provider, "b", "Same"), Reply(provider, "a", "Same"));
        tail.Read(parser);

        Assert.Equal(4, publications.Count);
        Assert.Equal("Same", publications[0].Text);
        Assert.Equal(provider == "Claude" ? "Same\n\nchanged" : "changed", publications[1].Text);
        Assert.Equal(["Same", "Same"], publications.Skip(2).Select(p => p.Text));
        Assert.Equal(prompts, state.Prompts);
        Assert.Equal(turn, state.ResponseTurn);
        Assert.Equal(4, publications.Select(p => p.Record!.Start).Distinct().Count());
        Assert.All(publications.Skip(1), p => Assert.Equal(TranscriptReadKind.Append, p.Record!.Kind));
        Assert.Same(publications[^1], state.MainText);
    }

    [Theory]
    [InlineData("Copilot")]
    [InlineData("Claude")]
    [InlineData("Codex")]
    public void Non_main_text_and_status_echoes_do_not_publish(string provider)
    {
        using var f = new Fixture();
        var state = new SessionState();
        var parser = Parser(provider, state, f);
        var publications = new List<MainTextPublication>();
        parser.MainTextPublished += publications.Add;
        void Parse(string line) => parser.Parse(Encoding.UTF8.GetBytes(line));
        Parse(Prompt(provider));
        Parse(Reply(provider, "a", "Own"));
        var noise = provider switch
        {
            "Copilot" => new[] { Copilot.Assistant("Delegate", 3, agentId: "delegate"), Copilot.Assistant("", 4, reasoning: "Thinking"), Copilot.TurnEnd(5), Copilot.Assistant("\u26A0\uFE0F Turn error: synthetic error", 6) },
            "Claude" => [Claude.User("Delegate", 3, sidechain: true), Claude.Assistant(4, null, Claude.Thinking("Thinking"), Claude.ToolUse("ask", "AskUserQuestion", Claude.Ask(("Choose", false, ["A", "B"])))), Claude.System("turn_duration", 5)],
            _ => [Codex.Item(new { type = "reasoning", summary = new[] { "Thinking" } }, 3), Codex.Event(new { type = "task_complete", last_agent_message = "Echo" }, 4)],
        };
        foreach (var line in noise) { Parse(line); }
        Assert.Equal("Own", Assert.Single(publications).Text);
        Assert.Same(publications[0], state.MainText);
        Assert.Null(publications[0].Record);
    }

    [Theory]
    [InlineData("Copilot")]
    [InlineData("Claude")]
    [InlineData("Codex")]
    public void Publication_holds_the_exact_main_snapshot_before_display_trimming(string provider)
    {
        using var f = new Fixture();
        var state = new SessionState();
        var parser = Parser(provider, state, f);
        var text = new string('x', 20000);
        parser.Parse(Encoding.UTF8.GetBytes(Reply(provider, "a", text)));
        Assert.Equal(text, state.MainText!.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Claude_notice_records_are_not_main_text_but_the_models_own_reply_is(bool synthetic)
    {
        using var f = new Fixture();
        var state = new SessionState();
        var parser = Parser("Claude", state, f);
        var publications = new List<MainTextPublication>();
        parser.MainTextPublished += publications.Add;
        var notice = JsonNode.Parse(Claude.User("<task-notification>Done</task-notification>", 1))!;
        notice["turnOrigin"] = "task_notification";
        parser.Parse(Encoding.UTF8.GetBytes(notice.ToJsonString()));
        Assert.True(state.UncountedTurn);
        Assert.Empty(publications);
        var reply = Reply("Claude", "a", "Own");
        if (synthetic) { reply = reply.Replace("claude-fixture", "<synthetic>"); }
        parser.Parse(Encoding.UTF8.GetBytes(reply));
        if (synthetic) { Assert.Empty(publications); }
        else { Assert.Equal("Own", Assert.Single(publications).Text); }
    }

    [Theory]
    [InlineData("Copilot")]
    [InlineData("Claude")]
    [InlineData("Codex")]
    public void Cold_replay_is_positioned_but_not_a_cold_lineage_witness_and_reset_rotates_its_epoch(string provider)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "transcript.jsonl");
        var state = new SessionState();
        var parser = Parser(provider, state, f);
        var publications = new List<MainTextPublication>();
        parser.MainTextPublished += publications.Add;
        var line = Reply(provider, "a", "Same");
        File.WriteAllText(path, line + "\r\n" + line);
        var tail = new TranscriptTail(path, f.Options());
        tail.Read(parser);
        var first = Assert.Single(publications).Record!;
        Assert.Equal(0, first.Start);
        Assert.Equal(Encoding.UTF8.GetByteCount(line + "\r\n"), first.End);
        Assert.True(first.CompletePrefix);
        Assert.Equal(TranscriptReadKind.ColdReplay, first.Kind);
        File.AppendAllText(path, "\n");
        tail.Read(parser);
        Assert.Equal(first.End, publications[1].Record!.Start);
        Assert.Equal(TranscriptReadKind.Append, publications[1].Record!.Kind);
        new TranscriptTail(path, f.Options()).Read(parser);
        Assert.NotEqual(first.ReadEpoch, publications[^1].Record!.ReadEpoch);
        Assert.Equal(TranscriptReadKind.ColdReplay, publications[^1].Record!.Kind);
        File.WriteAllText(path, Reply(provider, "b", "New") + "\n");
        tail.Read(parser);
        Assert.Equal(TranscriptReadKind.ResetReplay, publications[^1].Record!.Kind);
        Assert.NotEqual(first.ReadEpoch, publications[^1].Record!.ReadEpoch);
    }

    [Theory]
    [InlineData("skim")]
    [InlineData("gap")]
    [InlineData("drop")]
    [InlineData("malformed")]
    [InlineData("missing")]
    public void Lost_evidence_never_leaves_a_complete_main_publication(string loss)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "transcript.jsonl");
        var state = new SessionState();
        var parser = Parser("Copilot", state, f);
        var options = new SessionSourceOptions
        {
            CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome,
            InitialTailBytes = loss is "skim" or "gap" ? 1100 : 10000,
            MaxSkimBytes = loss == "gap" ? 0 : 10000, MaxLineBytes = loss == "drop" ? 1000 : 10000,
        };
        Fixture.Append(path, Copilot.Assistant("Earlier", 1), Copilot.Assistant(new string('x', 2000), 2),
            Copilot.User("Question", 3), Copilot.TurnStart(4), Copilot.Assistant("Latest", 5));
        var tail = new TranscriptTail(path, options);
        tail.Read(parser);
        Assert.Equal("Latest", state.MainText!.Text);
        if (loss is "malformed" or "missing")
        {
            if (loss == "missing") { File.Delete(path); } else { Fixture.Append(path, "not json"); }
            tail.Read(parser);
            Assert.Null(state.MainText);
            Assert.True(tail.Complete);
        }
        Fixture.Append(path, Copilot.Assistant("Next", 4));
        tail.Read(parser);
        if (loss == "missing") { Assert.Equal(TranscriptReadKind.ResetReplay, state.MainText!.Record!.Kind); }
        else { Assert.False(state.MainText!.Record!.CompletePrefix); }
    }
}

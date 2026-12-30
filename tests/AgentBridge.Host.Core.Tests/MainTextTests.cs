using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Discovery;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Host.Core.Transcripts;
using AgentBridge.Protocol;
using Xunit;

public class MainTextTests
{
    sealed class Tracked
    {
        public readonly string Path, Ledger;
        public readonly DiscoveredSession Discovered;
        public readonly SessionTracker Tracker;
        public readonly MainTextReadIssuer Issuer;
        public readonly List<string> Logs = [];
        public string? Account = "account";
        public Action<string>? Before;
        public int Writes;

        public Tracked(Fixture f, string provider = "Copilot", SessionSourceOptions? options = null)
        {
            Path = System.IO.Path.Combine(f.Root, "transcript.jsonl");
            Ledger = System.IO.Path.Combine(f.Root, "ledger", "read-boundaries-v2.json");
            Discovered = new("tracked", Enum.Parse<AgentKind>(provider), Path, null, null);
            Issuer = new(Ledger, () => Account, Logs.Add, step =>
            {
                if (step == "write") { Writes++; }
                Before?.Invoke(step);
            });
            Tracker = new(Discovered, options ?? f.Options(), f.Time, mainTextIssuer: Issuer);
            Fixture.Append(Path, Prompt(provider));
        }

        public Session Update(params string[] lines)
        {
            if (lines.Length > 0) { Fixture.Append(Path, lines); }
            var session = Tracker.Update(Discovered);
            Tracker.Tail!.UtcNow = () => Fixture.T0.AddDays(1).UtcDateTime;
            return session;
        }

        public MainTextEnvelope Envelope => Assert.IsType<MainTextEnvelope>(Tracker.MainTextEnvelope);
        public MainTextReadEntry Entry => Assert.IsType<MainTextReadEntry>(Issuer.Committed(Discovered.Id));
    }

    // Another file for the session, or a row too long to read, may hold a prompt never matched.
    [Theory]
    [InlineData("file")]
    [InlineData("drop")]
    [InlineData("reset")]
    public void Tracker_discards_prompt_evidence_for_another_file_or_an_overlong_row(string loss)
    {
        using var f = new Fixture();
        var p = new Tracked(f, options: new SessionSourceOptions { CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome, MaxLineBytes = 1000 });
        p.Update(Copilot.User("go", 2), Copilot.Assistant(new string('a', 500), 3));
        Assert.False(p.Tracker.PromptsDiscarded);
        if (loss == "drop") { p.Update(Copilot.Assistant(new string('x', 2000), 3)); }
        else if (loss == "reset")
        {
            // The reset's replayed prompts are parsed, then reading the anchor fails.
            File.WriteAllText(p.Path, Copilot.User("go", 2) + "\n");
            p.Tracker.Tail!.AfterParse = () => throw new IOException("synthetic");
            p.Tracker.Update(p.Discovered);
        }
        else { var other = p.Discovered with { TranscriptPath = p.Path + ".copy" }; p.Tracker.Update(other); File.Copy(p.Path, other.TranscriptPath!); p.Tracker.Update(other); }
        Assert.True(p.Tracker.PromptsDiscarded);
    }

    [Theory]
    [InlineData("Copilot")]
    [InlineData("Claude")]
    [InlineData("Codex")]
    public void Tracker_reserves_each_live_occurrence_but_only_the_final_cold_snapshot(string provider)
    {
        using var f = new Fixture();
        var p = new Tracked(f, provider);
        p.Update(Reply(provider, "a", "Earlier"), Reply(provider, "b", "Same"));
        var cold = p.Envelope;
        Assert.Equal(1, p.Writes);
        Assert.Equal("Same", cold.Text);
        var lineage = p.Entry.Checkpoint.Lineage;
        Assert.Matches("^[0-9a-f]{64}$", lineage);
        Assert.NotEqual(p.Tracker.State.MainText!.Record!.ReadEpoch.ToString("N"), lineage);
        var prompts = p.Tracker.State.Prompts;
        var turn = p.Tracker.State.ResponseTurn;
        p.Update(Reply(provider, "b", "changed"));
        Assert.Equal(provider == "Claude" ? "Same\n\nchanged" : "changed", p.Envelope.Text);
        p.Update(Reply(provider, "a", "Same"), Reply(provider, "b", "Same"), Reply(provider, "a", "Same"));
        Assert.Equal(5, p.Writes);
        Assert.Equal(5, p.Envelope.Boundary.Sequence);
        Assert.Equal(cold.Boundary.Generation, p.Envelope.Boundary.Generation);
        Assert.Equal(lineage, p.Entry.Checkpoint.Lineage);
        Assert.Equal(prompts, p.Tracker.State.Prompts);
        Assert.Equal(turn, p.Tracker.State.ResponseTurn);
        Assert.Equal(new FileInfo(p.Path).Length, p.Entry.Checkpoint.Position);
        var reopened = new SessionTracker(p.Discovered, f.Options(), f.Time, mainTextIssuer: p.Issuer);
        reopened.Update(p.Discovered);
        Assert.NotEqual(p.Envelope.Boundary.Generation, reopened.MainTextEnvelope!.Boundary.Generation);
        Assert.Equal(1, reopened.MainTextEnvelope.Boundary.Sequence);
        var original = File.ReadAllBytes(p.Path);
        File.WriteAllText(p.Path, Reply(provider, "reset", "Reset") + "\n");
        p.Update();
        Assert.Equal(1, p.Envelope.Boundary.Sequence);
        Assert.NotEqual(lineage, p.Entry.Checkpoint.Lineage);
        Assert.Equal(7, p.Writes);
        var reset = p.Envelope;
        File.WriteAllBytes(p.Path, original);
        p.Update();
        Assert.NotEqual(reset.Boundary.Generation, p.Envelope.Boundary.Generation);
        Assert.Equal(1, p.Envelope.Boundary.Sequence);
        Assert.Equal(8, p.Writes);
    }

    [Theory]
    [InlineData("Copilot")]
    [InlineData("Claude")]
    [InlineData("Codex")]
    public void Tracker_envelope_is_pretrim_text_and_does_not_change_session_JSON(string provider)
    {
        using var f = new Fixture();
        var p = new Tracked(f, provider);
        var text = new string('x', 20000);
        var session = p.Update(Reply(provider, "a", text));
        var plain = new SessionTracker(p.Discovered, f.Options(), f.Time);
        Assert.Equal(JsonSerializer.Serialize(plain.Update(p.Discovered), ProtocolJson.Options),
            JsonSerializer.Serialize(session, ProtocolJson.Options));
        Assert.Null(plain.MainTextEnvelope);
        Assert.Equal(text, p.Envelope.Text);
        Assert.NotEqual(text, session.Activity.Response);
        var kept = p.Envelope;
        var bytes = File.ReadAllBytes(p.Ledger);
        f.Time.Advance(TimeSpan.FromMinutes(30));
        var noise = provider switch
        {
            "Copilot" => new[] { Copilot.Assistant("Delegate", 3, agentId: "delegate"), Copilot.TurnEnd(4) },
            "Claude" => [Claude.User("Delegate", 3, sidechain: true), Claude.System("turn_duration", 4)],
            _ => [Codex.Item(new { type = "reasoning", summary = new[] { "Thinking" } }, 3),
                Codex.Event(new { type = "task_complete", last_agent_message = "Echo" }, 4)],
        };
        p.Update(noise);
        p.Update();
        Assert.Same(kept, p.Envelope);
        Assert.Equal(bytes, File.ReadAllBytes(p.Ledger));
        Assert.Equal(1, p.Writes);
    }

    [Theory]
    [InlineData("skim")]
    [InlineData("gap")]
    [InlineData("drop")]
    [InlineData("malformed")]
    [InlineData("late")]
    public void Invalid_cold_reconstruction_reserves_nothing(string loss)
    {
        using var f = new Fixture();
        var options = new SessionSourceOptions
        {
            CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome,
            InitialTailBytes = loss is "skim" or "gap" ? 1100 : 10000,
            MaxSkimBytes = loss == "gap" ? 0 : 10000, MaxLineBytes = loss == "drop" ? 1000 : 10000,
        };
        var p = new Tracked(f, options: options);
        if (loss == "late")
        {
            p.Tracker.Update(p.Discovered);
            p.Tracker.Tail!.AfterParse = () => throw new IOException("synthetic");
            File.Delete(p.Path);
        }
        p.Update(Copilot.Assistant(new string('x', 2000), 2),
            loss == "malformed" ? "not json" : Copilot.User("Question", 3), Copilot.Assistant("Latest", 4));
        Assert.Null(p.Tracker.MainTextEnvelope);
        Assert.Equal(0, p.Writes);
        Assert.False(File.Exists(p.Ledger));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("malformed")]
    [InlineData("late")]
    [InlineData("exception")]
    [InlineData("skim")]
    [InlineData("gap")]
    [InlineData("drop")]
    public void Tracker_invalidates_old_success_even_without_a_main_callback(string loss)
    {
        using var f = new Fixture();
        var options = new SessionSourceOptions
        {
            CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome,
            InitialTailBytes = loss == "drop" ? 10000 : 1100, MaxSkimBytes = loss == "gap" ? 0 : 10000, MaxLineBytes = loss == "drop" ? 1000 : 10000,
        };
        var p = new Tracked(f, options: options);
        p.Update(Copilot.Assistant("Own", 2));
        var discovered = p.Discovered;
        using var held = loss == "unreadable" ? new FileStream(p.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        if (loss == "null") { discovered = discovered with { TranscriptPath = null }; }
        if (loss == "changed") { discovered = discovered with { TranscriptPath = p.Path + ".missing" }; }
        if (loss == "missing") { File.Delete(p.Path); }
        if (loss == "malformed") { Fixture.Append(p.Path, "not json"); }
        if (loss is "skim" or "gap" or "drop") { File.WriteAllText(p.Path,
            Copilot.Assistant(new string('x', 2000), 3) + "\n" + Copilot.Assistant("Latest", 4) + "\n"); }
        if (loss is "late" or "exception")
        {
            Fixture.Append(p.Path, Copilot.Assistant("Burned", 3));
            p.Tracker.Tail!.AfterParse = () =>
            {
                if (loss == "exception") { throw new InvalidOperationException("programming error"); }
                throw new IOException("synthetic");
            };
        }
        if (loss == "exception") { Assert.Throws<InvalidOperationException>(() => p.Tracker.Update(discovered)); }
        else { Assert.NotNull(p.Tracker.Update(discovered)); }
        Assert.Null(p.Tracker.MainTextEnvelope);
        Assert.Equal(loss is "late" or "exception" ? 2 : 1, p.Writes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            loss is "late" or "exception" ? "Burned" : "Own"))), p.Entry.TextHash);
    }

    [Theory]
    [InlineData("write")]
    [InlineData("flush")]
    [InlineData("replace")]
    [InlineData("account")]
    public void Issuance_refusal_does_not_rewind_parser_throw_or_retry_an_unchanged_publication(string failure)
    {
        using var f = new Fixture();
        var p = new Tracked(f);
        p.Update(Copilot.Assistant("Own", 2));
        var committed = p.Entry;
        var bytes = File.ReadAllBytes(p.Ledger);
        p.Before = step =>
        {
            if (failure == "account" && step == "replace") { p.Account = "other"; }
            else if (step == failure) { throw new IOException("synthetic"); }
        };
        Assert.NotNull(p.Update(Copilot.Assistant("Next", 3)));
        Assert.Null(p.Tracker.MainTextEnvelope);
        Assert.Same(committed, p.Entry);
        Assert.Equal(bytes, File.ReadAllBytes(p.Ledger));
        Assert.Equal("Next", p.Tracker.State.MainText!.Text);
        Assert.Equal(new FileInfo(p.Path).Length, p.Tracker.State.MainText.Record!.End);
        Assert.Equal("main-text-boundary: " + (failure == "account" ? "account" : "persistence"), Assert.Single(p.Logs));
        p.Before = null;
        p.Update();
        Assert.Null(p.Tracker.MainTextEnvelope);
        Assert.Equal(2, p.Writes);
        p.Update(Copilot.Assistant("Later", 4));
        Assert.Equal("Later", p.Envelope.Text);
        Assert.NotEqual(committed.Generation, p.Envelope.Boundary.Generation);
        Assert.Equal(1, p.Envelope.Boundary.Sequence);
    }

    [Fact]
    public void Tracker_waits_for_the_record_newline_and_does_not_reserve_an_incomplete_suffix()
    {
        using var f = new Fixture();
        var p = new Tracked(f);
        p.Update(Copilot.Assistant("First", 2));
        var first = p.Envelope;
        var position = p.Entry.Checkpoint.Position;
        File.AppendAllText(p.Path, Copilot.Assistant("Next", 3));
        p.Update();
        Assert.Same(first, p.Envelope);
        Assert.Equal(position, p.Entry.Checkpoint.Position);
        Assert.Equal(1, p.Writes);
        File.AppendAllText(p.Path, "\r\n");
        p.Update();
        Assert.Equal("Next", p.Envelope.Text);
        Assert.Equal(2, p.Envelope.Boundary.Sequence);
        Assert.Equal(new FileInfo(p.Path).Length, p.Entry.Checkpoint.Position);
        Assert.Equal(2, p.Writes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Only_the_final_issue_result_controls_exposure(bool refuseFinal, bool cold)
    {
        using var f = new Fixture();
        var p = new Tracked(f);
        if (!cold) { p.Update(Copilot.Assistant("Cold", 2)); }
        var generation = p.Tracker.MainTextEnvelope?.Boundary.Generation;
        p.Before = step =>
        {
            if (step == "write" && p.Writes == (cold ? 1 : refuseFinal ? 3 : 2)) { throw new IOException("synthetic"); }
        };
        p.Update(Copilot.Assistant("First", 3), Copilot.Assistant("Final", 4));
        var writes = cold ? 1 : 3;
        Assert.Equal(writes, p.Writes);
        if (refuseFinal) { Assert.Null(p.Tracker.MainTextEnvelope); }
        else
        {
            Assert.Equal("Final", p.Envelope.Text);
            Assert.NotEqual(generation, p.Envelope.Boundary.Generation);
            Assert.Equal(1, p.Envelope.Boundary.Sequence);
        }
        p.Before = null;
        p.Update();
        Assert.Equal(writes, p.Writes);
        Assert.Equal(refuseFinal, p.Tracker.MainTextEnvelope is null);
    }

    [Fact]
    public async Task Ordinary_source_remains_unconfigured_and_unchanged_refresh_emits_no_extra_upsert()
    {
        using var f = new Fixture();
        const string id = "88888888-8888-4888-8888-888888888888";
        var path = f.CopilotSession(id, 100);
        f.Processes.Run(AgentKind.Copilot, 100, $"copilot --resume --session-id {id}", Fixture.T0);
        Fixture.Append(path, Copilot.User("Question", 1), Copilot.Assistant("Own", 2));
        await using var source = f.Source();
        using var subscription = source.Subscribe();
        await source.RefreshAsync();
        var before = source.Get(id);
        Assert.NotNull(before);
        DiscoveryTests.Drain(subscription);
        await source.RefreshAsync();
        Assert.Equal(JsonSerializer.Serialize(before, ProtocolJson.Options),
            JsonSerializer.Serialize(source.Get(id), ProtocolJson.Options));
        Assert.DoesNotContain(DiscoveryTests.Drain(subscription), e => e.Name == Events.SessionUpsert);
        Assert.Empty(Directory.GetFiles(f.Root, "*read-boundaries*", SearchOption.AllDirectories));
    }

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

using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core.Parsing;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using Xunit;

// Claude Code's own API-error entries (#867): an assistant entry it writes itself, model "<synthetic>",
// marked isApiErrorMessage with the SDK's error code and the HTTP status (2.1.178, anthropics/claude-code#68816).
// Their text quotes the API's reply, so none of it is shown: attention and the response carry the host's sentence.
public sealed class ClaudeApiErrorTests
{
    const string Id = "6f1c2f4e-8670-4222-8333-944455556666";
    const string Secret = "sk-ant-fake-private-value";

    static string ApiError(int s, string? error, int? status, bool flagged = true, bool sidechain = false)
    {
        var e = JsonNode.Parse(Claude.AssistantMessage(null, s, "stop_sequence",
            Claude.Text($"API Error: {status} {{\"error\":\"{Secret}\"}} · Please run /login")))!.AsObject();
        e["message"]!["model"] = "<synthetic>";
        e["isSidechain"] = sidechain;
        if (flagged) { e["isApiErrorMessage"] = true; }
        if (error is not null) { e["error"] = error; }
        if (status is not null) { e["apiErrorStatus"] = status; }
        return e.ToJsonString();
    }

    sealed class Watched : IAsyncDisposable
    {
        public readonly Fixture F = new();
        readonly string _path;
        public string Transcript => _path;
        public readonly AgentBridge.Host.Core.SessionSource Source;

        public Watched()
        {
            _path = F.ClaudeTranscript(Id);
            F.ClaudeRegistration(Id, 900, _path);
            F.Processes.Run(AgentKind.Claude, 900);
            Source = F.Source();
        }

        public async Task<Session> After(params string[] lines)
        {
            Fixture.Append(_path, lines);
            await Source.RefreshAsync();
            return Source.Get(Id)!;
        }

        public async ValueTask DisposeAsync()
        {
            await Source.DisposeAsync();
            F.Dispose();
        }
    }

    [Theory]
    [InlineData("authentication_failed", 401, AttentionKind.SignInNeeded, null, "Claude needs you to sign in again (401).")]
    [InlineData(null, 401, AttentionKind.SignInNeeded, null, "Claude needs you to sign in again (401).")]
    [InlineData("rate_limit", 429, AttentionKind.Error, ErrorClass.Rate, "Claude hit a rate limit (429).")]
    [InlineData("overloaded", 529, AttentionKind.Error, ErrorClass.Model, "Claude's model returned an error (529).")]
    [InlineData("billing_error", 400, AttentionKind.Error, ErrorClass.Quota, "Claude has used up its quota (400).")]
    [InlineData("oauth_org_not_allowed", 403, AttentionKind.Error, ErrorClass.Auth, "Claude was not authorised (403).")]
    [InlineData("something_new", null, AttentionKind.Error, ErrorClass.Other, "Claude stopped with an error.")]
    public async Task An_api_error_is_shown_only_as_the_hosts_sentence_and_raises_attention(string? error, int? status, AttentionKind kind, ErrorClass? errorClass, string sentence)
    {
        await using var w = new Watched();

        var session = await w.After(Claude.User("Carry on with the release", 1), ApiError(2, error, status));

        Assert.Equal(SessionStatus.Idle, session.Status);
        Assert.Equal(kind, session.Attention?.Kind);
        Assert.Equal(AgentKind.Claude, session.Attention?.Agent);
        Assert.Equal(errorClass, session.Attention?.ErrorClass);
        Assert.Equal(kind == AttentionKind.SignInNeeded ? "anthropic" : null, session.Attention?.Provider);
        Assert.Equal(sentence, session.Attention?.Message);
        Assert.Equal(sentence, session.Activity.Response);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(session, ProtocolJson.Options));
        var turns = (await w.Source.HistoryAsync(Id, null, HistoryLimits.DefaultTurns)).Turns!;
        Assert.Equal([sentence], turns[^1].Parts.Where(p => p.Text is not null).Select(p => p.Text));
    }

    [Fact]
    public async Task Another_error_clears_on_the_next_prompt_and_sign_in_only_when_the_model_answers_after_it()
    {
        await using var w = new Watched();
        await w.After(Claude.User("Go", 1), ApiError(2, "rate_limit", 429));
        Assert.Null((await w.After(Claude.User("Again", 3))).Attention);

        await w.After(ApiError(4, "authentication_failed", 401));
        Assert.Equal(AttentionKind.SignInNeeded, (await w.After(Claude.User("After /login", 5))).Attention?.Kind);
        var answered = await w.After(Claude.Assistant(6, "end_turn", Claude.Text("Done.")));
        Assert.Null(answered.Attention);
        Assert.Equal("Done.", answered.Activity.Response);
    }

    // #8675 review: the fleet's durable error clears only on a model answer dated after it (Session.AnsweredAt, as Copilot's
    // Answered), so the model's own text or tool request moves it, monotonically; the API's synthetic entry never does.
    [Fact]
    public async Task The_models_answer_after_an_api_error_is_recorded_as_answered_and_a_synthetic_entry_is_not()
    {
        await using var w = new Watched();
        var failed = await w.After(Claude.User("Go", 1), ApiError(2, "rate_limit", 429));
        Assert.Null(failed.AnsweredAt);

        var tool = await w.After(Claude.User("Again", 3), Claude.Assistant(4, "tool_use", Claude.ToolUse("t1", "Bash", new JsonObject { ["command"] = "ls" })));
        Assert.Equal(Fixture.T0.AddSeconds(4), tool.AnsweredAt);
        Assert.True(tool.AnsweredAt > failed.Attention!.Since);

        var text = await w.After(Claude.Assistant(6, "end_turn", Claude.Text("Done.")));
        Assert.Equal(Fixture.T0.AddSeconds(6), text.AnsweredAt);

        var again = await w.After(ApiError(8, "authentication_failed", 401), Claude.Assistant(5, "end_turn", Claude.Text("Late.")));
        Assert.Equal(Fixture.T0.AddSeconds(6), again.AnsweredAt);
    }

    [Fact]
    public async Task A_synthetic_entry_not_marked_an_api_error_and_a_delegates_api_error_raise_nothing()
    {
        await using var w = new Watched();

        var session = await w.After(Claude.User("Go", 1), ApiError(2, "rate_limit", 429, sidechain: true), ApiError(3, null, null, flagged: false));

        Assert.Null(session.Attention);
    }

    static SessionState Read(bool skim, params string[] lines)
    {
        var state = new SessionState();
        var parser = new ClaudeParser(state, TimeProvider.System);
        foreach (var line in lines)
        {
            var bytes = Encoding.UTF8.GetBytes(line);
            if (skim) { parser.Skim(bytes); } else { parser.Parse(bytes); }
        }
        return state;
    }

    // #8676 gap 1: a cold re-read skims the bytes before its window, and the skim restores the attention an API error raised, as Copilot's does.
    [Theory]
    [InlineData(false, "authentication_failed", 401, AttentionKind.SignInNeeded, "Claude needs you to sign in again (401).")]
    [InlineData(true, "authentication_failed", 401, AttentionKind.SignInNeeded, "Claude needs you to sign in again (401).")]
    [InlineData(false, "rate_limit", 429, AttentionKind.Error, "Claude hit a rate limit (429).")]
    [InlineData(true, "rate_limit", 429, AttentionKind.Error, "Claude hit a rate limit (429).")]
    public void An_api_error_raises_the_same_attention_skimmed_as_parsed(bool skim, string error, int status, AttentionKind kind, string sentence)
    {
        var state = Read(skim, Claude.User("Go", 1), ApiError(2, error, status));

        Assert.Equal(kind, state.Attention?.Kind);
        Assert.Equal(sentence, state.Attention?.Message);
        Assert.Equal(Fixture.T0.AddSeconds(2), state.FailedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Skimmed_or_parsed_a_prompt_clears_another_error_and_only_the_models_answer_clears_sign_in(bool skim)
    {
        Assert.Null(Read(skim, Claude.User("Go", 1), ApiError(2, "rate_limit", 429), Claude.User("Again", 3)).Attention);
        Assert.Null(Read(skim, Claude.User("Go", 1), ApiError(2, "rate_limit", 429, sidechain: true)).Attention);
        Assert.Equal(AttentionKind.SignInNeeded, Read(skim, ApiError(2, "authentication_failed", 401), Claude.User("After /login", 3)).Attention?.Kind);
        Assert.Null(Read(skim, ApiError(2, "authentication_failed", 401), Claude.User("After /login", 3), Claude.Assistant(4, "end_turn", Claude.Text("Done."))).Attention);
    }

    // #8787: only a reply dated after the sign-in error clears it; an undated one is no evidence it came later.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_undated_answer_leaves_a_dated_sign_in_error_skimmed_or_parsed(bool skim)
    {
        var undated = JsonNode.Parse(Claude.Assistant(4, "end_turn", Claude.Text("Done.")))!.AsObject();
        undated.Remove("timestamp");

        Assert.Equal(AttentionKind.SignInNeeded, Read(skim, ApiError(2, "authentication_failed", 401), undated.ToJsonString()).Attention?.Kind);
    }

    // #8676 gap 1, end to end: the error lies before the parsed window, where only the skim reads it.
    [Fact]
    public async Task A_sign_in_error_before_the_parsed_window_is_restored_on_a_cold_read()
    {
        using var f = new Fixture();
        var path = f.ClaudeTranscript(Id);
        f.ClaudeRegistration(Id, 900, path);
        f.Processes.Run(AgentKind.Claude, 900);
        var padding = new JsonObject { ["type"] = "bookkeeping", ["padding"] = new string('x', 5000) }.ToJsonString();
        Fixture.Append(path, Claude.User("Go", 1), ApiError(2, "authentication_failed", 401), padding);
        await using var source = f.Source(tailBytes: 4096);

        await source.RefreshAsync();

        Assert.Equal(AttentionKind.SignInNeeded, source.Get(Id)!.Attention?.Kind);
    }

    // #8676 gap 2: a delegate's API error, in its own transcript, shows none of the API's words in the session or its history.
    [Fact]
    public async Task A_delegates_api_error_in_its_own_transcript_shows_none_of_its_words()
    {
        await using var w = new Watched();
        var launched = JsonNode.Parse(Claude.ToolResult("toolu_1", 3))!;
        launched["toolUseResult"] = new JsonObject { ["status"] = "async_launched", ["agentId"] = "a1b2c3", ["description"] = "review" };
        var delegates = Path.Combine(Path.GetDirectoryName(w.Transcript)!, Id, "subagents");
        Directory.CreateDirectory(delegates);
        File.WriteAllLines(Path.Combine(delegates, "agent-a1b2c3.jsonl"), [Claude.User("Review it", 4), ApiError(5, "rate_limit", 429, sidechain: true)]);

        var session = await w.After(Claude.User("Review the PR", 1),
            Claude.Assistant(2, "tool_use", Claude.ToolUse("toolu_1", "Task", new JsonObject { ["description"] = "review" })), launched.ToJsonString());

        Assert.Single(session.Subagents!);
        Assert.Null(session.Attention);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(session, ProtocolJson.Options));
        var turns = (await w.Source.HistoryAsync(Id, null, HistoryLimits.DefaultTurns)).Turns!;
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(turns, ProtocolJson.Options));
    }
}

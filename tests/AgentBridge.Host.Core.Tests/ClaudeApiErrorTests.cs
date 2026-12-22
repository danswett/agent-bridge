using System.Text.Json;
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
        public readonly AgentBridge.Host.Core.SessionSource Source;

        public Watched(long tailBytes = 4 * 1024 * 1024)
        {
            _path = F.ClaudeTranscript(Id);
            F.ClaudeRegistration(Id, 900, _path);
            F.Processes.Run(AgentKind.Claude, 900);
            Source = F.Source(tailBytes: tailBytes);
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

    // #7291 review: a host restarting reads only the transcript's tail. Delegates writing on past it hid the
    // API error, and would hide a prompt or a model answer that cleared it; the skim keeps all three.
    [Theory]
    [InlineData("authentication_failed", 401, false, AttentionKind.SignInNeeded)]
    [InlineData("authentication_failed", 401, true, null)]
    [InlineData("rate_limit", 429, false, AttentionKind.Error)]
    [InlineData("authentication_failed", 401, true, null, true)]
    public async Task An_api_error_before_the_parsed_tail_is_still_read_with_whatever_cleared_it(string error, int status, bool answered, AttentionKind? expected, bool spaced = false)
    {
        await using var w = new Watched(tailBytes: 4096);
        var lines = new List<string> { Claude.User("Go", 1), ApiError(2, error, status) };
        // Valid JSON spaced after the colon (#7291 review) is skimmed too: the marker is the bare token.
        var reply = Claude.Assistant(3, "end_turn", Claude.Text("Done."));
        if (spaced) { reply = reply.Replace("\"type\":\"assistant\"", "\"type\": \"assistant\"", StringComparison.Ordinal); }
        if (answered) { lines.Add(reply); }
        lines.AddRange(Enumerable.Range(0, 40).Select(i => Delegate(10 + i)));

        var session = await w.After([.. lines]);

        Assert.Equal(expected, session.Attention?.Kind);
        Assert.Equal(answered ? Fixture.T0.AddSeconds(3) : null, session.AnsweredAt);
    }

    [Fact]
    public async Task Another_error_before_the_parsed_tail_is_cleared_by_a_prompt_there_too()
    {
        await using var w = new Watched(tailBytes: 4096);
        var lines = new List<string> { Claude.User("Go", 1), ApiError(2, "rate_limit", 429), Claude.User("Again", 3) };
        lines.AddRange(Enumerable.Range(0, 40).Select(i => Delegate(10 + i)));

        Assert.Null((await w.After([.. lines])).Attention);
    }

    static string Delegate(int s)
    {
        var e = JsonNode.Parse(Claude.Assistant(s, "end_turn", Claude.Text("Still bisecting " + new string('x', 200))))!.AsObject();
        e["isSidechain"] = true;
        return e.ToJsonString();
    }

    [Fact]
    public async Task A_synthetic_entry_not_marked_an_api_error_and_a_delegates_api_error_raise_nothing()
    {
        await using var w = new Watched();

        var session = await w.After(Claude.User("Go", 1), ApiError(2, "rate_limit", 429, sidechain: true), ApiError(3, null, null, flagged: false));

        Assert.Null(session.Attention);
    }
}

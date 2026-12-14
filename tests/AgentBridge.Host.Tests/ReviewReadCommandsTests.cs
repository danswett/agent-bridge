using System.Text.Json;
using AgentBridge.Host;
using Xunit;

namespace AgentBridge.Host.Tests;

// S5c-2 (review-records.md S5): `review read` asks the relay as the caller's own session and passes on only the owner view's fields.
public sealed class ReviewReadCommandsTests
{
    const string Head = "0123456789abcdef0123456789abcdef01234567";
    static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task The_read_names_only_the_callers_session_and_passes_on_only_the_views_fields()
    {
        JsonElement? sent = null;
        Task<JsonElement?> Send(Func<long, object> message, CancellationToken _)
        {
            sent = Json(message(4));
            return Task.FromResult<JsonElement?>(Json(new { t = "review-result", id = 4, error = (string?)null, head = Head, at = "2026-12-14T18:00:00Z", records = new object[]
            {
                new { family = "gpt", state = "final", verdict = "NOT CLEAN", summary = "P1: the fence", writtenAt = "2026-12-14T17:00:00Z", model = "m", readerSession = "r", revision = 3 },
                new { family = "claude", state = "claimed" },
            } }));
        }

        var answer = Json(await ReviewReadCommands.HandleAsync("session-a", Json(new { version = 1, repository = "danswett/agent-bridge", pr = 7336, head = Head }), Send));
        Assert.Equal(["t", "id", "repository", "pr", "head", "readerSession"], sent!.Value.EnumerateObject().Select(p => p.Name));
        Assert.Equal("session-a", sent.Value.GetProperty("readerSession").GetString());
        var records = answer.GetProperty("records").EnumerateArray().ToArray();
        Assert.Equal(["family", "state", "verdict", "summary", "writtenAt"], records[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal("P1: the fence", records[0].GetProperty("summary").GetString());
        Assert.Equal(["family", "state"], records[1].EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Bad_requests_send_nothing_and_refusals_come_back_as_codes()
    {
        var sends = 0;
        JsonElement? reply = null;
        Task<JsonElement?> Send(Func<long, object> _, CancellationToken __) { sends++; return Task.FromResult(reply); }
        string? Error(object o) => Json(o).TryGetProperty("error", out var e) ? e.GetString() : null;
        foreach (var bad in new object[]
        {
            new { version = 1, repository = "danswett/agent-bridge", pr = 7336, head = Head, readerSession = "other" },
            new { version = 1, repository = "danswett/agent-bridge", pr = 7336, head = "HEAD" },
            new { version = 1, repository = "danswett/agent-bridge", pr = "7336", head = Head },
        })
        { Assert.Equal("bad-request", Error(await ReviewReadCommands.HandleAsync("s", Json(bad), Send))); }
        Assert.Equal(0, sends);
        var good = Json(new { version = 1, repository = "danswett/agent-bridge", pr = 7336, head = Head });
        Assert.Equal("unavailable", Error(await ReviewReadCommands.HandleAsync("s", good, Send)));
        reply = Json(new { error = "not-allowed" });
        Assert.Equal("not-allowed", Error(await ReviewReadCommands.HandleAsync("s", good, Send)));
        reply = Json(new { records = new object[] { "not an object" } });
        Assert.Equal("unavailable", Error(await ReviewReadCommands.HandleAsync("s", good, Send)));
    }

    [Theory]
    [InlineData("review read --repo danswett/agent-bridge --pr 7336 --head " + Head, true)]
    [InlineData("review read --repo danswett/agent-bridge --pr 7336", false)]
    [InlineData("review read --repo danswett/agent-bridge --pr 7336 --head " + Head + " --session other", false)]
    public void The_command_line_names_a_head_never_a_session(string line, bool valid) =>
        Assert.Equal(valid, ReviewReadCommands.Parse(line.Split(' ')) is not null);
}

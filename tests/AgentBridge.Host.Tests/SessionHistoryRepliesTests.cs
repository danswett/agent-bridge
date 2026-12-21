using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// #9100: a reader that asks is told how many replies the host recorded for a session and which turn
// of the newest page holds the newest of them; a reader that does not ask never sees either field.
public sealed class SessionHistoryRepliesTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";

    [Fact]
    public async Task Reply_count_and_last_reply_turn_go_only_to_a_reader_that_asks_for_the_newest_page()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("First", 1), Copilot.TurnStart(2), Copilot.Assistant("  First answer \n", 3), Copilot.TurnEnd(4),
            Copilot.User("Second", 5), Copilot.TurnStart(6), Copilot.Assistant("Second answer", 7), Copilot.Assistant("", 8), Copilot.TurnEnd(9));
        f.Processes.Run(AgentKind.Copilot, 100);
        var logs = new List<string>();
        await using var source = new SessionSource(new SessionSourceOptions
        {
            CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome, UseFileSystemWatcher = false,
            AssistantMessageJournalFile = Path.Combine(f.Root, "receipts.jsonl"), Log = logs.Add,
        }, f.Processes, f.Time);
        await source.RefreshAsync();
        var service = new SessionService(source, new MachineInfo("host", "Fixture", "windows", "test"));
        var channel = new ReadChannel();
        async Task<JsonElement> Call(string op, object data) => JsonSerializer.SerializeToElement(
            await service.HandleAsync(channel, op, JsonSerializer.SerializeToElement(data)), ProtocolJson.Options);

        var capabilities = (await Call(Ops.Hello, new { })).GetProperty("capabilities").EnumerateArray().Select(c => c.GetString());
        Assert.Contains(HistoryProtocol.RepliesCapability, capabilities);
        var plain = await Call(HistoryProtocol.Op, new { id = Id });
        Assert.False(plain.TryGetProperty("replyCount", out _));
        Assert.False(plain.TryGetProperty("lastReplyTurn", out _));
        var asked = await Call(HistoryProtocol.Op, new { id = Id, replies = true });
        Assert.Equal(3, asked.GetProperty("replyCount").GetInt64());
        Assert.Equal(asked.GetProperty("turns")[1].GetProperty("id").GetString(), asked.GetProperty("lastReplyTurn").GetString());
        var cursor = (await Call(HistoryProtocol.Op, new { id = Id, limit = 1 })).GetProperty("before").GetString();
        var earlier = await Call(HistoryProtocol.Op, new { id = Id, before = cursor, replies = true });
        Assert.False(earlier.TryGetProperty("replyCount", out _));

        // A new prompt with no reply yet: the newest reply is older than a page of one, which is no gap.
        Fixture.Append(events, Copilot.User("Third", 10));
        await source.RefreshAsync();
        var newest = await Call(HistoryProtocol.Op, new { id = Id, limit = 1, replies = true });
        Assert.Equal(3, newest.GetProperty("replyCount").GetInt64());
        Assert.False(newest.TryGetProperty("lastReplyTurn", out _));
        Assert.DoesNotContain(logs, l => l.Contains("reply-gap", StringComparison.Ordinal));

        // A page that should hold the newest reply and does not is logged by count and hash, never by text.
        var missed = source.WithReplies(Id, new HistoryResult { Turns = [] });
        Assert.Equal((3L, (string?)null), (missed.ReplyCount, missed.LastReplyTurn));
        var gap = Assert.Single(logs, l => l.Contains("reply-gap", StringComparison.Ordinal));
        Assert.StartsWith("history: reply-gap count=3 hash=", gap);
        Assert.DoesNotContain("answer", gap, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_host_without_a_reply_journal_offers_nothing_and_still_answers_a_reader_that_asks()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("First", 1), Copilot.TurnStart(2), Copilot.Assistant("First answer", 3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time);
        await source.RefreshAsync();
        var service = new SessionService(source, new MachineInfo("host", "Fixture", "windows", "test"));
        var hello = (HelloResult)(await service.HandleAsync(new ReadChannel(), Ops.Hello, JsonSerializer.SerializeToElement(new { })))!;
        Assert.DoesNotContain(HistoryProtocol.RepliesCapability, hello.Capabilities);
        var page = Assert.IsType<HistoryResult>(await service.HandleAsync(new ReadChannel(), HistoryProtocol.Op, JsonSerializer.SerializeToElement(new { id = Id, replies = true })));
        Assert.Single(page.Turns!);
        Assert.Equal((null, null), (page.ReplyCount, page.LastReplyTurn));
    }

    sealed class ReadChannel : IProtocolChannel
    {
        public string PeerId => "person";
        public string PeerName => "Fixture";
        public string PeerKind => "app";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) =>
            Task.FromResult(1L);
    }
}

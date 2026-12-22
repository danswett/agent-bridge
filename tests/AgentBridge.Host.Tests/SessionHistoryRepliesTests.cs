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
    public async Task Reply_count_and_last_reply_go_only_to_a_reader_that_asks_for_the_newest_page()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("First", 1), Copilot.TurnStart(2), Copilot.Assistant("  First answer \n", 3), Copilot.TurnEnd(4),
            Copilot.User("Second", 5), Copilot.TurnStart(6), Copilot.Assistant("Second answer", 7), Copilot.Assistant("", 8), Copilot.TurnEnd(9));
        var (source, call) = await Open(f);
        await using var _ = source;

        var plain = await call(new { id = Id });
        Assert.Empty(Fields(plain));
        // Only messages with words count, each a response part whose id starts with its record's (lastReply).
        var asked = await call(new { id = Id, replies = true });
        var second = asked.GetProperty("turns")[1];
        var lastReply = asked.GetProperty("lastReply").GetString()!;
        Assert.Equal(2, asked.GetProperty("replyCount").GetInt64());
        Assert.Contains(second.GetProperty("parts").EnumerateArray(), p => p.GetProperty("kind").GetString() == "response"
            && p.GetProperty("text").GetString() == "Second answer" && p.GetProperty("id").GetString()!.StartsWith(lastReply + ".", StringComparison.Ordinal));
        Assert.Equal(second.GetProperty("id").GetString(), asked.GetProperty("lastReplyTurn").GetString());
        var cursor = (await call(new { id = Id, limit = 1 })).GetProperty("before").GetString();
        Assert.Empty(Fields(await call(new { id = Id, before = cursor, replies = true })));

        // The newest reply is named whatever the page holds; the turn only when the page holds it.
        Fixture.Append(events, Copilot.User("Third", 10));
        await source.RefreshAsync();
        var newest = await call(new { id = Id, limit = 1, replies = true });
        Assert.Equal(["lastReply", "replyCount"], Fields(newest));
        Assert.Equal((2L, lastReply), (newest.GetProperty("replyCount").GetInt64(), newest.GetProperty("lastReply").GetString()));

        // The same words again are a new reply, in the newest turn, not the older one that said them (review of #9123).
        Fixture.Append(events, Copilot.TurnStart(11), Copilot.Assistant("Second answer", 12), Copilot.TurnEnd(13));
        await source.RefreshAsync();
        var again = await call(new { id = Id, limit = 2, replies = true });
        Assert.NotEqual(lastReply, again.GetProperty("lastReply").GetString());
        Assert.Equal(again.GetProperty("turns")[1].GetProperty("id").GetString(), again.GetProperty("lastReplyTurn").GetString());
        lastReply = again.GetProperty("lastReply").GetString()!;

        // A replay that cannot read the whole transcript keeps what the last whole one said (review of #9123).
        File.WriteAllText(events, Copilot.User("First", 1) + "\n{not json\n" + Copilot.TurnStart(2) + "\n");
        await source.RefreshAsync();
        var kept = await call(new { id = Id, replies = true });
        Assert.Equal((3L, lastReply), (kept.GetProperty("replyCount").GetInt64(), kept.GetProperty("lastReply").GetString()));
    }

    [Fact]
    public async Task Until_a_whole_transcript_is_read_a_reader_that_asks_is_told_nothing_of_replies()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("First", 1), "{not json", Copilot.TurnStart(2), Copilot.Assistant("First answer", 3), Copilot.TurnEnd(4));
        var (source, call) = await Open(f);
        await using var _ = source;
        Assert.Null(source.WithReplies(Id, new HistoryResult { Turns = [] }).ReplyCount);
        Assert.Empty(Fields(await call(new { id = Id, replies = true })));
    }

    static string[] Fields(JsonElement page) =>
        [.. new[] { "lastReply", "lastReplyTurn", "replyCount" }.Where(n => page.TryGetProperty(n, out _))];

    static async Task<(SessionSource, Func<object, Task<JsonElement>>)> Open(Fixture f)
    {
        f.Processes.Run(AgentKind.Copilot, 100);
        var source = new SessionSource(new SessionSourceOptions
        {
            CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome, UseFileSystemWatcher = false,
            AssistantMessageJournalFile = Path.Combine(f.Root, "receipts.jsonl"),
        }, f.Processes, f.Time);
        await source.RefreshAsync();
        var service = new SessionService(source, new MachineInfo("host", "Fixture", "windows", "test"));
        var capabilities = ((HelloResult)(await service.HandleAsync(new ReadChannel(), Ops.Hello, JsonSerializer.SerializeToElement(new { })))!).Capabilities;
        Assert.Contains(HistoryProtocol.RepliesCapability, capabilities);
        return (source, async data => JsonSerializer.SerializeToElement(
            await service.HandleAsync(new ReadChannel(), HistoryProtocol.Op, JsonSerializer.SerializeToElement(data)), ProtocolJson.Options));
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

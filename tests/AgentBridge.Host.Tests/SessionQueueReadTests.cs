using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class SessionQueueReadTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";

    [Fact]
    public async Task The_existing_session_read_explicitly_reports_an_unavailable_queue()
    {
        using var f = new Fixture();
        f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time);
        await source.RefreshAsync();
        var service = new SessionService(source, new MachineInfo("host", "Fixture", "windows", "test"));
        var channel = new ReadChannel();
        async Task<JsonElement> Read(object data) => JsonSerializer.SerializeToElement(
            await service.HandleAsync(channel, Ops.SessionGet, JsonSerializer.SerializeToElement(data)), ProtocolJson.Options);
        Assert.False((await Read(new { id = Id })).TryGetProperty("queue", out _));
        var queue = (await Read(new { id = Id, include = "queue" })).GetProperty("queue");
        Assert.False(queue.GetProperty("available").GetBoolean());
        Assert.False(queue.GetProperty("durable").GetBoolean());
        Assert.Empty(queue.GetProperty("messages").EnumerateArray());
        Assert.True((await Read(new { id = "missing", include = "queue" })).GetProperty("missing").GetBoolean());
    }

    [Fact]
    public async Task Queue_metadata_is_opt_in_and_does_not_change_the_source_roster()
    {
        using var f = new Fixture();
        f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time);
        await source.RefreshAsync();
        var reads = 0;
        var snapshot = new SessionQueue(true, 1, [new("request", "owner:person", f.Time.GetUtcNow(), 3, "urgent", 7, "preview")]);
        var service = new SessionService(source, new MachineInfo("host", "Fixture", "windows", "test"))
        {
            PendingQueue = (id, _, _) => { Assert.Equal(Id, id); reads++; return snapshot; },
        };
        var result = Assert.IsType<Session>(await service.HandleAsync(new ReadChannel(), Ops.SessionGet,
            JsonSerializer.SerializeToElement(new { id = Id, include = "queue" })));
        Assert.Same(snapshot, result.Queue);
        Assert.Equal(1, reads);
        Assert.Null(source.Get(Id)!.Queue);
        Assert.Null(Assert.Single(source.List().Sessions).Queue);
        Assert.InRange(ProtocolJson.ByteCount(result), 1, SessionBudget.MaxSessionBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queue_pages_cover_every_pending_item_and_full_text_is_explicit_and_bounded(bool escaped)
    {
        using var f = new Fixture();
        f.CopilotSession(Id, 100); f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time);
        await source.RefreshAsync();
        var writes = 0;
        var records = new CountingRecords();
        using var journal = new DeliveryJournal(new byte[32], _ => writes++, Assert.Fail, latestRecords: records);
        var other = new DeliveryHeader("agent:other", Guid.NewGuid().ToString("D"), null, f.Time.GetUtcNow(), "normal", 0);
        journal.Write("other", other, "", DeliveryState.Enqueued);
        var history = other with { Id = Guid.NewGuid().ToString("D") };
        journal.Write("history", history, "", DeliveryState.Enqueued);
        journal.Write("history", history, "", DeliveryState.Dropped);
        var lane = new DeliveryLaneScheduler(journal, new DeliveryGate(f.Time), _ => (false, true),
            (_, _, _) => throw new InvalidOperationException("read dispatched"), _ => Assert.Fail("read notified"), f.Time);
        var ids = Enumerable.Range(0, 27).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        var body = escaped ? string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1f600), 100)) : "full queued text";
        foreach (var id in ids)
        {
            lane.Enqueue(Id, new("agent:sender", id, null, f.Time.GetUtcNow(), "normal", 0), body, DeliveryClass.Agent);
        }
        var service = new SessionService(source, new MachineInfo("host", "Fixture", "windows", "test"))
        { PendingQueue = lane.ReadQueue };
        async Task<JsonElement> Read(object data) => JsonSerializer.SerializeToElement(
            await service.HandleAsync(new ReadChannel(), Ops.SessionGet, JsonSerializer.SerializeToElement(data)), ProtocolJson.Options);
        var originalPage = await Read(new { id = Id, include = "queue" });
        journal.Write("other", other, "", DeliveryState.Dropped);
        Assert.Equal(originalPage.GetRawText(), (await Read(new { id = Id, include = "queue" })).GetRawText());
        var seen = new List<string>(); string? cursor = null, firstCursor = null; var pages = 0;
        do
        {
            var result = await Read(new { id = Id, include = "queue", queueCursor = cursor });
            Assert.True(ProtocolJson.ByteCount(result) <= SessionBudget.MaxSessionBytes);
            var page = result.GetProperty("queue");
            Assert.Equal(27, page.GetProperty("count").GetInt32());
            Assert.True(ProtocolJson.ByteCount(page) <= 8 * 1024);
            var messages = page.GetProperty("messages").EnumerateArray().ToArray();
            Assert.InRange(messages.Length, 1, 20);
            if (!escaped && pages == 0) { Assert.Equal(20, messages.Length); }
            Assert.All(messages, m => Assert.False(m.TryGetProperty("text", out _)));
            seen.AddRange(messages.Select(m => m.GetProperty("request").GetString()!));
            cursor = page.TryGetProperty("next", out var next) ? next.GetString() : null;
            firstCursor ??= cursor;
            Assert.True(++pages <= 27);
        } while (cursor is not null);
        Assert.Equal(ids, seen);
        var full = (await Read(new { id = Id, include = "queue", queueRequest = ids[^1] })).GetProperty("queue");
        Assert.Equal(body, Assert.Single(full.GetProperty("messages").EnumerateArray()).GetProperty("text").GetString());
        Assert.True(ProtocolJson.ByteCount(full) <= 8 * 1024);
        var large = Guid.NewGuid().ToString("D");
        lane.Enqueue(Id, new("agent:sender", large, null, f.Time.GetUtcNow(), "normal", 0),
            string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1f600), 750)), DeliveryClass.Agent);
        await Assert.ThrowsAsync<ArgumentException>(() => Read(new { id = Id, include = "queue", queueCursor = firstCursor }));
        await Assert.ThrowsAsync<ArgumentException>(() => Read(new { id = Id, include = "queue", queueRequest = large }));
        await Assert.ThrowsAsync<ArgumentException>(() => Read(new { id = Id, include = "queue", queueRequest = Guid.NewGuid().ToString("D") }));
        await Assert.ThrowsAsync<ArgumentException>(() => Read(new { id = Id, include = "queue", queueCursor = "invalid" }));
        await Assert.ThrowsAsync<ArgumentException>(() => Read(new { id = Id, include = "queue", queueRequest = ids[0], queueCursor = "invalid" }));
        await Assert.ThrowsAsync<ArgumentException>(() => Read(new { id = Id, include = "queue", queueCursor = 1 }));
        await Assert.ThrowsAsync<ArgumentException>(() => Read(new { id = Id, include = "queue", queueRequest = "" }));
        Assert.Equal(32, writes);
        Assert.Null(source.Get(Id)!.Queue);
        Assert.False((await Read(new { id = Id })).TryGetProperty("queue", out _));
        Assert.True((await Read(new { id = Id, agent = "missing", include = "queue", queueCursor = "invalid" })).GetProperty("missing").GetBoolean());
        Assert.Equal(0, records.GlobalReads);
    }

    [Fact]
    public void An_empty_queue_page_does_not_read_other_sessions_or_retained_history()
    {
        using var f = new Fixture();
        var records = new CountingRecords();
        using var journal = new DeliveryJournal(new byte[32], _ => { }, Assert.Fail, latestRecords: records);
        var header = new DeliveryHeader("agent:other", Guid.NewGuid().ToString("D"), null, f.Time.GetUtcNow(), "normal", 0);
        journal.Write("other", header, "", DeliveryState.Enqueued);
        var history = header with { Id = Guid.NewGuid().ToString("D") };
        journal.Write("history", history, "", DeliveryState.Enqueued);
        journal.Write("history", history, "", DeliveryState.Dropped);
        var lane = new DeliveryLaneScheduler(journal, new DeliveryGate(f.Time), _ => (false, true),
            (_, _, _) => throw new InvalidOperationException("read dispatched"), _ => Assert.Fail("read notified"), f.Time);

        var page = lane.ReadQueue(Id);

        Assert.Equal(0, page.Count);
        Assert.Empty(page.Messages);
        Assert.Null(page.Next);
        Assert.Equal(0, records.GlobalReads);
    }

    [Fact]
    public async Task A_discard_takes_a_reason_and_an_audit_row_before_it_reaches_the_lane()
    {
        using var f = new Fixture();
        f.CopilotSession(Id, 100); f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time);
        await source.RefreshAsync();
        var asked = new List<(string, string, string)>();
        var service = new SessionService(source, new MachineInfo("host", "Fixture", "windows", "test"))
        { QueueAction = (id, request, action) => { asked.Add((id, request, action)); return new QueueActionResult(QueueActionOutcome.Done); } };
        var message = Guid.NewGuid().ToString("D");
        var profile = Path.Combine(f.Root, "profile");
        var audit = new AgentAuditLog(profile, f.Time);
        Task<object?> Act(string action, string? reason, AgentAuditLog? log) => service.HandleAsync(new ReadChannel(), SessionQueueActions.Op,
            JsonSerializer.SerializeToElement(new { id = Id, request = message, action, reason }), null, log);
        await Assert.ThrowsAsync<ArgumentException>(() => Act("discard", " ", audit));
        await Assert.ThrowsAsync<ArgumentException>(() => Act("expedite", "now", audit));
        Assert.Equal(QueueActionOutcome.Refused, Assert.IsType<QueueActionResult>(await Act("discard", "stale", null)).Outcome);
        Assert.Empty(asked);
        Assert.Equal(QueueActionOutcome.Done, Assert.IsType<QueueActionResult>(await Act("discard", "stale", audit)).Outcome);
        Assert.Equal((Id, message, "discard"), Assert.Single(asked));
        var rows = GateAuditProjection.Load(profile).Rows.Where(r => r.Action == SessionQueueActions.Op).ToArray();
        Assert.Equal(["attempted", "done"], rows.Select(r => r.Outcome));
        Assert.All(rows, r => Assert.Equal(("person:local", message, Id, "discard: stale"), (r.Principal, r.Request, r.Target, r.Reason)));
        var hello = Assert.IsType<HelloResult>(await service.HandleAsync(new ReadChannel(), Ops.Hello, default));
        Assert.Contains(SessionQueueActions.DiscardCapability, hello.Capabilities);
        Assert.Contains(SessionQueueActions.PromoteCapability, hello.Capabilities);
        Assert.Contains(SessionQueueActions.DeliverCapability, hello.Capabilities);
        Assert.Equal(QueueActionOutcome.Done, Assert.IsType<QueueActionResult>(await Act("deliver", "batch", audit)).Outcome);
        Assert.Equal((Id, message, "deliver"), asked[^1]);
        Assert.Equal("deliver: batch", GateAuditProjection.Load(profile).Rows.Last(r => r.Action == SessionQueueActions.Op).Reason);
        Assert.Equal(QueueActionOutcome.Done, Assert.IsType<QueueActionResult>(await Act("promote", null, audit)).Outcome);
        Assert.Equal((Id, message, "promote"), asked[^1]);
        Assert.Equal("promote", GateAuditProjection.Load(profile).Rows.Last(r => r.Action == SessionQueueActions.Op).Reason);
    }

    sealed class CountingRecords : Dictionary<(string, string), DeliveryJournalRecord>,
        IDictionary<(string, string), DeliveryJournalRecord>
    {
        public int GlobalReads { get; private set; }
        ICollection<DeliveryJournalRecord> IDictionary<(string, string), DeliveryJournalRecord>.Values
        {
            get { GlobalReads++; return base.Values; }
        }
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

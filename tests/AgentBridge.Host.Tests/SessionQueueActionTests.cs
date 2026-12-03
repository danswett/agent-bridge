using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed class SessionQueueActionTests
{
    [Theory]
    [InlineData("discard", "discarded", false)]
    [InlineData("promote", "promoted", false)]
    [InlineData("deliverNow", "queued", false)]
    [InlineData("promote", "promoted", true)]
    [InlineData("deliverNow", "queued", true)]
    [InlineData("promote", "promoted", true, false)]
    [InlineData("deliverNow", "queued", true, false)]
    public async Task Person_actions_are_durable_idempotent_and_preserve_every_other_message(string action, string outcome, bool urgent, bool restart = true)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var f = new Fixture();
        var sender = new DeliverySender("agent", Owner: urgent);
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var expected = action == "discard" ? [ids[0], ids[2]] : urgent ? ids : [ids[1], ids[0], ids[2]];
        var replier = new Replier();
        var enabled = true;
        LaneComposition Open() => new(() => new AgentMessagingSettings { LaneDelivery = enabled }, () => enabled,
            new DeliveryGate(f.Time), replier, new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((false, true)), f.Time),
            f.Root, _ => { }, f.Time, recovery: _ => (() => true, () => false));
        if (action == "discard")
        {
            using var history = new DeliveryJournal(Path.Combine(f.Root, "diagnostics-journal.jsonl"), _ => { });
            history.DecidePriority(Guid.NewGuid(), "unrelated", sender, "priority history", new("fyi"), null, f.Time.GetUtcNow(), _ => true);
        }
        using (var original = Open())
        {
            Assert.Equal("unavailable", original.ActOnQueue("t", ids[1], action, "person", "duplicate").Outcome);
            foreach (var id in ids)
            {
                var saved = new DeliveryQueueItem(id, "t", "t", sender, "body " + id, "account",
                    new SessionProcess(42, DateTimeOffset.UnixEpoch), f.Time.GetUtcNow());
                original.Offer(id, "t", sender, saved.Body, () => true, durable: saved);
            }
            Assert.Equal("missing", original.ActOnQueue("other", ids[1], action, "person", "duplicate").Outcome);
            Assert.Equal(outcome, original.ActOnQueue("t", ids[1], action, "person", "duplicate").Outcome);
            Assert.DoesNotContain("duplicate", original.Status(ids[1], "t", sender)!.Reason ?? "");
            Assert.Equal(DeliveryOfferState.Refused, original.Offer(ids[1], "t", sender, "changed body", () => true).State);
            Assert.Equal(expected, original.ReadQueue("t").Messages.Select(m => Guid.Parse(m.Request)));
            var before = File.ReadAllBytes(Path.Combine(f.Root, "delivery.jsonl"));
            Assert.Equal(outcome, original.ActOnQueue("t", ids[1], action, "person", "changed reason").Outcome);
            Assert.Equal(before, File.ReadAllBytes(Path.Combine(f.Root, "delivery.jsonl")));
            enabled = false;
            Assert.Equal("unavailable", original.ActOnQueue("t", ids[0], action, "person", "duplicate").Outcome);
            enabled = true;
            if (!restart)
            {
                await original.Screens.RefreshAsync("t");
                Assert.Equal(LaneResult.HandedOff, await original.Resolve().Scheduler!.DeliverNextAsync("t"));
                Assert.Equal(LaneResult.Waiting, await original.Resolve().Scheduler!.DeliverNextAsync("t"));
                Assert.Equal(ids.Select(id => id.ToString("D")), DeliveryEnvelope.Parse("t",
                    Assert.Single(replier.Sent), (_, _, _) => true)
                    .Where(entry => entry.Header is not null).Select(entry => entry.Header!.Id));
                return;
            }
        }
        using var restarted = Open();
        var scheduler = restarted.Resolve().Scheduler!;
        var recoveredJournal = File.ReadAllBytes(Path.Combine(f.Root, "delivery.jsonl"));
        Assert.Equal(outcome, restarted.ActOnQueue("t", ids[1], action, "person", "changed reason").Outcome);
        Assert.Equal(recoveredJournal, File.ReadAllBytes(Path.Combine(f.Root, "delivery.jsonl")));
        Assert.Equal(expected, restarted.ReadQueue("t").Messages.Select(m => Guid.Parse(m.Request)));
        Assert.True(restarted.ReadQueue("t").Durable);
        if (action == "discard")
        {
            Assert.Equal(DeliveryOfferState.Discarded, restarted.Status(ids[1], "t", sender)!.State);
            Assert.Equal(DeliveryOfferState.Discarded, restarted.Offer(ids[1], "t", sender, "body " + ids[1], () => true).State);
        }
        else if (!urgent)
        {
            await restarted.Screens.RefreshAsync("t");
            Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync("t"));
            Assert.Equal("alreadyDelivered", restarted.ActOnQueue("t", ids[1], "discard", "person", "late").Outcome);
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync("t"));
            Assert.Single(replier.Sent);
        }
        var records = File.ReadLines(Path.Combine(f.Root, "delivery.jsonl"))
            .Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!).ToArray();
        var row = records.First(r => r.QueueActor is not null);
        Assert.Equal("person", row.QueueActor);
        Assert.Equal("duplicate", row.Reason);
        File.WriteAllLines(Path.Combine(f.Root, "delivery.jsonl"), records.Select(r =>
            JsonSerializer.Serialize(r.QueueActor is null ? r : r with { QueueActor = "forged" }, ProtocolJson.Options)));
        if (action == "discard")
        {
            using var refused = new DeliveryJournal(Path.Combine(f.Root, "diagnostics-journal.jsonl"), _ => { });
            Assert.Equal(DeliveryState.Unconfirmed, refused.State("t", ids[1].ToString("D")));
        }
        else { Assert.Throws<InvalidDataException>(() => new DeliveryJournal(Path.Combine(f.Root, "diagnostics-journal.jsonl"), _ => { })); }
    }

    [Fact]
    public async Task Invalid_requests_and_memory_only_or_uncertain_messages_cannot_be_changed()
    {
        using var f = new Fixture();
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time);
        var service = new SessionService(source, new("host", "Fixture", "windows", "test"));
        foreach (var data in new object[] {
            new { id = "t", request = Guid.NewGuid().ToString("D"), action = "discard" },
            new { id = "t", request = Guid.NewGuid().ToString("D"), action = "all" },
            new { id = "t", request = "bad", action = "promote" },
            new { id = "t", request = Guid.NewGuid().ToString("D"), action = "discard", reason = new string('x', 257) },
            new { id = "t", request = Guid.NewGuid().ToString("D"), action = "discard", reason = 1 } })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => service.HandleAsync(new TestChannel(),
                SessionQueueActions.Op, JsonSerializer.SerializeToElement(data)));
        }
        var fail = false;
        using var journal = new DeliveryJournal(new byte[32], _ => { if (fail) { throw new IOException("full"); } }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, new DeliveryGate(f.Time), _ => (true, true),
            (_, _, _) => Task.CompletedTask, _ => { }, f.Time);
        var id = Guid.NewGuid();
        scheduler.Enqueue("t", new("agent:user", id.ToString("D"), null, f.Time.GetUtcNow(), "normal", 0), "body", DeliveryClass.Agent);
        Assert.Equal("unavailable", scheduler.ActOnQueue("t", id, "discard", "person", "duplicate").Outcome);
        id = Guid.NewGuid(); fail = true;
        Assert.Throws<IOException>(() => scheduler.Enqueue("t", new("agent:user", id.ToString("D"), null, f.Time.GetUtcNow(), "normal", 0), "body", DeliveryClass.Agent));
        Assert.Equal("unavailable", scheduler.ActOnQueue("t", id, "discard", "person", "duplicate").Outcome);
    }

    [Theory]
    [InlineData("append", "discard")]
    [InlineData("append", "promote")]
    [InlineData("seal", "discard")]
    [InlineData("seal", "promote")]
    public void The_first_action_after_a_separate_priority_journal_failure_preserves_the_queue(string fault, string action)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var f = new Fixture();
        var failAppend = false;
        var head = Path.Combine(f.Root, "priority.head");
        using var journal = new DeliveryJournal(Path.Combine(f.Root, "diagnostics-journal.jsonl"), _ => { });
        using var priority = new DeliveryJournal(new byte[32], bytes =>
        {
            if (failAppend) { throw new IOException("priority append outage"); }
            using var stream = new FileStream(Path.Combine(f.Root, "priority.jsonl"), FileMode.Append, FileAccess.Write);
            stream.Write(bytes);
            stream.WriteByte((byte)'\n');
            stream.Flush(true);
        }, _ => { }, anchor: new DpapiPriorityAnchor(head));
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true }, () => true,
            new DeliveryGate(f.Time), new Replier(),
            new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((false, true)), f.Time), f.Root, _ => { }, f.Time,
            open: () => journal, openPriority: () => priority, recovery: _ => (() => true, () => false));
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            var saved = new DeliveryQueueItem(id, "t", "t", new("agent"), "body " + id, "account",
                new(42, DateTimeOffset.UnixEpoch), f.Time.GetUtcNow());
            Assert.Equal(DeliveryOfferState.Queued, lane.Offer(id, "t", saved.Sender, saved.Body, () => true, durable: saved).State);
        }
        var before = File.ReadAllBytes(Path.Combine(f.Root, "delivery.jsonl"));
        var order = lane.ReadQueue("t").Messages.Select(m => (m.Request, m.Priority)).ToArray();
        failAppend = fault == "append";
        using var blockedSeal = fault == "seal"
            ? new FileStream(head + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None) : null;
        Assert.Throws<IOException>(() => lane.ChangePriority("priority.issue",
            JsonSerializer.SerializeToElement(new { principal = "agent", hourly = 1, minutes = 1 }),
            () => "account", new(new string('a', 32), "profile"), () => true));
        Assert.True(priority.Uncertain);
        Assert.False(journal.Uncertain);
        var scheduler = lane.Resolve().Scheduler!;
        Assert.False(scheduler.Uncertain);
        var result = lane.ActOnQueue("t", ids[1], action, "person", "duplicate");
        Assert.Equal("unavailable", result.Outcome);
        Assert.Equal("delivery journal uncertain", result.Reason);
        Assert.True(scheduler.Uncertain);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(f.Root, "delivery.jsonl")));
        Assert.Equal(order, lane.ReadQueue("t").Messages.Select(m => (m.Request, m.Priority)));
    }

    sealed class TestChannel : AgentBridge.Transport.IProtocolChannel
    {
        public string PeerId => "person";
        public string PeerName => "Fixture";
        public string PeerKind => "app";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(1L);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discard_and_handoff_have_one_winner_without_replaying_text(bool handoffFirst)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var f = new Fixture();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var store = new DeliveryQueueStore(f.Root);
        var handedOff = 0;
        var scheduler = new DeliveryLaneScheduler(journal, new DeliveryGate(f.Time), _ => (true, true),
            (_, _, _) => throw new InvalidOperationException(), _ => { }, f.Time)
        {
            QueueStore = store,
            Dispatch = async (request, _) =>
            {
                if (handoffFirst) { request.HandoffText!(); handedOff++; }
                ready.SetResult(); await release.Task;
                if (!handoffFirst && request.StillCurrent!()) { request.HandoffText!(); handedOff++; }
                return new(AnswerOutcome.Delivered);
            },
        };
        var id = Guid.NewGuid();
        var saved = new DeliveryQueueItem(id, "t", "t", new("agent"), "body", "account",
            new(42, DateTimeOffset.UnixEpoch), f.Time.GetUtcNow());
        scheduler.Offer(id, "t", saved.Sender, saved.Body, () => true, durable: saved);
        var delivering = scheduler.DeliverNextAsync("t");
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(handoffFirst ? "alreadyHandedOff" : "discarded",
            scheduler.ActOnQueue("t", id, "discard", "person", "duplicate").Outcome);
        release.SetResult(); await delivering;
        Assert.Equal(handoffFirst ? 1 : 0, handedOff);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync("t"));
    }

    sealed class Replier : ISessionReplier
    {
        public readonly List<string> Sent = [];
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null,
            CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
        {
            if (request.StillCurrent!()) { Sent.Add(request.HandoffText!()); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); }
            return Task.FromResult(new ReplyResult(AnswerOutcome.Refused));
        }
    }
}

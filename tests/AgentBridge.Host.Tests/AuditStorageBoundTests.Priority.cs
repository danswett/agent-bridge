using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed partial class AuditStorageBoundTests
{
    [Fact]
    public void Stripped_priority_state_remains_inert_without_refusing_replay()
    {
        var records = new List<DeliveryJournalRecord>();
        using (var journal = new DeliveryJournal(new byte[32],
            bytes => records.Add(JsonSerializer.Deserialize<DeliveryJournalRecord>(bytes, ProtocolJson.Options)!), messages.Add))
        { journal.DecidePriority(Guid.NewGuid(), "target", new("agent"), "body", new("urgent", "fixture"), null, clock.GetUtcNow(), _ => true); }
        var stripped = JsonSerializer.SerializeToNode(records[^1], ProtocolJson.Options)!.AsObject();
        stripped.Remove("state");
        records[^1] = stripped.Deserialize<DeliveryJournalRecord>(ProtocolJson.Options)!;
        using var replayed = new DeliveryJournal(new byte[32], _ => { }, messages.Add, records, time: clock);
        Assert.Equal(DeliveryState.Unconfirmed, replayed.State(records[^1].Session, records[^1].Header.Id));
    }

    LaneComposition Lane(string folder) => new(() => new AgentMessagingSettings { LaneDelivery = true },
        () => true, new DeliveryGate(clock), new Replier(),
        new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), clock), folder, messages.Add, clock);

    sealed class Replier : ISessionReplier
    {
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null,
            CancellationToken cancellationToken = default, DeliveryWatch? watch = null) =>
            throw new InvalidOperationException("The retention fixture never dispatches.");
    }

    [WindowsFact("priority run keys use DPAPI")]
    public void Three_empty_composition_restarts_do_not_leave_three_priority_roots()
    {
        for (var restart = 0; restart < 3; restart++)
        {
            using var lane = Lane(root);
            Assert.Equal(LaneStatus.Ready, lane.Resolve().Status);
        }
        Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) { Skip = "priority run keys use DPAPI"; } }
    }

    [WindowsTheory]
    [InlineData(false), InlineData(true)]
    public void Brief_priority_lock_contention_does_not_make_the_journal_uncertain(bool duringAppend)
    {
        using var delivery = new DeliveryJournal(Path.Combine(root, "diagnostics-journal.jsonl"), messages.Add, clock);
        var priority = Directory.CreateDirectory(Path.Combine(root, "priority")).FullName;
        FileStream? held = null;
        var waits = 0;
        try
        {
            if (!duringAppend) { held = new(Path.Combine(priority, "runs.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            using var run = new PriorityRun(root, delivery, messages.Add, clock, _ => { waits++; held!.Dispose(); held = null; });
            if (duringAppend) { held = new(Path.Combine(priority, "runs.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            Assert.True(run.Journal.DecidePriority(Guid.NewGuid(), "target", new("agent"), "body",
                new("urgent", "fixture"), null, clock.GetUtcNow(), _ => true).Accepted);
            Assert.False(run.Journal.Uncertain);
            Assert.Equal(1, waits);
        }
        finally { held?.Dispose(); }
    }

    [WindowsFact("priority run keys use DPAPI")]
    public void Persistent_priority_lock_contention_is_bounded_and_preserves_every_durable_byte()
    {
        using var delivery = new DeliveryJournal(Path.Combine(root, "diagnostics-journal.jsonl"), messages.Add, clock);
        var waits = 0;
        using var run = new PriorityRun(root, delivery, messages.Add, clock, _ => waits++);
        run.Journal.DecidePriority(Guid.NewGuid(), "target", new("agent"), "body",
            new("urgent", "fixture"), null, clock.GetUtcNow(), _ => true);
        var priority = Path.Combine(root, "priority");
        var journal = Path.Combine(Assert.Single(Directory.GetDirectories(priority)), "delivery.jsonl");
        var before = File.ReadAllBytes(journal);
        using var held = new FileStream(Path.Combine(priority, "runs.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => run.Journal.DecidePriority(Guid.NewGuid(), "target", new("agent"), "body",
            new("urgent", "fixture"), null, clock.GetUtcNow(), _ => true));
        Assert.InRange(waits, 1, 1500);
        Assert.True(run.Journal.Uncertain);
        Assert.Equal(before, File.ReadAllBytes(journal));
    }

    [WindowsTheory]
    [InlineData("torn"), InlineData("corrupt"), InlineData("marker")]
    public void An_unreadable_predecessor_is_preserved_without_refusing_a_fresh_lane(string damage)
    {
        using (var lane = Lane(root))
        { Assert.Equal(DeliveryOfferState.Pending, lane.Offer(Guid.NewGuid(), "target", new("agent"), "body",
            () => true, priority: new("urgent", "fixture")).State); }
        var old = Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
        var journal = Path.Combine(old, "delivery.jsonl");
        if (damage == "marker" && OperatingSystem.IsWindows())
        { File.WriteAllBytes(Path.Combine(old, "retiring"), ProtectedData.Protect("another run"u8.ToArray(), null, DataProtectionScope.CurrentUser)); }
        else { File.AppendAllText(journal, damage == "torn" ? "{\"torn\":" : "{}\n"); }
        var before = File.ReadAllBytes(journal);
        using var fresh = Lane(root);
        Assert.Equal(LaneStatus.Ready, fresh.Resolve().Status);
        Assert.Equal(before, File.ReadAllBytes(journal));
        Assert.Contains(messages, m => m.StartsWith("priority run retained:", StringComparison.Ordinal));
    }

    [WindowsTheory]
    [InlineData("match"), InlineData("target"), InlineData("sender"), InlineData("ahead")]
    public void A_demoted_mailbox_request_retires_only_after_its_matching_authenticated_terminal(string mismatch)
    {
        using var delivery = new DeliveryJournal(Path.Combine(root, "diagnostics-journal.jsonl"), messages.Add, clock);
        var item = new DeliveryQueueItem(Guid.NewGuid(), "target", "target", new("agent"), "body", "account",
            new(42, clock.GetUtcNow()), clock.GetUtcNow());
        using (var run = new PriorityRun(root, delivery, messages.Add, clock))
        {
            Assert.Equal("normal", run.Journal.DecidePriority(item.Request, item.Target, item.Sender, item.Body,
                new("urgent", "fixture"), null, clock.GetUtcNow(), _ => true).Priority);
            if (mismatch == "ahead" && OperatingSystem.IsWindows())
            {
                var previous = Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
                var first = JsonSerializer.Deserialize<DeliveryJournalRecord>(File.ReadLines(Path.Combine(previous, "delivery.jsonl")).First(), ProtocolJson.Options)!;
                new DpapiPriorityAnchor(Path.Combine(previous, "delivery.head")).Store(JsonSerializer.SerializeToUtf8Bytes(new { n = 1, tail = first.Hmac }));
            }
            item = item with { Target = mismatch == "target" ? "other" : item.Target,
                Sender = mismatch == "sender" ? new("other") : item.Sender };
            delivery.Mailboxed(item, "agent", "normal", 100);
        }
        var retained = Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
        var head = File.ReadAllBytes(Path.Combine(retained, "delivery.head"));
        using (var pending = new PriorityRun(root, delivery, messages.Add, clock)) { Assert.True(Directory.Exists(retained)); }
        Assert.Equal(head, File.ReadAllBytes(Path.Combine(retained, "delivery.head")));
        delivery.CommitMailbox(item.Target, [new(item.Request, "read")]);
        using var settled = new PriorityRun(root, delivery, messages.Add, clock);
        Assert.Equal(mismatch is "target" or "sender", Directory.Exists(retained));
    }

    [WindowsTheory]
    [InlineData(false), InlineData(true)]
    public void Priority_evidence_survives_restart_until_its_delivery_is_authentically_settled(bool rejectedMailboxRow)
    {
        var request = Guid.NewGuid();
        using (var lane = Lane(root))
        {
            Assert.Equal(DeliveryOfferState.Pending, lane.Offer(request, "target", new("agent"),
                "fixture body", () => true, priority: new("urgent", "fixture")).State);
        }
        var retained = Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
        var bytes = File.ReadAllBytes(Path.Combine(retained, "delivery.jsonl"));
        using (var restarted = Lane(root))
        {
            Assert.Equal(LaneStatus.Ready, restarted.Resolve().Status);
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(retained, "delivery.jsonl")));
        }
        using (var delivery = new DeliveryJournal(Path.Combine(root, "diagnostics-journal.jsonl"), messages.Add, clock))
        {
            var row = delivery.Find(request)!;
            delivery.Write(row.Session, row.Header, "fixture body", DeliveryState.Dropped);
        }
        if (rejectedMailboxRow)
        {
            // Unauthentic mailbox evidence is rejected rather than made uncertain; the run must still be kept for review.
            var journal = Path.Combine(retained, "delivery.jsonl");
            var forged = JsonNode.Parse(File.ReadLines(journal).First())!.AsObject();
            forged["mailbox"] = new JsonObject { ["route"] = "mailbox" };
            File.AppendAllText(journal, forged.ToJsonString() + "\n");
            bytes = File.ReadAllBytes(journal);
        }
        using var settled = Lane(root);
        Assert.Equal(LaneStatus.Ready, settled.Resolve().Status);
        Assert.Equal(rejectedMailboxRow, Directory.Exists(retained));
        if (rejectedMailboxRow) { Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(retained, "delivery.jsonl"))); return; }
        Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
    }

    // #8104 review: inbox mail never reaches the delivery journal or the lane mailbox, so its decision's run must not wait on either.
    [WindowsFact("priority run keys use DPAPI")]
    public void An_inbox_priority_decision_lets_its_run_retire_and_a_retry_gets_the_same_decision()
    {
        var request = Guid.NewGuid();
        string retained;
        using (var lane = Lane(root))
        {
            var scheduler = lane.Resolve().Scheduler!;
            var first = scheduler.DecideInboxPriority(request, "target", new("agent"), "body", new("urgent", "fixture"), null);
            Assert.Equal(new PriorityDecision(true, "normal", "no-capability"), first);
            Assert.Equal(first, scheduler.DecideInboxPriority(request, "target", new("agent"), "body", new("urgent", "fixture"), null));
            retained = Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
        }
        using var restarted = Lane(root);
        Assert.Equal(LaneStatus.Ready, restarted.Resolve().Status);
        Assert.False(Directory.Exists(retained));
        Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
    }
}

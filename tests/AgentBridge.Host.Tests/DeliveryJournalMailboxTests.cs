using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Leaf 1 of the doorbell + mailbox design (docs/design/doorbell-mailbox-delivery.md, section 2): journal records.
public sealed class DeliveryJournalMailboxTests
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = [];

    DeliveryQueueItem Item(bool owner = false, string body = "private mailbox words") => new(Guid.NewGuid(), "s1", "s1",
        new("peer", Owner: owner), body, "account", new(42, time.GetUtcNow().AddHours(-1).AddTicks(1234567)), time.GetUtcNow());

    DeliveryJournal Journal(IEnumerable<byte[]>? replay = null, Action<byte[]>? append = null) => new(new byte[32], append ?? lines.Add, _ => { },
        replay?.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);

    static void Accept(DeliveryJournal journal, DeliveryQueueItem item, string senderClass = "agent", string priority = "normal") =>
        journal.Mailboxed(item, senderClass, priority, 100);

    static string[] States(DeliveryJournal journal) => journal.Mailbox("s1").Select(e => e.State).ToArray();

    static void Typed(DeliveryJournal journal, DeliveryQueueItem item) => journal.Write("s1", new DeliveryHeader(item.Sender.From,
        item.Request.ToString("D"), null, item.At, "normal", 0), item.Body, DeliveryState.Enqueued);

    [Fact]
    public void Acceptance_writes_an_authenticated_mailboxed_record_that_binds_the_offer_without_its_body()
    {
        using var journal = Journal();
        var agent = Item(); var owner = Item(owner: true);
        Accept(journal, agent, priority: "urgent"); Accept(journal, owner, "owner");
        Assert.True(journal.SameOffer(agent, "agent"));
        Assert.False(journal.SameOffer(agent with { Body = "other words" }, "agent"));
        Assert.False(journal.SameOffer(agent with { Account = "other" }, "agent"));
        Assert.False(journal.SameOffer(agent, "owner"));
        Assert.False(journal.SameOffer(agent with { Process = agent.Process with { Id = 43 } }, "agent"));
        Assert.False(journal.SameOffer(agent with { Process = agent.Process with { StartedAt = agent.Process.StartedAt!.Value.AddTicks(1) } }, "agent"));
        Assert.Null(journal.SameOffer(Item(), "agent"));
        Assert.Throws<InvalidOperationException>(() => Accept(journal, agent));
        Assert.Equal(2, lines.Count);
        var first = JsonDocument.Parse(lines[0]).RootElement;
        Assert.Equal(("mailboxed", "m1", "agent", "mailbox"), (first.GetProperty("state").GetString(),
            first.GetProperty("header").GetProperty("seq").GetString(), first.GetProperty("mailbox").GetProperty("class").GetString(),
            first.GetProperty("mailbox").GetProperty("route").GetString()));
        Assert.Equal(agent.Process.StartedAt!.Value.UtcTicks, first.GetProperty("mailbox").GetProperty("startedAt").GetInt64());
        Assert.All(lines, line => Assert.DoesNotContain("private mailbox words", Encoding.UTF8.GetString(line)));
        Assert.Equal([1L, 2L], journal.Mailbox("s1").Select(e => e.M));
        Assert.Throws<InvalidOperationException>(() => Typed(journal, agent));
    }

    [Fact]
    public void A_crash_inside_a_batch_applies_none_of_it_and_the_m_sequence_survives_restart()
    {
        var items = new[] { Item(), Item(), Item() };
        using (var journal = Journal())
        {
            foreach (var item in items) { Accept(journal, item); }
            journal.CommitMailbox("s1", [new(items[0].Request, "read"), new(items[1].Request, "dropped", "ttl")]);
        }
        Assert.Equal(7, lines.Count);
        for (var cut = 3; cut < lines.Count; cut++)
        {
            using var torn = Journal(lines.Take(cut).ToArray());
            Assert.Equal(["mailboxed", "mailboxed", "mailboxed"], States(torn));
        }
        using var reopened = Journal(lines.ToArray());
        Assert.Equal(["read", "dropped", "mailboxed"], States(reopened));
        Accept(reopened, Item());
        Assert.Equal(4, reopened.Mailbox("s1").Max(e => e.M));
    }

    [Fact]
    public void A_changed_record_is_held_out_and_a_failed_write_latches_the_journal_uncertain()
    {
        var a = Item();
        using (var journal = Journal()) { Accept(journal, a); journal.CommitMailbox("s1", [new(a.Request, "read")]); }
        byte[] Forge(int i, string from, string to) => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(lines[i]).Replace(from, to));
        using (var reopened = Journal([Forge(0, "\"agent\"", "\"owner\""), .. lines.Skip(1)]))
        {
            Assert.Empty(reopened.Mailbox("s1"));
            Assert.False(reopened.SameOffer(a, "agent"));
            Assert.Throws<InvalidOperationException>(() => Accept(reopened, a));
            Assert.Throws<InvalidOperationException>(() => Typed(reopened, a));
        }
        using (var reopened = Journal([lines[0], lines[1], Forge(2, "\"read\"", "\"reed\""), lines[3]]))
        {
            Assert.Equal(["held"], States(reopened));
            Assert.Throws<InvalidOperationException>(() => reopened.CommitMailbox("s1", [new(a.Request, "read")]));
        }
        var id = a.Request.ToString("D");
        using (var reopened = Journal([lines[0], lines[1], Forge(2, id, id.ToUpperInvariant()), lines[3]]))
        { Assert.Equal(["held"], States(reopened)); }
        using var failing = Journal(append: b => { lines.Add(b); throw new IOException("torn"); });
        Assert.Throws<IOException>(() => Accept(failing, Item()));
        Assert.True(failing.Uncertain);
        Assert.Throws<InvalidOperationException>(() => Accept(failing, Item()));
    }

    [Fact]
    public void A_damaged_uuid_cannot_hide_the_original_so_damaged_history_refuses_all_new_routes()
    {
        var a = Item(); var b = Item();
        using (var journal = Journal()) { Accept(journal, a); Accept(journal, b); }
        var forged = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(lines[0]).Replace(a.Request.ToString("D"), Guid.NewGuid().ToString("D")));
        using var reopened = Journal([forged, lines[1]]);
        Assert.False(reopened.SameOffer(a, "agent"));
        Assert.Throws<InvalidOperationException>(() => Accept(reopened, a));
        Assert.Throws<InvalidOperationException>(() => Typed(reopened, a));
        Assert.Throws<InvalidOperationException>(() => Accept(reopened, Item()));
        Assert.Equal(["held"], States(reopened));
        Assert.Throws<InvalidOperationException>(() => reopened.CommitMailbox("s1", [new(b.Request, "read")]));
    }

    [Fact]
    public void A_damaged_uuid_on_a_committed_read_cannot_revive_the_message_for_a_second_read()
    {
        var a = Item(); var b = Item();
        using (var journal = Journal()) { Accept(journal, a); Accept(journal, b); journal.CommitMailbox("s1", [new(a.Request, "read")]); }
        var forged = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(lines[3]).Replace(a.Request.ToString("D"), Guid.NewGuid().ToString("D")));
        using var reopened = Journal([.. lines.Take(3), forged, lines[4]]);
        Assert.Equal(["held", "held"], States(reopened));
        Assert.Throws<InvalidOperationException>(() => reopened.CommitMailbox("s1", [new(a.Request, "read")]));
        Assert.Throws<InvalidOperationException>(() => reopened.CommitMailbox("s1", [new(b.Request, "dropped", "purged")]));
    }

    [Fact]
    public void Owner_messages_never_expire_and_a_read_message_is_never_dropped_afterward()
    {
        using var journal = Journal();
        var owner = Item(owner: true); var notice = Item();
        Accept(journal, owner, "owner"); Accept(journal, notice, "system", "urgent");
        var before = lines.Count;
        Assert.Throws<InvalidOperationException>(() => journal.CommitMailbox("s1", [new(owner.Request, "dropped", "ttl")]));
        Assert.Equal(before, lines.Count);
        journal.CommitMailbox("s1", [new(notice.Request, "read")]);
        Assert.Throws<InvalidOperationException>(() => journal.CommitMailbox("s1", [new(notice.Request, "dropped", "ttl")]));
        Assert.Equal(["mailboxed", "read"], States(journal));
    }
}

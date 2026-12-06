using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Leaf 1 of the doorbell + mailbox design (docs/design/doorbell-mailbox-delivery.md, section 2).
public sealed class MailboxStoreTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-mailbox-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = [];
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];
    long free = 2L << 30;
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    DeliveryQueueItem Item(bool owner = false, string body = "private mailbox words") => new(Guid.NewGuid(), "s1", "s1",
        new("peer", Owner: owner), body, "account", new(42, time.GetUtcNow().AddHours(-1).AddTicks(1234567)), time.GetUtcNow());

    DeliveryJournal Journal(IEnumerable<byte[]>? replay = null) => new(new byte[32], lines.Add, _ => { },
        replay?.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);

    MailboxStore Store(DeliveryJournal journal, MailboxCaps? caps = null) => new(folder, journal,
        i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i, blobs.ContainsKey, id => blobs.Remove(id), () => free, _ => { }, time, caps);

    static string[] States(DeliveryJournal journal) => journal.Mailbox("s1").Select(e => e.State).ToArray();

    [Fact]
    public void Acceptance_flushes_the_payload_then_an_authenticated_mailboxed_record_and_a_private_index_cache()
    {
        using var journal = Journal(); var store = Store(journal);
        var agent = Item(); var owner = Item(owner: true);
        Assert.Equal(MailboxAdmission.Queued, store.Accept(agent, "agent", "urgent"));
        Assert.Equal(MailboxAdmission.Queued, store.Accept(owner, "owner", "normal"));
        Assert.Equal(MailboxAdmission.Known, store.Accept(agent, "agent", "urgent"));
        Assert.Throws<InvalidDataException>(() => store.Accept(agent with { Body = "other words" }, "agent", "urgent"));
        Assert.Throws<InvalidDataException>(() => store.Accept(agent with { Account = "other" }, "agent", "urgent"));
        Assert.Throws<ArgumentException>(() => store.Accept(Item(), "owner", "normal"));
        Assert.Throws<ArgumentException>(() => store.Accept(Item() with { Target = "..\\s2" }, "agent", "normal"));
        Assert.Equal(2, lines.Count);
        var first = JsonDocument.Parse(lines[0]).RootElement;
        Assert.Equal(("mailboxed", "m1", "agent", "mailbox"), (first.GetProperty("state").GetString(),
            first.GetProperty("header").GetProperty("seq").GetString(), first.GetProperty("mailbox").GetProperty("class").GetString(),
            first.GetProperty("mailbox").GetProperty("route").GetString()));
        Assert.Equal(agent.Process.StartedAt!.Value.UtcTicks, first.GetProperty("mailbox").GetProperty("startedAt").GetInt64());
        Assert.All(lines, line => Assert.DoesNotContain("private mailbox words", Encoding.UTF8.GetString(line)));
        Assert.Equal([1L, 2L], journal.Mailbox("s1").Select(e => e.M));
        Assert.Equal(2, blobs.Count);
        var index = Path.Combine(folder, "mailbox", "s1.json");
        Assert.True(PrivateFolder.IsPrivate(Path.GetDirectoryName(index)!));
        Assert.DoesNotContain("private mailbox words", File.ReadAllText(index));
        Assert.Throws<InvalidOperationException>(() => journal.Write("s1", new DeliveryHeader(agent.Sender.From,
            agent.Request.ToString("D"), null, agent.At, "normal", 0), agent.Body, DeliveryState.Enqueued));
    }

    [Fact]
    public void A_crash_inside_a_batch_applies_none_of_it_and_the_m_sequence_survives_restart()
    {
        var items = new[] { Item(), Item(), Item() };
        using (var journal = Journal())
        {
            var store = Store(journal);
            foreach (var item in items) { store.Accept(item, "agent", "normal"); }
            store.Commit("s1", [new(items[0].Request, "read"), new(items[1].Request, "dropped", "ttl")]);
        }
        Assert.Equal(7, lines.Count);
        for (var cut = 3; cut < lines.Count; cut++)
        {
            using var torn = Journal(lines.Take(cut).ToArray());
            Assert.Equal(["mailboxed", "mailboxed", "mailboxed"], States(torn));
        }
        using var reopened = Journal(lines.ToArray());
        Assert.Equal(["read", "dropped", "mailboxed"], States(reopened));
        Assert.Equal(MailboxAdmission.Queued, Store(reopened).Accept(Item(), "agent", "normal"));
        Assert.Equal(4, reopened.Mailbox("s1").Max(e => e.M));
    }

    [Fact]
    public void A_changed_record_is_held_out_and_a_failed_write_latches_the_journal_uncertain()
    {
        using (var journal = Journal()) { Store(journal).Accept(Item(), "agent", "normal"); }
        var forged = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(lines[0]).Replace("\"agent\"", "\"owner\""));
        Assert.NotEqual(lines[0], forged);
        using var reopened = Journal([forged]);
        Assert.Empty(reopened.Mailbox("s1"));
        using var failing = new DeliveryJournal(new byte[32], _ => throw new IOException("torn"), _ => { }, null, time: time);
        Assert.Throws<IOException>(() => Store(failing).Accept(Item(), "agent", "normal"));
        Assert.True(failing.Uncertain);
        Assert.Throws<InvalidOperationException>(() => Store(failing).Accept(Item(), "agent", "normal"));
    }

    [Fact]
    public void Owner_offers_use_the_reserve_while_agent_and_system_offers_are_refused_storeFull_and_old_read_blobs_trim_first()
    {
        using var journal = Journal();
        var a = Item(); var b = Item(); var owner = Item(owner: true); var unit = MailboxStore.Charge(a);
        var store = Store(journal, new MailboxCaps(2 * unit + 64, unit + 64, 0));
        Assert.Equal(MailboxAdmission.Queued, store.Accept(a, "agent", "normal"));
        Assert.Equal(MailboxAdmission.Queued, store.Accept(b, "agent", "normal"));
        Assert.Equal(MailboxAdmission.StoreFull, store.Accept(Item(), "agent", "urgent"));
        Assert.Equal(MailboxAdmission.StoreFull, store.Accept(Item(), "system", "normal"));
        Assert.Equal(MailboxAdmission.Queued, store.Accept(owner, "owner", "normal"));
        Assert.Equal(MailboxAdmission.StoreFull, store.Accept(Item(owner: true), "owner", "normal"));
        store.Commit("s1", [new(a.Request, "read"), new(b.Request, "read")]);
        var next = Item();
        Assert.Equal(MailboxAdmission.Queued, store.Accept(next, "agent", "normal"));
        Assert.Equal(new[] { owner.Request, next.Request }.Order(), blobs.Keys.Order());
        Assert.Equal(["read", "read", "mailboxed", "mailboxed"], States(journal));
    }

    [Fact]
    public void Read_blobs_stay_retained_for_seven_days_and_every_offer_is_refused_under_the_disk_floor()
    {
        using var journal = Journal(); var store = Store(journal);
        var a = Item(); store.Accept(a, "agent", "normal");
        store.Commit("s1", [new(a.Request, "read")]);
        time.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1)); store.Trim();
        Assert.True(blobs.ContainsKey(a.Request));
        time.Advance(TimeSpan.FromSeconds(1)); store.Trim();
        Assert.False(blobs.ContainsKey(a.Request));
        Assert.Equal("read", Assert.Single(journal.Mailbox("s1")).State);
        free = (1L << 30) - 1; var count = lines.Count;
        Assert.Equal(MailboxAdmission.LowDisk, store.Accept(Item(owner: true), "owner", "urgent"));
        Assert.Equal(count, lines.Count);
        Assert.Empty(blobs);
    }

    [Fact]
    public void Owner_messages_never_expire_and_a_read_message_is_never_dropped_afterward()
    {
        using var journal = Journal(); var store = Store(journal);
        var owner = Item(owner: true); var notice = Item(body: new string('x', 4096));
        store.Accept(owner, "owner", "normal"); store.Accept(notice, "system", "urgent");
        var before = lines.Count;
        Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(owner.Request, "dropped", "ttl")]));
        Assert.Equal(before, lines.Count);
        store.Commit("s1", [new(notice.Request, "read")]);
        Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(notice.Request, "dropped", "ttl")]));
        Assert.Equal(["mailboxed", "read"], States(journal));
        Assert.True(blobs.ContainsKey(notice.Request));
    }

    [Fact]
    public void A_stale_or_damaged_index_is_rebuilt_from_the_journal_and_never_trusted()
    {
        var a = Item();
        using (var journal = Journal()) { Store(journal).Accept(a, "agent", "normal"); }
        var index = Path.Combine(folder, "mailbox", "s1.json");
        var good = File.ReadAllText(index);
        File.WriteAllText(index, "[]");
        using var reopened = Journal(lines.ToArray());
        Store(reopened);
        Assert.Equal(good, File.ReadAllText(index));
        Assert.Contains(a.Request.ToString("D"), good);
    }
}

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

    DeliveryQueueItem Item(bool owner = false) => new(Guid.NewGuid(), "s1", "s1",
        new("peer", Owner: owner), "private mailbox words", "account", new(42, time.GetUtcNow().AddHours(-1).AddTicks(1234567)), time.GetUtcNow());

    DeliveryJournal Journal(IEnumerable<byte[]>? replay = null, Action<byte[]>? append = null) => new(new byte[32], append ?? lines.Add, _ => { },
        replay?.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);

    MailboxStore Store(DeliveryJournal journal, MailboxCaps? caps = null) => new(folder, journal,
        i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i, blobs.ContainsKey, id => blobs.Remove(id), () => free, _ => { }, time, caps);

    static string[] States(DeliveryJournal journal) => journal.Mailbox("s1").Select(e => e.State).ToArray();

    [Fact]
    public void Acceptance_flushes_the_payload_then_the_mailboxed_record_and_a_private_index_cache()
    {
        using var journal = Journal(); var store = Store(journal);
        var agent = Item(); var owner = Item(owner: true);
        Assert.Equal(MailboxAdmission.Queued, store.Accept(agent, "agent", "urgent"));
        Assert.Equal(MailboxAdmission.Queued, store.Accept(owner, "owner", "normal"));
        Assert.Equal(MailboxAdmission.Known, store.Accept(agent, "agent", "urgent"));
        Assert.Throws<InvalidDataException>(() => store.Accept(agent with { Body = "other words" }, "agent", "urgent"));
        Assert.Throws<ArgumentException>(() => store.Accept(Item(), "owner", "normal"));
        Assert.Throws<ArgumentException>(() => store.Accept(Item() with { Target = "..\\s2" }, "agent", "normal"));
        Assert.Equal((2, 2), (lines.Count, blobs.Count));
        var index = Path.Combine(folder, "mailbox", "s1.json");
        Assert.True(PrivateFolder.IsPrivate(Path.GetDirectoryName(index)!));
        Assert.DoesNotContain("private mailbox words", File.ReadAllText(index));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(folder, "mailbox"), "*.pending"));
    }

    [Fact]
    public void A_failed_acceptance_append_keeps_a_payload_that_may_have_landed_and_restart_reclaims_one_that_did_not()
    {
        var landed = Item() with { Target = "s2" }; var lost = Item();
        using (var failing = Journal(append: b => { lines.Add(b); throw new IOException("torn"); }))
        {
            var store = Store(failing);
            Assert.Throws<IOException>(() => store.Accept(landed, "agent", "normal"));
            Assert.True(failing.Uncertain);
            Assert.Throws<InvalidOperationException>(() => store.Accept(Item(), "agent", "normal"));
        }
        using (var failing = Journal(lines.ToArray(), _ => throw new IOException("torn")))
        { Assert.Throws<IOException>(() => Store(failing).Accept(lost, "agent", "normal")); }
        // Restart reclaims the payload whose acceptance never landed, so no uncounted blob outlives it.
        using var restarted = Journal(lines.ToArray()); Store(restarted);
        Assert.Equal((true, false), (blobs.ContainsKey(landed.Request), blobs.ContainsKey(lost.Request)));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(folder, "mailbox"), "*.pending"));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_held_payload_from_damaged_acceptance_history_is_kept_and_new_agent_offers_are_refused_as_damaged_after_restart(bool appendThrew)
    {
        var first = Item();
        var caps = new MailboxCaps(MailboxStore.Charge(first), 0, 0);
        using (var journal = Journal(append: b => { lines.Add(b); if (appendThrew) { throw new IOException("torn"); } }))
        {
            var store = Store(journal, caps);
            if (appendThrew) { Assert.Throws<IOException>(() => store.Accept(first, "agent", "normal")); }
            else { Assert.Equal(MailboxAdmission.Queued, store.Accept(first, "agent", "normal")); }
        }
        var forged = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(lines[0]).Replace("\"agent\"", "\"owner\""));
        using var restarted = Journal([forged]);
        var count = lines.Count;
        Assert.Equal(MailboxAdmission.Damaged, Store(restarted, caps).Accept(Item(), "agent", "normal"));
        Assert.Equal((count, true, 1), (lines.Count, blobs.ContainsKey(first.Request), blobs.Count));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(folder, "mailbox"), "*.pending"));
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

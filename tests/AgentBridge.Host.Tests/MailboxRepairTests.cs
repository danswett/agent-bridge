using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5895: the person's repair of damaged mailbox history (docs/design/doorbell-mailbox-delivery.md, section 2).
public sealed class MailboxRepairTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-mbrepair-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = [];
    readonly List<string> log = [];
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    DeliveryQueueItem Item(string target = "s1", bool owner = false) => new(Guid.NewGuid(), target, target,
        new("peer", Owner: owner), "private mailbox words", "account", new(42, time.GetUtcNow().AddHours(-1)), time.GetUtcNow());

    DeliveryJournal Journal(IEnumerable<byte[]>? replay = null, Action<byte[]>? append = null) => new(new byte[32], append ?? lines.Add, log.Add,
        replay?.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);

    MailboxStore Store(DeliveryJournal journal) => new(folder, journal,
        i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i, blobs.ContainsKey, id => blobs.Remove(id), () => 2L << 30, log.Add, time);

    static string[] States(DeliveryJournal journal, string session) => journal.Mailbox(session).Select(e => e.State).ToArray();

    static byte[] Forge(byte[] line) => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(line).Replace("\"agent\"", "\"owner\""));

    static void Typed(DeliveryJournal journal, DeliveryQueueItem item) => journal.Write(item.Target, new DeliveryHeader(item.Sender.From,
        item.Request.ToString("D"), null, item.At, "normal", 0), item.Body, DeliveryState.Enqueued);

    // s1's acceptance is damaged (its session and UUID are unauthenticated); s2's intact entry is held.
    byte[][] Damaged(out DeliveryQueueItem held)
    {
        held = Item("s2");
        using (var journal = Journal()) { var store = Store(journal); store.Accept(Item(), "agent", "normal"); store.Accept(held, "agent", "normal"); }
        return [Forge(lines[0]), lines[1]];
    }

    [Fact]
    public void Damaged_history_refuses_new_routes_as_mailbox_damaged_but_owner_words_are_admitted_and_survive_restart()
    {
        var history = Damaged(out _);
        var owner = Item(owner: true);
        using (var reopened = Journal(history))
        {
            var store = Store(reopened);
            Assert.Equal(MailboxAdmission.Damaged, store.Accept(Item(), "agent", "normal"));
            Assert.Equal(MailboxAdmission.Damaged, store.Accept(Item("s2"), "system", "urgent"));
            Assert.Contains(log, l => l.Contains("reason=mailbox-damaged"));
            Assert.DoesNotContain(log, l => l.Contains("storeFull"));
            Assert.Throws<InvalidOperationException>(() => Typed(reopened, Item()));
            Assert.Equal(MailboxAdmission.Queued, store.Accept(owner, "owner", "normal"));
            Assert.Equal(MailboxAdmission.Known, store.Accept(owner, "owner", "normal"));
            Typed(reopened, Item(owner: true));
        }
        using var restarted = Journal([.. history, .. lines.Skip(2)]);
        Assert.Equal(["mailboxed"], States(restarted, "s1"));
        Assert.Equal(["held"], States(restarted, "s2"));
        Assert.True(restarted.MailboxDamaged("s1"));
        Assert.Equal(MailboxAdmission.Damaged, Store(restarted).Accept(Item(), "agent", "normal"));
    }

    [Fact]
    public void A_repair_keeps_the_session_quarantine_and_resumes_its_new_routes_through_restart_while_others_stay_damaged()
    {
        var history = Damaged(out var held);
        var after = Item("s2");
        using (var reopened = Journal(history))
        {
            var store = Store(reopened);
            Assert.True(store.Repair("s2"));
            Assert.False(store.Repair("s2"));
            Assert.Contains(log, l => l.Contains("mailbox repair: session=s2"));
            Assert.Equal(MailboxAdmission.Queued, store.Accept(after, "agent", "normal"));
            Assert.Equal(MailboxAdmission.Damaged, store.Accept(held, "agent", "normal"));
            Assert.Equal(MailboxAdmission.Damaged, store.Accept(Item(), "agent", "normal"));
            Typed(reopened, Item("s2"));
            Assert.Throws<InvalidOperationException>(() => Typed(reopened, Item()));
            Assert.Equal(["held", "mailboxed"], States(reopened, "s2"));
        }
        var repaired = lines.Skip(2).ToArray();
        using (var restarted = Journal([.. history, .. repaired]))
        {
            Assert.Equal(["held", "mailboxed"], States(restarted, "s2"));
            Assert.False(restarted.MailboxDamaged("s2"));
            Assert.True(restarted.MailboxDamaged("s1"));
            Assert.Equal(MailboxAdmission.Queued, Store(restarted).Accept(Item("s2"), "agent", "normal"));
        }
        // Damage the repair never saw voids it: the entry it let in is held and the session refuses again.
        using var redamaged = Journal([.. history, .. repaired, Forge(history[1])]);
        Assert.Equal(["held", "held"], States(redamaged, "s2"));
        Assert.True(redamaged.MailboxDamaged("s2"));
        // A repair replayed after damage it never saw is void as well.
        using (var reordered = Journal([.. history, Forge(history[1]), .. repaired])) { Assert.True(reordered.MailboxDamaged("s2")); }
        // Restoring the repaired line and damaging another keeps the count, never the repair.
        using var swapped = Journal([lines[0], Forge(history[1]), .. repaired]);
        Assert.True(swapped.MailboxDamaged("s2"));
        Assert.Equal(["held"], States(swapped, "s2"));
    }

    [Fact]
    public void A_repair_needs_damage_a_valid_session_and_a_certain_journal_and_a_failed_write_latches_it_uncertain()
    {
        using (var intact = Journal()) { Assert.False(Store(intact).Repair("s1")); }
        Assert.Empty(lines);
        var history = Damaged(out _);
        using (var reopened = Journal(history)) { Assert.Throws<ArgumentException>(() => Store(reopened).Repair("..\\s1")); }
        using var failing = Journal(history, _ => throw new IOException("torn"));
        var store = Store(failing);
        Assert.Throws<IOException>(() => store.Repair("s1"));
        Assert.True(failing.Uncertain);
        Assert.Throws<InvalidOperationException>(() => store.Repair("s1"));
        Assert.True(failing.MailboxDamaged("s1"));
    }
}

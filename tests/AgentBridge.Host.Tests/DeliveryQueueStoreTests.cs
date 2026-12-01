using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed class DeliveryQueueStoreTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-queue-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    static DeliveryQueueItem Item() => new(Guid.NewGuid(), "target", "target", new("sender"),
        "private queued words", "account", new(42, DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch);
    static void Enqueue(DeliveryJournal journal, DeliveryHeader header, DeliveryQueueItem item) =>
        journal.Write(item.Target, header, item.Body, DeliveryState.Enqueued, payloadBinding: journal.BindPayload(item));

    [Fact]
    public void Flushed_payload_reopens_protected_and_is_bound_to_the_same_UUID_and_offer()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var item = Item() with { At = DateTimeOffset.UnixEpoch.AddTicks(1), Process = new(42, DateTimeOffset.UnixEpoch.AddTicks(1234567)) };
        var store = new DeliveryQueueStore(folder);
        Assert.True(store.Save(item)); Assert.True(store.Save(item with { At = item.At.AddMinutes(1) }));
        var bytes = File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(folder, "delivery-queue"))));
        Assert.DoesNotContain(item.Body, Encoding.UTF8.GetString(bytes));
        Assert.Equal(item, Assert.Single(new DeliveryQueueStore(folder).ReadAll(Assert.Fail)));
        Assert.False(store.Save(item with { Body = "different" }));
        store.Remove(item.Request);
        Assert.Empty(store.ReadAll(Assert.Fail));
    }

    [Fact]
    public void Recovery_cleans_only_unpublished_temps_and_preserves_a_live_writer_and_unknown_names()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var store = new DeliveryQueueStore(folder); var item = Item(); store.Save(item);
        var root = Path.Combine(folder, "delivery-queue");
        var orphan = Path.Combine(root, $"{Guid.NewGuid():N}.bin.{Guid.NewGuid():N}.tmp");
        var active = Path.Combine(root, $"{Guid.NewGuid():N}.bin.{Guid.NewGuid():N}.tmp");
        var unknown = Path.Combine(root, "unowned.tmp");
        File.WriteAllBytes(orphan, [1, 2, 3]); File.WriteAllBytes(unknown, [4, 5, 6]);
        List<string> logs = [];
        using (var writer = new FileStream(active, FileMode.CreateNew, FileAccess.Write, FileShare.Delete))
        {
            writer.Write([7, 8, 9]);
            Assert.Equal(item, Assert.Single(new DeliveryQueueStore(folder).ReadAll(logs.Add)));
            Assert.False(File.Exists(orphan));
            Assert.True(File.Exists(active)); Assert.True(File.Exists(unknown));
            Assert.Contains(logs, line => line.Contains("staging cleanup", StringComparison.Ordinal));
        }
        Assert.Equal(item, Assert.Single(store.ReadAll(Assert.Fail)));
        Assert.False(File.Exists(active)); Assert.True(File.Exists(unknown));
    }

    [Fact]
    public void Publication_failure_preserves_a_racing_UUID_and_cannot_acknowledge_or_enqueue_an_offer()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        List<string> logs = []; var item = Item(); byte[] competing = [4, 5, 6];
        var store = new DeliveryQueueStore(folder)
        {
            BeforePublish = (temp, destination) =>
            {
                Assert.Empty(new DeliveryQueueStore(folder).ReadAll(logs.Add));
                Assert.True(File.Exists(temp));
                File.WriteAllBytes(destination, competing);
            },
        };
        using var journal = new DeliveryJournal(new byte[32], _ => { }, Assert.Fail);
        var gate = new DeliveryGate(TimeProvider.System);
        var scheduler = new DeliveryLaneScheduler(journal, gate, _ => (false, true),
            (_, _, _) => throw new InvalidOperationException("No keys may be submitted."),
            _ => Assert.Fail("No delivery notice expected."), TimeProvider.System)
        { QueueStore = store, Dispatch = (_, _) => throw new InvalidOperationException("No dispatch expected.") };
        var error = Assert.Throws<IOException>(() => scheduler.Offer(item.Request, item.Target, item.Sender, item.Body,
            () => true, durable: item));
        Assert.IsType<System.ComponentModel.Win32Exception>(error.InnerException);
        Assert.Null(journal.Find(item.Request)); Assert.Empty(scheduler.PendingTargets());
        Assert.Equal(DeliveryOfferState.Refused, scheduler.Query(item.Request, item.Target, item.Sender).State);
        var root = Path.Combine(folder, "delivery-queue");
        Assert.Equal(competing, File.ReadAllBytes(Path.Combine(root, item.Request.ToString("N") + ".bin")));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        Assert.Contains(logs, line => line.Contains("staging cleanup", StringComparison.Ordinal));
    }

    [Fact]
    public void Write_through_publication_and_recovery_support_long_Unicode_profile_paths()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var nested = Path.Combine(folder, new string('p', 100), "\u6d4b\u8bd5-" + new string('q', 100), new string('r', 60));
        var store = new DeliveryQueueStore(nested); var item = Item();
        Assert.True(store.Save(item));
        Assert.Equal(item, Assert.Single(new DeliveryQueueStore(nested).ReadAll(Assert.Fail)));
        Assert.Empty(Directory.GetFiles(Path.Combine(nested, "delivery-queue"), "*.tmp"));
    }

    [Fact]
    public void Terminal_retirement_requires_the_exact_body_sender_target_and_flushed_final_evidence_after_restart()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var item = Item(); var store = new DeliveryQueueStore(folder); store.Save(item);
        List<byte[]> lines = [];
        using (var journal = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            var header = new DeliveryHeader(item.Sender.From, item.Request.ToString("D"), null, item.At, "normal", 0);
            Enqueue(journal, header, item);
            header = journal.ReserveHandoff(item.Target, header, item.Body, 'q');
            journal.Write(item.Target, header, item.Body, DeliveryState.Delivered);
        }
        var records = lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!).ToArray();
        using var reopened = new DeliveryJournal(new byte[32], _ => { }, _ => { }, records);
        store.Retire(reopened, "other", item.Request, item.Sender.From, item.Body, Assert.Fail);
        store.Retire(reopened, item.Target, item.Request, "agent:other", item.Body, Assert.Fail);
        store.Retire(reopened, item.Target, item.Request, item.Sender.From, "changed", Assert.Fail);
        Assert.Equal(item, Assert.Single(store.ReadAll(Assert.Fail)));
        store.Remove(item.Request);
        var changed = item with { Account = "different" }; store.Save(changed); List<string> logs = [];
        store.Retire(reopened, item.Target, item.Request, item.Sender.From, item.Body, logs.Add);
        Assert.Equal(changed, Assert.Single(store.ReadAll(Assert.Fail))); Assert.Single(logs);
        store.Remove(item.Request); store.Save(item);
        store.Retire(reopened, item.Target, item.Request, item.Sender.From, item.Body, Assert.Fail);
        Assert.Empty(store.ReadAll(Assert.Fail));
        Assert.False(reopened.RecoverPending(item.Target, item.Request, item.Body, out _));
    }

    [Theory]
    [InlineData(DeliveryState.Enqueued, false)]
    [InlineData(DeliveryState.Handoff, false)]
    [InlineData(DeliveryState.Unconfirmed, false)]
    [InlineData(DeliveryState.Dropped, true)]
    [InlineData(DeliveryState.Delivered, true)]
    [InlineData(DeliveryState.Acked, true)]
    public void Retirement_removes_only_proven_terminal_payloads(DeliveryState state, bool retired)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var item = Item(); var store = new DeliveryQueueStore(folder); store.Save(item);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, Assert.Fail);
        var header = new DeliveryHeader(item.Sender.From, item.Request.ToString("D"), null, item.At, "normal", 0);
        Enqueue(journal, header, item);
        if (state is not (DeliveryState.Enqueued or DeliveryState.Dropped))
        { header = journal.ReserveHandoff(item.Target, header, item.Body, 'q'); }
        if (state == DeliveryState.Acked) { journal.Write(item.Target, header, item.Body, DeliveryState.Delivered); }
        if (state is not (DeliveryState.Enqueued or DeliveryState.Handoff)) { journal.Write(item.Target, header, item.Body, state); }
        store.Retire(journal, item.Target, item.Request, item.Sender.From, item.Body, Assert.Fail);
        Assert.Equal(retired ? 0 : 1, store.ReadAll(Assert.Fail).Length);
    }

    [Fact]
    public void Startup_retires_a_proven_drop_left_after_a_crash_without_requesting_new_delivery_authority()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var item = Item(); var store = new DeliveryQueueStore(folder); store.Save(item); List<byte[]> lines = [];
        using (var journal = new DeliveryJournal(new byte[32], lines.Add, Assert.Fail))
        {
            var header = new DeliveryHeader(item.Sender.From, item.Request.ToString("D"), null, item.At, "normal", 0);
            Enqueue(journal, header, item);
            journal.Write(item.Target, header, item.Body, DeliveryState.Dropped, reason: "revoked authority");
        }
        var records = lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!).ToArray();
        using var reopened = new DeliveryJournal(new byte[32], _ => { }, _ => { }, records);
        var scheduler = new DeliveryLaneScheduler(reopened, new(TimeProvider.System), _ => (false, true),
            (_, _, _) => throw new InvalidOperationException("No terminal payload may be submitted."),
            _ => Assert.Fail("No new delivery notice expected."), TimeProvider.System)
        { QueueStore = store, PayloadLog = Assert.Fail };
        scheduler.Restore(store.ReadAll(Assert.Fail),
            _ => throw new InvalidOperationException("No terminal payload may request delivery authority."));
        Assert.Empty(store.ReadAll(Assert.Fail)); Assert.Empty(scheduler.PendingTargets());
    }

    [Fact]
    public void A_failed_final_flush_keeps_the_payload_and_a_failed_delete_logs_without_rewriting_delivery()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var item = Item(); var store = new DeliveryQueueStore(folder); store.Save(item);
        var fail = false; List<string> logs = [];
        using var journal = new DeliveryJournal(new byte[32], _ => { if (fail) { throw new IOException("full"); } }, logs.Add);
        var header = new DeliveryHeader(item.Sender.From, item.Request.ToString("D"), null, item.At, "normal", 0);
        Enqueue(journal, header, item);
        header = journal.ReserveHandoff(item.Target, header, item.Body, 'q');
        fail = true;
        Assert.Equal(DeliveryState.Unconfirmed, journal.Write(item.Target, header, item.Body, DeliveryState.Delivered));
        store.Retire(journal, item.Target, item.Request, item.Sender.From, item.Body, logs.Add);
        Assert.Equal(item, Assert.Single(store.ReadAll(Assert.Fail)));
        using var certain = new DeliveryJournal(new byte[32], _ => { }, Assert.Fail);
        header = header with { Seq = null };
        Enqueue(certain, header, item);
        header = certain.ReserveHandoff(item.Target, header, item.Body, 'q');
        certain.Write(item.Target, header, item.Body, DeliveryState.Delivered);
        using (var held = File.Open(Path.Combine(folder, "delivery-queue", item.Request.ToString("N") + ".bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
        { store.Retire(certain, item.Target, item.Request, item.Sender.From, item.Body, logs.Add); }
        Assert.Contains(logs, line => line.Contains("cleanup failed", StringComparison.Ordinal));
        Assert.Equal(DeliveryState.Delivered, certain.State(item.Target, header.Id));
        Assert.Equal(item, Assert.Single(store.ReadAll(Assert.Fail)));
        store.Retire(certain, item.Target, item.Request, item.Sender.From, item.Body, Assert.Fail);
        Assert.Empty(store.ReadAll(Assert.Fail));
    }

    [Fact]
    public void A_damaged_payload_never_becomes_a_deliverable_record()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var item = Item(); var store = new DeliveryQueueStore(folder); store.Save(item);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(folder, "delivery-queue")));
        File.WriteAllBytes(file, [1, 2, 3]);
        Assert.False(store.Save(item));
        var good = Item(); store.Save(good); List<string> logs = []; List<Guid> unavailable = [];
        Assert.Equal(good, Assert.Single(new DeliveryQueueStore(folder).ReadAll(logs.Add, unavailable.Add)));
        Assert.Equal([item.Request], unavailable); Assert.Single(logs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_authenticated_never_handed_off_payloads_resume_after_restart(bool handoff)
    {
        var item = Item(); var lines = new List<byte[]>();
        var header = new DeliveryHeader(item.Sender.From, item.Request.ToString("D"), null, item.At, "normal", 0);
        using (var journal = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            journal.Write(item.Target, header, item.Body, DeliveryState.Enqueued);
            if (handoff) { journal.ReserveHandoff(item.Target, header, item.Body, 'q'); }
        }
        var records = lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!).ToArray();
        using var reopened = new DeliveryJournal(new byte[32], _ => { }, _ => { }, records);
        Assert.False(reopened.RecoverPending(item.Target, item.Request, "tampered", out _));
        Assert.False(reopened.RecoverPending("other", item.Request, item.Body, out _));
        Assert.Equal(!handoff, reopened.RecoverPending(item.Target, item.Request, item.Body, out var recovered));
        Assert.Equal(handoff ? DeliveryState.Unconfirmed : DeliveryState.Enqueued, reopened.State(item.Target, header.Id));
        if (!handoff)
        {
            Assert.NotNull(recovered);
            Assert.False(reopened.RecoverPending(item.Target, item.Request, item.Body, out _));
            Assert.Equal("q1", reopened.ReserveHandoff(item.Target, recovered, item.Body, 'q').Seq);
        }
    }

    [Fact]
    public void A_durable_payload_without_an_enqueue_record_or_after_a_proven_drop_is_not_recovered()
    {
        var item = Item(); var lines = new List<byte[]>();
        using (var journal = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            Assert.False(journal.RecoverPending(item.Target, item.Request, item.Body, out _));
            var header = new DeliveryHeader(item.Sender.From, item.Request.ToString("D"), null, item.At, "normal", 0);
            journal.Write(item.Target, header, item.Body, DeliveryState.Enqueued);
            journal.Write(item.Target, header, item.Body, DeliveryState.Dropped, reason: "revoked authority");
        }
        var records = lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!).ToArray();
        using var reopened = new DeliveryJournal(new byte[32], _ => { }, _ => { }, records);
        Assert.False(reopened.RecoverPending(item.Target, item.Request, item.Body, out _));
    }
}

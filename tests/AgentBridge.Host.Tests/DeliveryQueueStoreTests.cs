using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

public sealed class DeliveryQueueStoreTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-queue-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    static DeliveryQueueItem Item() => new(Guid.NewGuid(), "target", "target", new("sender"),
        "private queued words", "account", new(42, DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch);

    [Fact]
    public void An_absent_payload_is_no_match_not_an_unavailable_payload_alarm()
    {
        var store = new DeliveryQueueStore(folder);
        Assert.Null(store.Find(Guid.NewGuid(), Assert.Fail));
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replayed_enqueue_or_demotion_cannot_resurrect_a_dropped_payload(bool demoted)
    {
        var item = Item(); var lines = new List<byte[]>();
        var header = new DeliveryHeader(item.Sender.From, item.Request.ToString("D"), null, item.At, "normal", 0);
        using (var journal = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        {
            journal.Write(item.Target, header, item.Body, DeliveryState.Enqueued);
            journal.Write(item.Target, header, item.Body, DeliveryState.Demoted, reason: "priority lapsed");
            journal.Write(item.Target, header, item.Body, DeliveryState.Dropped, reason: "revoked authority");
        }
        var records = lines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!).ToArray();
        using var reopened = new DeliveryJournal(new byte[32], _ => { }, _ => { },
            [records[0], records[2], records[demoted ? 1 : 0]]);
        Assert.False(reopened.RecoverPending(item.Target, item.Request, item.Body, out var recovered));
        Assert.Null(recovered);
        Assert.Equal(DeliveryState.Dropped, reopened.State(item.Target, header.Id));
    }
}

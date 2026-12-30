using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Xunit;

public sealed class DeliveryQueueStoreTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-queue-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    static DeliveryQueueItem Item() => new(Guid.NewGuid(), "target", "target", new("sender"),
        "private queued words", "account", new(42, DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch);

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

    // #6809 A2: queued is durable only after the write-through, no-replace rename. Save and the mailbox publish both use it,
    // and a failed publish saves nothing and files no mail, so no durable queued can follow.
    [Fact]
    public void Save_and_the_mailbox_publish_through_the_durable_rename_and_fail_closed()
    {
        const string session = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
        var item = Item() with { Target = session, Address = session };
        List<string> published = [];
        DeliveryQueueStore.PublishOverride.Value = (_, path) => { published.Add(Path.GetFileName(path)); return false; };
        try
        {
            var store = new DeliveryQueueStore(folder);
            if (!OperatingSystem.IsWindows()) { Assert.Throws<PlatformNotSupportedException>(() => store.Save(item)); Assert.Empty(published); return; }
            Assert.Throws<IOException>(() => store.Save(item));
            using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
            Assert.Throws<IOException>(() => new MailboxStore(folder, journal, store, _ => { }).Accept(item, "agent", "normal"));
            Assert.False(journal.MailboxOwns(item.Request));
            Assert.Equal(Enumerable.Repeat(item.Request.ToString("N") + ".bin", 2), published);
            Assert.Empty(Directory.GetFiles(Path.Combine(folder, "delivery-queue")));
        }
        finally { DeliveryQueueStore.PublishOverride.Value = null; }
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

    // The host start's cache warm: a missing queue, or a payload another handle holds, never throws, and a stopping pump ends it.
    [Fact]
    public void Prefetch_reads_past_a_held_or_missing_payload_and_stops_when_asked()
    {
        DeliveryQueueStore.Prefetch(folder, () => throw new InvalidOperationException("nothing to read"));
        var queue = PrivateFolder.Ensure(Path.Combine(folder, "delivery-queue"));
        for (var i = 0; i < 3; i++) { File.WriteAllBytes(Path.Combine(queue, Guid.NewGuid().ToString("N") + ".bin"), new byte[40_000]); }
        var asked = 0;
        using (new FileStream(Directory.GetFiles(queue)[1], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        { DeliveryQueueStore.Prefetch(folder, () => { asked++; return false; }); }
        Assert.Equal(3, asked);
        asked = 0;
        DeliveryQueueStore.Prefetch(folder, () => ++asked > 1);
        Assert.Equal(2, asked);
    }

    // Copilot r5050836777, r5050836804: the warm runs before PrivateFolder.Ensure, so it reads only a queue Ensure would take as it is,
    // and no payload recovery would refuse for its size.
    [Fact]
    public void Prefetch_reads_nothing_through_a_shared_or_linked_queue_nor_a_payload_recovery_refuses()
    {
        var queue = Directory.CreateDirectory(Path.Combine(PrivateFolder.Ensure(folder), "delivery-queue")).FullName;
        File.WriteAllBytes(Path.Combine(queue, Guid.NewGuid().ToString("N") + ".bin"), new byte[40_000]);
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(queue, (UnixFileMode)0b111_101_101); }
        else { var acl = new DirectoryInfo(queue).GetAccessControl(); acl.AddAccessRule(new(new SecurityIdentifier("S-1-1-0"), FileSystemRights.Read, AccessControlType.Allow)); new DirectoryInfo(queue).SetAccessControl(acl); }
        Assert.False(PrivateFolder.IsPrivate(queue));
        Assert.Equal(0, DeliveryQueueStore.Prefetch(folder, () => false));
        PrivateFolder.Ensure(queue);
        File.WriteAllBytes(Path.Combine(queue, Guid.NewGuid().ToString("N") + ".bin"), new byte[128 * 1024 + 4097]);
        File.WriteAllBytes(Path.Combine(queue, Guid.NewGuid().ToString("N") + ".bin"), []);
        Assert.Equal(1, DeliveryQueueStore.Prefetch(folder, () => false));
        var outside = PrivateFolder.Ensure(Path.Combine(folder, "outside"));
        File.WriteAllBytes(Path.Combine(outside, Guid.NewGuid().ToString("N") + ".bin"), new byte[40_000]);
        Directory.Delete(queue, true);
        // Off Windows IsPrivate follows the link to its private target, so only the link check refuses it there.
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(queue, outside); }
        else { using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", queue, outside]) { CreateNoWindow = true, RedirectStandardOutput = true })!; link.WaitForExit(); }
        Assert.True(new DirectoryInfo(queue).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(0, DeliveryQueueStore.Prefetch(folder, () => false));
        Directory.Delete(queue);
    }
}

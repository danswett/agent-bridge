using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using AgentBridge.FeedbackEnvelope;
using Microsoft.Extensions.Time.Testing;
using NSec.Cryptography;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class RecoveryReportStoreTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-custody-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-12-10T20:00:00Z"));
    readonly Key key = Key.Create(KeyAgreementAlgorithm.X25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
    string Queue => Path.Combine(folder, RecoveryReportStore.DirectoryName);
    RecoveryReportStore Store() => new(folder, clock);
    FeedbackSender Sender(Uplink uplink) => new(uplink, new("test", key.PublicKey.Export(KeyBlobFormat.RawPublicKey)), clock);
    static async Task<FeedbackBundle> Read(RecoveryReportStore store) =>
        Assert.IsType<FeedbackGatherResult.Ready>(await store.GatherAsync(new(), null, default)).Bundle;
    RecoveryCustodyOutcome Capture(RecoveryReportStore store, string name = "fixture") =>
        store.Capture(new(true, "1.2.3", clock.GetUtcNow(), "System.InvalidOperationException"), Path.Combine(folder, $"run-marker.{name}.json"));
    sealed class Uplink : IFeedbackUplink
    {
        public long MaxBytes => 8 * 1024 * 1024;
        public bool SlotFails, AckLost;
        public int Slots;
        public readonly List<byte[]> Uploaded = [];
        public Task<string> RequestSlotAsync(long bytes, CancellationToken ct)
        {
            Slots++;
            return SlotFails ? Task.FromException<string>(new IOException("synthetic offline")) : Task.FromResult("/feedback/test");
        }
        public Task UploadAsync(string url, byte[] bytes, CancellationToken ct)
        {
            Uploaded.Add(bytes);
            return AckLost ? Task.FromException(new IOException("synthetic lost acknowledgment")) : Task.CompletedTask;
        }
    }
    [Fact]
    public async Task Startup_stores_before_consuming_and_repeating_an_interrupted_handoff_keeps_the_same_private_payload()
    {
        var token = "gh" + "p_" + new string('x', 36);
        const string message = "private conversation", user = "private-person", session = "private-session", title = "private title";
        var path = @"C:\Users\" + user + @"\secret.txt";
        using (var crashed = RunMarker.Start(folder, "1.2.3", clock))
        {
            crashed.RecordHang(42, TimeSpan.FromSeconds(15), [token, message, path, session, title]);
            crashed.RecordCrash(new InvalidOperationException(message));
        }
        var marker = Assert.Single(Directory.GetFiles(folder, "run-marker*.json"));
        byte[]? persisted = null;
        RunMarker.WriteFileOverride = (_, _) =>
        {
            Assert.True(File.Exists(marker));
            persisted = File.ReadAllBytes(Assert.Single(Directory.GetFiles(Queue, "*.pending")));
            throw new IOException("synthetic death after transfer");
        };
        try { Assert.Throws<IOException>(() => RunMarker.Start(folder, "1.2.4", clock)); }
        finally { RunMarker.WriteFileOverride = null; }
        Assert.True(File.Exists(marker));
        using var restarted = RunMarker.Start(folder, "1.2.4", clock);
        var store = Store();
        var bundle = await Read(store);
        Assert.Equal(persisted, bundle.CanonicalBytes.ToArray());
        foreach (var excluded in new[] { token, message, path, user, session, title, "LastLogLines", "ThreadId", "StackTrace" })
        {
            Assert.DoesNotContain(excluded, bundle.Text, StringComparison.OrdinalIgnoreCase);
        }
        var uplink = new Uplink();
        Assert.IsType<FeedbackSendResult.Sent>(await store.Wrap(Sender(uplink)).SendAsync(bundle, default));
        var envelope = Assert.Single(uplink.Uploaded);
        Assert.Equal(bundle.BundleId, FeedbackEnvelopeV1.Parse(envelope).BundleId.ToArray());
        Assert.Equal(persisted, FeedbackEnvelopeV1.Open(envelope, key.Export(KeyBlobFormat.RawPrivateKey)));
        Assert.Empty(Directory.GetFiles(Queue, "*.pending"));
        restarted.Complete();
    }

    [Fact]
    public async Task A_proven_unsent_failure_retries_only_on_a_later_launch_with_the_same_id_and_is_deleted_only_after_acceptance()
    {
        var store = Store();
        Capture(store);
        Assert.Equal(RecoveryCustodyOutcome.AlreadyStored, Capture(store));
        var bundle = await Read(store);
        var uplink = new Uplink { SlotFails = true };
        Assert.IsType<FeedbackSendResult.Failed>(await store.Wrap(Sender(uplink)).SendAsync(bundle, default));
        Assert.Single(Directory.GetFiles(Queue, "*.pending"));
        await store.Wrap(Sender(uplink)).SendAsync(bundle, default);
        Assert.Equal(1, uplink.Slots);
        store = Store();
        var retry = await Read(store);
        Assert.Equal(bundle.BundleId, retry.BundleId);
        Assert.Equal(bundle.CanonicalBytes.ToArray(), retry.CanonicalBytes.ToArray());
        uplink.SlotFails = false;
        var sender = store.Wrap(Sender(uplink));
        Assert.IsType<FeedbackSendResult.Sent>(await sender.SendAsync(retry, default));
        await sender.SendAsync(retry, default);
        Assert.Single(uplink.Uploaded);
        Assert.False(Store().HasReports);
    }

    [Fact]
    public async Task A_declined_report_is_discarded_so_no_later_launch_offers_it()
    {
        var store = Store();
        Capture(store);
        var bundle = await Read(store);
        Assert.False(store.Discard(new FeedbackBundle(bundle.CanonicalBytes.ToArray(), new byte[16], bundle.CreatedAt, [])));
        Assert.True(Store().HasReports);
        Assert.True(store.Discard(bundle));
        Assert.False(Store().HasReports);
        Assert.Empty(Directory.GetFiles(Queue, "*.pending"));
        Assert.False(store.Discard(bundle));
    }

    [Fact]
    public async Task Lost_acceptance_is_retained_and_never_automatically_replayed_even_after_relaunch()
    {
        var store = Store();
        Capture(store);
        var bundle = await Read(store);
        var uplink = new Uplink { AckLost = true };
        var result = Assert.IsType<FeedbackSendResult.Failed>(await store.Wrap(Sender(uplink)).SendAsync(bundle, default));
        Assert.Equal(FeedbackFailureReason.Unconfirmed, result.Reason);
        Assert.Equal(FeedbackRetry.Never, result.Retry);
        Assert.Single(Directory.GetFiles(Queue, "*.uncertain"));
        store = Store();
        Assert.False(store.HasReports);
        Assert.IsType<FeedbackGatherResult.Refused>(await store.GatherAsync(new(), null, default));
        await store.Wrap(Sender(uplink)).SendAsync(bundle, default);
        Assert.Single(uplink.Uploaded);
    }

    [Fact]
    public async Task The_oldest_report_is_evicted_and_corrupt_oversized_or_unreadable_entries_do_not_block_later_reports()
    {
        var store = Store();
        for (var i = 0; i <= RecoveryReportStore.MaxCount; i++)
        {
            Assert.Equal(i == RecoveryReportStore.MaxCount ? RecoveryCustodyOutcome.Evicted : RecoveryCustodyOutcome.Stored, Capture(store, i.ToString()));
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        var files = Directory.GetFiles(Queue, "*.pending");
        Assert.Equal(RecoveryReportStore.MaxCount, files.Length);
        Assert.True(files.Sum(f => new FileInfo(f).Length) <= RecoveryReportStore.MaxBytes);
        Assert.Equal(clock.GetUtcNow().AddMinutes(-3), (await Read(store)).CreatedAt);
        List<RecoveryCustodyOutcome> outcomes = [];
        store.Report = outcomes.Add;
        File.WriteAllText(Path.Combine(Queue, "corrupt.pending"), "{bad");
        File.WriteAllBytes(Path.Combine(Queue, "oversized.pending"), new byte[RecoveryReportStore.MaxReportBytes + 1]);
        Assert.NotNull(await Read(store));
        Assert.Contains(RecoveryCustodyOutcome.CorruptDiscarded, outcomes);
        outcomes.Clear();
        var locked = files[0];
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.NotNull(await Read(store));
            Assert.DoesNotContain(RecoveryCustodyOutcome.CorruptDiscarded, outcomes);
            Assert.Equal(RecoveryCustodyOutcome.Unavailable, Capture(store, "blocked"));
            Assert.Equal(files.Order(), Directory.GetFiles(Queue, "*.pending").Order());
        }
    }

    [Fact]
    public async Task A_report_cannot_upload_until_its_original_marker_is_consumed()
    {
        Directory.CreateDirectory(folder);
        var marker = Path.Combine(folder, "run-marker.fixture.json");
        File.WriteAllText(marker, "{}");
        var store = Store();
        Capture(store);
        Assert.IsType<FeedbackGatherResult.Refused>(await store.GatherAsync(new(), null, default));
        File.Delete(marker);
        Assert.NotNull(await Read(store));
    }

    [Fact]
    public void A_failed_custody_transfer_preserves_the_original_marker()
    {
        using (var crashed = RunMarker.Start(folder, "1.2.3", clock)) { crashed.RecordCrash(new InvalidOperationException()); }
        var marker = Assert.Single(Directory.GetFiles(folder, "run-marker*.json"));
        var before = File.ReadAllBytes(marker);
        File.WriteAllText(Queue, "synthetic unavailable directory");
        using var restarted = RunMarker.Start(folder, "1.2.4", clock);
        Assert.True(restarted.Previous.Unclean);
        Assert.Contains("Recovery report: Unavailable", restarted.RecoveryWarnings);
        Assert.Equal(before, File.ReadAllBytes(marker));
        restarted.RecordCrash(new InvalidOperationException());
        Assert.Equal(2, Directory.GetFiles(folder, "run-marker*.json").Length);
        restarted.Complete();
        Assert.True(File.Exists(marker));
    }

    public void Dispose()
    {
        RunMarker.WriteFileOverride = null;
        key.Dispose();
        if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); }
    }
}

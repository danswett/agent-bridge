using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.App.Core.Feedback;

public enum RecoveryCustodyOutcome { Stored, AlreadyStored, Evicted, CorruptDiscarded, Unavailable }

public sealed class RecoveryReportStore : IFeedbackBundleSource
{
    public const string DirectoryName = "recovery-reports";
    public const int MaxCount = 3, MaxReportBytes = 16 * 1024, MaxBytes = MaxCount * MaxReportBytes;
    readonly string markers, directory;
    readonly TimeProvider clock;
    readonly HashSet<string> attempted = [];
    public Action<RecoveryCustodyOutcome>? Report { get; set; }
    public RecoveryReportStore(string markerDirectory, TimeProvider? clock = null)
    {
        markers = markerDirectory;
        directory = Path.Combine(markers, DirectoryName);
        this.clock = clock ?? TimeProvider.System;
    }

    public bool HasReports
    {
        get
        {
            try { using var lease = Take(); return ReadEntries().Any(e => Eligible(e.Path)); }
            catch (Exception e) when (StorageError(e)) { Signal(RecoveryCustodyOutcome.Unavailable); return false; }
        }
    }

    public RecoveryCustodyOutcome Capture(PreviousRun run, string marker)
    {
        try
        {
            using var lease = Take();
            var entries = ReadEntries(capturing: true);
            var name = Identity(marker);
            if (entries.Any(e => Path.GetFileNameWithoutExtension(e.Path) == name)) { return RecoveryCustodyOutcome.AlreadyStored; }
            if (RecoveryFeedback.Build(run, clock.GetUtcNow()) is not FeedbackGatherResult.Ready { Bundle: var bundle }
                || bundle.Length > MaxReportBytes) { return Signal(RecoveryCustodyOutcome.Unavailable); }
            var evicted = entries.Count >= MaxCount;
            if (evicted) { File.Delete(entries[0].Path); Signal(RecoveryCustodyOutcome.Evicted); }
            Save(Path.Combine(directory, name + ".pending"), bundle.CanonicalBytes.Span);
            return evicted ? RecoveryCustodyOutcome.Evicted : RecoveryCustodyOutcome.Stored;
        }
        catch (Exception e) when (StorageError(e)) { return Signal(RecoveryCustodyOutcome.Unavailable); }
    }

    public IFeedbackSender Wrap(FeedbackSender sender) => new CustodySender(this, sender);

    // A report the person chose not to send (automatic crash reports off, #742): removed, so no later start offers it.
    public bool Discard(FeedbackBundle bundle)
    {
        try
        {
            using var lease = Take();
            var entry = ReadEntries().FirstOrDefault(e => e.Bundle.BundleId.AsSpan().SequenceEqual(bundle.BundleId) && Eligible(e.Path));
            if (entry.Bundle is null) { return false; }
            File.Delete(entry.Path);
            return true;
        }
        catch (Exception e) when (StorageError(e)) { Signal(RecoveryCustodyOutcome.Unavailable); return false; }
    }
    sealed class CustodySender(RecoveryReportStore store, FeedbackSender sender) : IFeedbackSender
    {
        public Task<FeedbackSendResult> SendAsync(FeedbackBundle bundle, CancellationToken ct) => store.SendAsync(sender, bundle, ct);
    }

    public Task<FeedbackGatherResult> GatherAsync(FeedbackRequest request, IProgress<FeedbackGatherStage>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var lease = Take();
            var entry = ReadEntries().FirstOrDefault(e => Eligible(e.Path));
            if (entry.Bundle is not null) { return Task.FromResult<FeedbackGatherResult>(new FeedbackGatherResult.Ready(entry.Bundle)); }
        }
        catch (Exception e) when (StorageError(e)) { Signal(RecoveryCustodyOutcome.Unavailable); }
        return Task.FromResult<FeedbackGatherResult>(new FeedbackGatherResult.Refused(FeedbackRefusalReason.RecoveryUnavailable));
    }

    async Task<FeedbackSendResult> SendAsync(FeedbackSender sender, FeedbackBundle bundle, CancellationToken ct)
    {
        try
        {
            using var lease = Take();
            var entry = ReadEntries().FirstOrDefault(e => e.Bundle.BundleId.AsSpan().SequenceEqual(bundle.BundleId) && Eligible(e.Path));
            if (entry.Bundle is null || !attempted.Add(entry.Path)) { return Unconfirmed(); }
            var uncertain = Path.ChangeExtension(entry.Path, ".uncertain");
            // Process death from here onwards is uncertain, even if network entry never happens.
            File.Move(entry.Path, uncertain);
            var attempt = await sender.SendTrackedAsync(entry.Bundle, ct).ConfigureAwait(false);
            if (attempt.Result is FeedbackSendResult.Sent) { File.Delete(uncertain); return attempt.Result; }
            if (!attempt.UploadStarted)
            {
                File.Move(uncertain, entry.Path);
                return attempt.Result is FeedbackSendResult.Failed f ? f with { Retry = FeedbackRetry.Never } : attempt.Result;
            }
            return Unconfirmed();
        }
        catch (Exception e) when (StorageError(e)) { Signal(RecoveryCustodyOutcome.Unavailable); return Unconfirmed(); }
    }

    static FeedbackSendResult Unconfirmed() => new FeedbackSendResult.Failed(FeedbackFailureReason.Unconfirmed, FeedbackRetry.Never);
    bool Eligible(string path) => path.EndsWith(".pending", StringComparison.Ordinal) && !attempted.Contains(path)
        // A failed marker deletion must not let its later recovery duplicate an accepted report.
        && !Directory.EnumerateFiles(markers, "run-marker*.json").Any(m => Identity(m) == Path.GetFileNameWithoutExtension(path));
    static string Identity(string marker) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(marker))));

    FileStream Take()
    {
        Directory.CreateDirectory(directory);
        if (((File.GetAttributes(directory) | File.GetAttributes(markers)) & FileAttributes.ReparsePoint) != 0) { throw new IOException("Recovery storage is redirected."); }
        var lease = UserLock.TryTake(Path.Combine(directory, "custody.lock")) ?? throw new IOException("Recovery storage is busy.");
        try { foreach (var temp in Directory.EnumerateFiles(directory, "*.tmp")) { File.Delete(temp); } }
        catch { lease.Dispose(); throw; }
        return lease;
    }

    List<(string Path, FeedbackBundle Bundle)> ReadEntries(bool capturing = false)
    {
        List<(string Path, FeedbackBundle Bundle)> entries = [];
        foreach (var file in Directory.EnumerateFiles(directory).Where(f => Path.GetExtension(f) is ".pending" or ".uncertain"))
        {
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) { throw new JsonException(); }
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                var buffer = new byte[MaxReportBytes + 1];
                var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                if (count > MaxReportBytes) { throw new JsonException(); }
                using var doc = JsonDocument.Parse(buffer.AsMemory(0, count));
                var root = doc.RootElement;
                if (!RecoveryFeedback.IsAllowed(root)) { throw new JsonException(); }
                var idText = root.GetProperty("bundleId").GetString();
                var id = BlobFormat.FromBase64Url(idText);
                if (id is not { Length: 16 } || BlobFormat.Base64Url(id) != idText) { throw new JsonException(); }
                entries.Add((file, RecoveryFeedback.Restore(buffer[..count], id, root.GetProperty("createdAt").GetDateTimeOffset(),
                    frames: root.GetProperty("recovery").TryGetProperty("Frames", out _))));
            }
            catch (Exception e) when (StorageError(e)) { Signal(RecoveryCustodyOutcome.Unavailable); if (capturing) { throw; } }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                Signal(RecoveryCustodyOutcome.CorruptDiscarded);
                try { File.Delete(file); }
                catch (Exception error) when (StorageError(error)) { Signal(RecoveryCustodyOutcome.Unavailable); if (capturing) { throw; } }
            }
        }
        entries.Sort((a, b) => a.Bundle.CreatedAt.CompareTo(b.Bundle.CreatedAt));
        while (entries.Count > MaxCount) { File.Delete(entries[0].Path); entries.RemoveAt(0); Signal(RecoveryCustodyOutcome.Evicted); }
        return entries;
    }

    static void Save(string file, ReadOnlySpan<byte> bytes)
    {
        var temp = file + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, file);
        }
        finally { File.Delete(temp); }
    }
    RecoveryCustodyOutcome Signal(RecoveryCustodyOutcome outcome) { Report?.Invoke(outcome); return outcome; }
    static bool StorageError(Exception e) => e is IOException or UnauthorizedAccessException;
}

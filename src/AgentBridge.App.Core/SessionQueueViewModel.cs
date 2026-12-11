using System.Globalization;
using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public sealed record QueueMessageRow(string Sender, string QueuedTime, string Metadata, string Preview)
{
    public static QueueMessageRow From(PendingMessage message) => new(message.Sender,
        $"Queued {message.QueuedAt.ToLocalTime().ToString("G", CultureInfo.CurrentCulture)}",
        $"Age at snapshot: {message.AgeSeconds} seconds \u00b7 {message.Priority} \u00b7 {message.SizeBytes} bytes",
        message.Preview.Split(['\r', '\n'], 2)[0]);
}

public sealed class SessionQueueViewModel(
    Func<Task<SessionQueue?>> fetch, Func<bool>? current = null, Func<long>? connection = null,
    IUiDispatcher? dispatcher = null, Func<Task<string>>? resume = null, Func<string?>? parked = null) : Observable, IDisposable
{
    readonly IUiDispatcher ui = dispatcher ?? InlineDispatcher.Instance;
    bool attempted, disposed;
    readonly HashSet<object> railOwners = new(ReferenceEqualityComparer.Instance);
    Task? pending;
    long? snapshotConnection;
    SessionQueue? snapshot;
    public IReadOnlyList<QueueMessageRow> Messages { get; private set; } = [];
    public bool ShowBadge => !disposed && (current?.Invoke() ?? true) && snapshotConnection == Version && snapshot is { Available: true, Count: > 0 };
    public string Badge => ShowBadge ? snapshot!.Count.ToString(CultureInfo.CurrentCulture) : "";
    public string BadgeLabel => ShowBadge ? Words.Plural(snapshot!.Count, "queued message", "queued messages") : "";
    public string Note { get; private set; } = "Queue not loaded.";
    bool resuming;
    long resumeConnection;
    string? resumeReason;
    public string ParkReason => Current ? parked?.Invoke() ?? "" : "";
    public bool CanResume => Current && !resuming && resume is not null && ParkReason.Length > 0;
    public string ResumeNote { get; private set; } = "";
    public async Task ResumeAsync()
    {
        if (!CanResume) { return; }
        var version = resumeConnection = Version;
        resumeReason = ParkReason;
        ResumeNote = "";
        resuming = true; Raise(nameof(CanResume)); Raise(nameof(ResumeNote));
        try
        {
            var note = await resume!();
            ResumeNote = Current && Version == version ? note : "The connection changed. Refresh before retrying.";
            if (Current && Version == version) { await RefreshAsync(); }
        }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or OperationCanceledException or ObjectDisposedException or JsonException)
        { ResumeNote = $"Delivery not resumed: {e.Message}"; }
        finally { resuming = false; Raise(nameof(CanResume)); Raise(nameof(ResumeNote)); }
    }
    long Version => connection?.Invoke() ?? 0;
    bool Current => !disposed && (current?.Invoke() ?? true);
    public bool RailVisible
    {
        get => railOwners.Count > 0;
        set => SetRailVisible(this, value);
    }

    public void SetRailVisible(object owner, bool visible)
    {
        if (visible) { railOwners.Add(owner); _ = EnsureLoadedAsync(); }
        else { railOwners.Remove(owner); }
    }

    public Task EnsureLoadedAsync() => attempted ? pending ?? Task.CompletedTask : RefreshAsync();

    public Task RefreshAsync()
    {
        if (disposed) { return Task.CompletedTask; }
        if (!Current) { RefreshAvailability(); return Task.CompletedTask; }
        if (pending is { IsCompleted: false }) { return pending; }
        attempted = true;
        return pending = LoadAsync(Version);
    }

    async Task LoadAsync(long version)
    {
        SessionQueue? result = null;
        string? failure = null;
        try { result = await fetch().ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or OperationCanceledException or ObjectDisposedException or JsonException)
        { failure = "Couldn't load the queue. Refresh to retry."; }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(() =>
        {
            try
            {
                if (!disposed)
                {
                    snapshot = Current && Version == version && failure is null ? result : null;
                    snapshotConnection = Version;
                    attempted = Current && Version == version;
                    Messages = snapshot is { Available: true } s ? s.Messages.Select(QueueMessageRow.From).ToArray() : [];
                    Note = !Current || Version != version ? "Queue unavailable: the connection changed."
                        : failure ?? (snapshot is null ? "Queue not supported by this host."
                        : !snapshot.Available ? "Queue unavailable on this host."
                        : snapshot.Truncated ? $"{snapshot.Count} queued messages. Some entries were omitted."
                        : snapshot.Count == 0 ? "No queued messages in the host lane."
                        : Words.Plural(snapshot.Count, "queued message", "queued messages"));
                    pending = null;
                    RefreshAvailability();
                    RaiseAll();
                }
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        });
        await done.Task.ConfigureAwait(false);
    }

    public void RefreshAvailability()
    {
        if (ResumeNote.Length > 0 && (!Current || resumeConnection != Version || resumeReason != ParkReason))
        { ResumeNote = ""; Raise(nameof(ResumeNote)); }
        Raise(nameof(ParkReason)); Raise(nameof(CanResume));
        if (!Current || snapshotConnection != Version)
        {
            snapshot = null;
            snapshotConnection = Version;
            Messages = [];
            attempted = false;
            Note = "Queue unavailable: the session is not current or connected.";
            RaiseAll();
        }
        if (RailVisible && Current && !attempted) { _ = RefreshAsync(); }
    }

    public void Dispose()
    {
        disposed = true;
        RefreshAvailability();
    }
}

using System.Globalization;
using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public sealed record QueueMessageRow(string Sender, string QueuedTime, string Metadata, string Preview)
{
    // The host marks the owner's own messages; every other sender is the envelope's display text only.
    public string SenderLabel { get; init; } = "Sender (unverified)";
    // The queued item's id, which session.queue.action names; each flag is set when this host offers that action.
    public string Request { get; init; } = "";
    public bool Discardable { get; init; }
    public bool Promotable { get; init; }
    public bool Deliverable { get; init; }
    // ui.md §9.1 A1/A2: each row's Discard, Move to urgent and Deliver now name their row and take their AutomationId from the stable request id.
    public string DiscardName => $"Discard queued message from {Sender}, {QueuedTime}";
    public string DiscardId => $"DiscardQueueMessage-{Request}";
    public string PromoteName => $"Move queued message from {Sender}, {QueuedTime} to urgent";
    public string PromoteId => $"PromoteQueueMessage-{Request}";
    public string DeliverName => $"Deliver now: queued message from {Sender}, {QueuedTime} and every earlier one";
    public string DeliverId => $"DeliverQueueMessage-{Request}";

    public static QueueMessageRow From(PendingMessage message) => new(message.Sender,
        $"Queued {message.QueuedAt.ToLocalTime().ToString("G", CultureInfo.CurrentCulture)}",
        $"Age at snapshot: {message.AgeSeconds} seconds \u00b7 {message.Priority} \u00b7 {message.SizeBytes} bytes",
        message.Preview.Split(['\r', '\n'], 2)[0])
    { SenderLabel = message.Owner == true ? "Owner (verified by this host)" : "Sender (unverified)", Request = message.Request };
}

public enum QueueLevel { None, Healthy, BackingUp, Overloaded }

public sealed class SessionQueueViewModel(
    Func<Task<SessionQueue?>> fetch, Func<bool>? current = null, Func<long>? connection = null,
    IUiDispatcher? dispatcher = null) : Observable, IDisposable
{
    readonly IUiDispatcher ui = dispatcher ?? InlineDispatcher.Instance;
    bool attempted, disposed;
    readonly HashSet<object> railOwners = new(ReferenceEqualityComparer.Instance);
    Task? pending;
    long? snapshotConnection;
    SessionQueue? snapshot;
    IReadOnlyList<QueueMessageRow> messages = [];
    public IReadOnlyList<QueueMessageRow> Messages => messages;
    public bool ShowBadge => !disposed && (current?.Invoke() ?? true) && snapshotConnection == Version && snapshot is { Available: true, Count: > 0 };
    public string Badge => ShowBadge ? snapshot!.Count.ToString(CultureInfo.CurrentCulture) : "";
    public string BadgeLabel => BadgeLevel switch
    {
        QueueLevel.None => "",
        QueueLevel.BackingUp => $"{snapshot!.Count} waiting to be typed, backing up",
        QueueLevel.Overloaded => $"{snapshot!.Count} waiting to be typed, overloaded",
        _ => $"{snapshot!.Count} waiting to be typed",
    };
    // Mirrors the host's BacklogPolicySettings.Default (#4877): depth 5/15, oldest message 10/30 minutes.
    public QueueLevel BadgeLevel
    {
        get
        {
            if (!ShowBadge) return QueueLevel.None;
            var oldest = snapshot!.Messages.Count == 0 ? 0 : snapshot.Messages.Max(m => m.AgeSeconds);
            if (snapshot.Count >= 15 || oldest > 30 * 60) return QueueLevel.Overloaded;
            if (snapshot.Count >= 5 || oldest > 10 * 60) return QueueLevel.BackingUp;
            return QueueLevel.Healthy;
        }
    }
    public Tone BadgeTone => BadgeLevel switch
    {
        QueueLevel.BackingUp => Tone.Warn,
        QueueLevel.Overloaded => Tone.Bad,
        _ => Tone.None,
    };
    string note = "Queue not loaded.";
    public string Note => note;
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
                    messages = snapshot is { Available: true } s
                        ? s.Messages.Select(m => Offer(QueueMessageRow.From(m))).ToArray() : [];
                    note = !Current || Version != version ? "Queue unavailable: the connection changed."
                        : failure ?? (snapshot is null ? "Queue not supported by this host."
                        : !snapshot.Available ? "Queue unavailable on this host."
                        : snapshot.Truncated ? $"{snapshot.Count} waiting to be typed. Some entries were omitted."
                        : snapshot.Count == 0 ? "No queued messages in the host lane."
                        : $"{snapshot.Count} waiting to be typed");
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

    Func<QueueMessageRow, string, Task<QueueActionResult>>? discarder;
    Func<QueueMessageRow, string?, Task<QueueActionResult>>? promoter, deliverer;
    bool acting;
    const int MaxReason = 200;
    string actionStatus = "";
    Tone actionTone;
    public string ActionStatus => actionStatus;
    public Tone ActionTone => actionTone;

    // Set by the card from the host's sessions.queue.* capabilities; null hides that button on every row.
    public Func<QueueMessageRow, string, Task<QueueActionResult>>? Discarder
    {
        get => discarder;
        set { if (discarder != value) { discarder = value; Reoffer(); } }
    }
    public Func<QueueMessageRow, string?, Task<QueueActionResult>>? Promoter
    {
        get => promoter;
        set { if (promoter != value) { promoter = value; Reoffer(); } }
    }
    // Deliver now names the row the person picked: the host moves it and every message waiting before it to urgent.
    public Func<QueueMessageRow, string?, Task<QueueActionResult>>? Deliverer
    {
        get => deliverer;
        set { if (deliverer != value) { deliverer = value; Reoffer(); } }
    }

    QueueMessageRow Offer(QueueMessageRow m) =>
        m with { Discardable = discarder is not null, Promotable = promoter is not null, Deliverable = deliverer is not null };

    void Reoffer()
    {
        if (messages.Any(m => Offer(m) != m)) { messages = messages.Select(Offer).ToArray(); }
        RaiseAll();
    }

    sealed record Verb(string Name, string Not, string Progress, string Done);
    static readonly Verb Discard = new("discard", "Not discarded", "Discarding...", "Discarded: it will not be typed.");
    static readonly Verb Promote = new("promote", "Not promoted", "Promoting...", "Promoted: it is urgent now, typed next.");
    static readonly Verb Deliver = new("deliver now", "Not delivered now", "Delivering now...",
        "Delivering now: this message and every one waiting before it are urgent.");

    public Task<string> DiscardAsync(QueueMessageRow row, Func<Task<string?>> askReason) =>
        ActAsync(Discard, discarder is { } d ? (r, why) => d(r, why!) : null, row, askReason, reasonRequired: true);

    // Promote and deliver now take no reason; a cancelled confirm sends nothing.
    public Task<string> PromoteAsync(QueueMessageRow row, Func<Task<bool>> confirm) =>
        ActAsync(Promote, promoter, row, async () => await confirm().ConfigureAwait(false) ? "" : null, reasonRequired: false);

    public Task<string> DeliverAsync(QueueMessageRow row, Func<Task<bool>> confirm) =>
        ActAsync(Deliver, deliverer, row, async () => await confirm().ConfigureAwait(false) ? "" : null, reasonRequired: false);

    async Task<string> ActAsync(Verb verb, Func<QueueMessageRow, string?, Task<QueueActionResult>>? act, QueueMessageRow row,
        Func<Task<string?>> askReason, bool reasonRequired)
    {
        if (act is null) { return Say(Tone.Warn, $"{verb.Not}: this host has not offered {verb.Name}."); }
        if (acting) { return Say(Tone.Warn, $"{verb.Not}: a queue action is already being sent."); }
        acting = true;
        try
        {
            var asked = await askReason().ConfigureAwait(false);
            if (asked is null) { return Say(Tone.None, $"{verb.Not}."); }
            var reason = asked.Trim();
            if (reason.Length > MaxReason || (reasonRequired && reason.Length == 0))
            { return Say(Tone.Warn, $"{verb.Not}: give a reason of 1 to {MaxReason} characters."); }
            Say(Tone.Progress, verb.Progress);
            QueueActionResult result;
            try { result = await act(row, reason.Length == 0 ? null : reason).ConfigureAwait(false); }
            catch (HostErrorException e) { return Say(Tone.Bad, $"{verb.Not}: {e.Message.TrimEnd('.')}."); }
            catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or ObjectDisposedException or JsonException or MalformedRecordException)
            {
                await RereadAsync().ConfigureAwait(false);
                return Say(Tone.Warn, $"Not confirmed: {e.Message.TrimEnd('.')}. The queue was read again.");
            }
            switch (result.Outcome)
            {
                case QueueActionOutcome.Refused:
                    return Say(Tone.Warn, result.Reason is { Length: > 0 } why ? $"{verb.Not}: {why.TrimEnd('.')}." : $"{verb.Not}: the host refused.");
                case QueueActionOutcome.Done:
                    await RereadAsync().ConfigureAwait(false);
                    return Say(Tone.Ok, verb.Done);
                case QueueActionOutcome.Gone:
                    await RereadAsync().ConfigureAwait(false);
                    return Say(Tone.Ok, "Already gone: it was typed or removed first.");
                default:
                    await RereadAsync().ConfigureAwait(false);
                    return Say(Tone.Bad, $"Not confirmed: {(result.Reason is { Length: > 0 } r ? r.TrimEnd('.') : "the host failed")}. The queue was read again.");
            }
        }
        finally { acting = false; }
    }

    // A read already on its way may have started before the discard, so wait it out and read again.
    async Task RereadAsync()
    {
        while (pending is { IsCompleted: false } before) { await before.ConfigureAwait(false); }
        await RefreshAsync().ConfigureAwait(false);
    }

    string Say(Tone tone, string text)
    {
        ui.Post(() =>
        {
            if (Put(ref actionStatus, text) | Put(ref actionTone, tone))
            {
                Raise(nameof(ActionStatus));
                Raise(nameof(ActionTone));
            }
        });
        return text;
    }

    const string Unavailable = "Queue unavailable: the session is not current or connected.";

    public void RefreshAvailability()
    {
        // Reached from every list layout pass (SessionsPage.SyncQueueRows) while the session's host is away: a reset
        // already made raises nothing, as each raise gave the inspector's queue list a new source to lay out, and
        // that pass asked again, a layout cycle (0x802B0014) whenever a host left or reconnected. Each field is
        // reset and compared in one place (Put, not short-circuited), so the reset and its test cannot drift apart.
        if ((!Current || snapshotConnection != Version)
            && (Put(ref snapshot, null) | Put(ref snapshotConnection, Version) | Put(ref messages, [])
                | Put(ref attempted, false) | Put(ref note, Unavailable)))
        {
            RaiseAll();
        }
        if (RailVisible && Current && !attempted) { _ = RefreshAsync(); }
    }

    // Sets a field, saying whether it changed; raised once by the caller for them all.
    static bool Put<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) { return false; }
        field = value;
        return true;
    }

    public void Dispose()
    {
        disposed = true;
        RefreshAvailability();
    }
}

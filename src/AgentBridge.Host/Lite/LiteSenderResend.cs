namespace AgentBridge.Host.Lite;

// #6952 / §5a (docs/design/no-restart-update-architecture.md): resends the outbox's held items whose every attempt was proven never to
// have left this host (LiteSenderOutbox.Resendable), under the same request id, once their host is present again; the receiver dedups
// by request id and CustodialLiteLink settles or keeps the item exactly as for a first send. One item at a time; an item whose attempt
// may have left is never resent here (it keeps today's unconfirmed rule).
public sealed class LiteSenderResend(AgentLiteSender sender, Func<IEnumerable<LiteCustodyItem>> resendable, Action<string>? log = null, TimeProvider? time = null,
    Func<string, string, string, bool>? notify = null,
    Func<Guid, DateTimeOffset?>? idleSince = null, Action? reap = null)
{
    // #6854: longer than a receiver's rate window and its replay memory, so the next round is a fresh offer.
    public static readonly TimeSpan RefusedBackOff = TimeSpan.FromMinutes(3);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Func<string, string, string, bool>? tell = notify;
    // Items whose last resend was refused for a reason that may pass, and when they may go again. Touched only by the one loop.
    readonly Dictionary<Guid, DateTimeOffset> waiting = [];
    // #6854: notices for held messages this loop stopped resending, kept until the sending session's mailbox takes them.
    readonly List<(string Session, string Key, string Text)> untold = [];
    public const int UntoldCap = 64;
    readonly Func<Guid, DateTimeOffset?>? marked = idleSince;
    bool restarted = true;

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        sender.Observe();
        reap?.Invoke(); // #9847: archive aged items first, once the outbox nears full
        Tell();
        var sent = 0;
        var tried = new List<(LiteCustodyItem Item, LiteOutcome Outcome, bool Overlap)>();
        var now = clock.GetUtcNow();
        var items = resendable().ToList();
        if (restarted)
        {
            // #6854: the back-off is not kept across a restart, but the idle marker's time is. An item marked within the back-off waits out
            // the rest, so a restarted host never replays a refused offer inside the receiver's replay memory.
            restarted = false;
            foreach (var item in items) { if (marked?.Invoke(item.Request) is { } at && at + RefusedBackOff > now) { waiting[item.Request] = at + RefusedBackOff; } }
        }
        foreach (var gone in waiting.Keys.Where(k => !items.Any(i => i.Request == k)).ToList()) { waiting.Remove(gone); }
        var attempted = new List<Guid>();
        try
        {
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (waiting.TryGetValue(item.Request, out var until)) { if (until > now) { continue; } waiting.Remove(item.Request); }
            attempted.Add(item.Request); // marked by Attempt; cleared in finally even if the resend throws (#10228)
            var outcome = await sender.ResendAsync(item, ct).ConfigureAwait(false);
            var overlap = sender.Overlapped(item.Request);
            if (outcome is null || outcome.Code == CustodialLiteLink.Stale) { continue; }
            sent++;
            if (outcome is { Kind: LiteKind.Refused, Code: LiteReceiver.Rate or LiteReceiver.Off } || outcome is { Kind: LiteKind.Refused } && LiteDeliver.IsInboxBusy(outcome.Code)) { waiting[item.Request] = clock.GetUtcNow() + RefusedBackOff; } // from the refusal, not the round's start
            log?.Invoke($"lite resend {item.Request:D} to {item.Peer}: {outcome.Kind}{(outcome.Code is { } code ? " (" + Loggable(code) + ")" : "")}");
            if (tell is not null && (outcome.Kind is LiteKind.Unconfirmed or LiteKind.Undeliverable || outcome is { Kind: LiteKind.Refused } && outcome.Code is not LiteReceiver.Busy)) { tried.Add((item, outcome, overlap)); }
        }
        if (tried.Count > 0)
        {
            // Told only when the host's custody ended; pending, queued (durable or not) and busy are never told, nor is anything still resendable (rate, off, offline). Retry advice only for before-delivery refusals (proof nothing was typed or delivered); every other outcome is told as unknown. An overlapping agent attempt makes any outcome unknown (#10218), including one that starts after the resend ends but before its notice is built (#10228).
            var still = resendable().Select(i => i.Request).ToHashSet();
            foreach (var (item, outcome, overlap) in tried.Where(t => !still.Contains(t.Item.Request))) { Queue(item.Sender, $"lite-resend:{item.Request:D}", Notice(item, outcome, overlap || sender.Overlapped(item.Request))); }
            Tell();
        }
        }
        finally { foreach (var id in attempted) { sender.EndResend(id); } }
        return sent;
    }

    // Ids and the code only, never the message text.
    static string Notice(LiteCustodyItem item, LiteOutcome outcome, bool overlap) => outcome switch
    {
        { Kind: LiteKind.Unconfirmed } when !overlap => $"held message {item.Request:D} to {item.Session} on {item.Peer} was resent but not confirmed ({(outcome.Code is { } c ? Loggable(c) : "unconfirmed")}); it may have been delivered and will not be resent",
        { Kind: LiteKind.Refused } when !overlap && CustodialLiteLink.IsBeforeDelivery(outcome.Code) => $"held message {item.Request:D} to {item.Session} on {item.Peer} was not delivered when resent ({Loggable(outcome.Code!)}) and will not be resent; send it again if it is still needed",
        _ => $"held message {item.Request:D} to {item.Session} on {item.Peer} was resent but the outcome is unknown ({(outcome.Code is { } code ? Loggable(code) : outcome.Kind.ToString())}); it may have reached {item.Session} and will not be resent; check with them before resending",
    };

    void Queue(string session, string key, string text)
    {
        if (string.IsNullOrEmpty(session) || untold.Any(n => n.Key == key)) { return; }
        if (untold.Count >= UntoldCap) { log?.Invoke($"lite resend: notice {untold[0].Key} dropped, {UntoldCap} untold"); untold.RemoveAt(0); }
        untold.Add((session, key, text));
    }

    // A notice the mailbox did not take yet (host unavailable) is tried again next round; once taken it is never repeated.
    void Tell()
    {
        if (tell is null) { return; }
        untold.RemoveAll(n =>
        {
            try { return tell(n.Session, n.Key, n.Text); }
            catch (Exception e) when (e is not OutOfMemoryException) { log?.Invoke($"lite resend: notice {n.Key}: {e.GetType().Name}"); return false; }
        });
    }

    // The code is the peer's text: log it only when it is one of this host's known refusal codes, so a peer cannot forge a log line or leak private text.
    static readonly HashSet<string> KnownCodes = new(StringComparer.Ordinal)
    {
        LiteReceiver.Off, LiteReceiver.NotSameAccount, LiteReceiver.NotPeer, LiteReceiver.Replay, LiteReceiver.Busy,
        LiteReceiver.Malformed, LiteReceiver.Rate, LiteReceiver.Sender, LiteReceiver.AddMismatch, LiteReceiver.Target,
        LiteReceiver.DeliveryFailed,
        LiteCodes.NotReplyTarget, LiteCodes.Busy, LiteCodes.LaneStopped, LiteCodes.ComposerNotEmpty, LiteCodes.NoSuchSession,
        LiteCodes.SessionResolutionIncomplete, LiteCodes.QueueHeld, LiteCodes.StatusFull,
        LiteSendLimits.Code,
        LiteSenderOutbox.Reused, LiteSenderOutbox.Full, LiteSenderOutbox.Unwritable,
        LiteAttachments.Unsupported, LiteAttachments.Failed,
        AgentLiteSender.BadMachine, AgentLiteSender.NoSuchMachine,
        RelayMessageEvidence.Malformed, RelayMessageEvidence.NotPinned, RelayMessageEvidence.Binding,
    };

    static string Loggable(string code) => KnownCodes.Contains(code) ? code : "other";

    public async Task RunAsync(TimeSpan every, TimeProvider time, CancellationToken ct)
    {
        using var tick = new PeriodicTimer(every, time);
        try
        {
            while (await tick.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { await RunOnceAsync(ct).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { log?.Invoke($"lite resend: {e.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}

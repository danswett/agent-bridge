namespace AgentBridge.Host.Lite;

// #6952 / §5a (docs/design/no-restart-update-architecture.md): resends the outbox's held items whose every attempt was proven never to
// have left this host (LiteSenderOutbox.Resendable), under the same request id, once their host is present again; the receiver dedups
// by request id and CustodialLiteLink settles or keeps the item exactly as for a first send. One item at a time; an item whose attempt
// may have left is never resent here (it keeps today's unconfirmed rule).
public sealed class LiteSenderResend(AgentLiteSender sender, Func<IEnumerable<LiteCustodyItem>> resendable, Action<string>? log = null, TimeProvider? time = null,
    Func<Guid, DateTimeOffset?>? idleSince = null)
{
    // #6854: longer than a receiver's rate window and its replay memory, so the next round is a fresh offer.
    public static readonly TimeSpan RefusedBackOff = TimeSpan.FromMinutes(3);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Func<Guid, DateTimeOffset?>? marked = idleSince;
    // Items whose last resend was refused for a reason that may pass, and when they may go again. Touched only by the one loop.
    readonly Dictionary<Guid, DateTimeOffset> waiting = [];
    bool restarted = true;

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        sender.Observe();
        var sent = 0;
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
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (waiting.TryGetValue(item.Request, out var until)) { if (until > now) { continue; } waiting.Remove(item.Request); }
            if (await sender.ResendAsync(item, ct).ConfigureAwait(false) is not { } outcome || outcome.Code == CustodialLiteLink.Stale) { continue; }
            sent++;
            if (outcome is { Kind: LiteKind.Refused, Code: LiteReceiver.Rate or LiteReceiver.Off }) { waiting[item.Request] = clock.GetUtcNow() + RefusedBackOff; } // from the refusal, not the round's start
            log?.Invoke($"lite resend {item.Request:D} to {item.Peer}: {outcome.Kind}{(outcome.Code is { } code ? " (" + Loggable(code) + ")" : "")}");
        }
        return sent;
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

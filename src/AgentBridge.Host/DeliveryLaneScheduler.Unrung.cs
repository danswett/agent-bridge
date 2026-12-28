using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #10113 (owner P1, typed Copilot sessions deaf for hours): filed mail whose doorbell no pass can ring (a busy turn, text in the box,
// or a screen that cannot be read) is never silent. The session's queueDeferral says why at once, and the sender's receipt does too unless
// a turn is running (the normal wait); a box that is not busy and stays unready for StuckAfter is logged once, flagged to the Chief and shown
// as mailboxStuck "doorbell-unrung". A busy turn is never stuck. The mail stays filed; the first ready box rings it. Under sync.
internal sealed partial class DeliveryLaneScheduler
{
    readonly Dictionary<string, (string Reason, DateTimeOffset Since, DateTimeOffset? Stuck, bool Logged)> unrung = new(StringComparer.Ordinal);

    // `reason` is SubmitGuard's screen cause, or "doorbell-width": an idle, empty box too narrow for the pointer (Doorbell.cs).
    void NoteUnrung(string session, MailboxDelivery mail, string reason, bool busy)
    {
        var now = time.GetUtcNow();
        var seen = unrung.TryGetValue(session, out var known) ? known : (Reason: reason, Since: now, Stuck: (DateTimeOffset?)null, Logged: false);
        if (seen.Reason != reason) { seen = seen with { Reason = reason, Since = now }; }
        seen.Stuck = busy ? null : seen.Stuck ?? now;
        if (seen.Stuck is null) { seen.Logged = false; }
        else if (!seen.Logged && now - seen.Stuck >= StuckAfter && mail.Unread(session) is { } unread)
        {
            (Log ?? Mailbox?.Log)?.Invoke($"typed stuck: session={session} reason=doorbell-unrung pending={unread.Count} since={seen.Stuck:O} cause={reason}");
            seen.Logged = true;
            QueueFlag(session, now, $"agent-bridge-host: doorbell unrung: session {session} has had {unread.Count} filed message(s) since " +
                $"{seen.Stuck:O} and its doorbell cannot ring ({reason}). Nothing is lost; check the session at the machine.");
        }
        unrung[session] = seen;
    }

    QueueDeferral? UnrungDeferral(string session)
    {
        if (!unrung.TryGetValue(session, out var seen) || Mailbox?.Unread(session) is not { } unread) { return null; }
        var now = time.GetUtcNow();
        return new(seen.Reason, seen.Since, unread.Oldest, Math.Max(0, (long)(now - unread.Oldest).TotalMinutes * 60),
            seen.Reason == "composerNotEmpty" && now - seen.Since >= TimeSpan.FromMinutes(2)) { PendingCount = unread.Count };
    }

    MailboxStuck? UnrungStuck(string session) =>
        unrung.TryGetValue(session, out var seen) && seen is { Logged: true, Stuck: { } since } && Mailbox?.Unread(session) is { } unread
            ? new("doorbell-unrung", unread.Count, since) : null;

    string UnrungReceipt(string session) => !unrung.TryGetValue(session, out var seen) || seen.Reason == "busy" || Mailbox?.Unread(session) is null ? ""
        : seen.Reason switch { "composerNotEmpty" => "; not rung, its input box holds text", "doorbell-width" => "; not rung, console too narrow", _ => "; not rung, its screen cannot be read" };
}

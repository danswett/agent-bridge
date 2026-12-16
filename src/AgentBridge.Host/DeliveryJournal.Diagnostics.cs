using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #737 S3: each live delivery transition this journal makes durable leaves one content-free diagnostics record, so a
// feedback report shows why a message did not arrive. Only the lane, a closed stage or reason, and how long since the
// message was accepted: never the session, sender, header, reason text or body. Replay records nothing; it is not news.
public sealed partial class DeliveryJournal
{
    // Set once by the host after opening; null records nothing. Capped by its owner (RepeatCappedJournal).
    internal IDiagnosticsJournal? Diagnostics { get; set; }

    // Caller holds the gate. Never throws: the diagnostics journal never decides a delivery.
    void Diagnose(DeliveryJournalRecord record, DeliveryReasonCode? reason = null, DeliveryLaneCode? lane = null)
    {
        if (Diagnostics is not { } sink) { return; }
        try { if (Diagnosis(record, time.GetUtcNow(), reason, lane) is { } entry) { sink.Record(entry); } }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    // Caller holds the gate. The durable write itself failed, so the message stops here.
    void DiagnoseFailed(DeliveryJournalRecord record, DeliveryLaneCode? lane = null)
    {
        if (Diagnostics is not { } sink) { return; }
        try
        {
            sink.Record(JournalEvents.DeliveryRefused(JournalOutcome.Failed, lane ?? Lane(record), DeliveryReasonCode.JournalUnavailable,
                Lane(record) == DeliveryLaneCode.Doorbell ? null : time.GetUtcNow() - record.Header.At));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    static DeliveryLaneCode Lane(DeliveryJournalRecord r) => r.Mailbox?.Route switch
    {
        null => DeliveryLaneCode.Typed,
        "doorbell" => DeliveryLaneCode.Doorbell,
        _ => DeliveryLaneCode.Mailbox,
    };

    // A typed refusal record carries no route; the caller names the lane that refused (the mailbox store, say).
    internal static JournalEntry? Diagnosis(DeliveryJournalRecord r, DateTimeOffset now, DeliveryReasonCode? reason = null,
        DeliveryLaneCode? refusedBy = null)
    {
        var lane = r.State == "refused" && refusedBy is { } by ? by : Lane(r);
        var waited = now - r.Header.At;
        return (lane, r.State) switch
        {
            (DeliveryLaneCode.Typed or DeliveryLaneCode.Mailbox, "enqueued" or "mailboxed") =>
                JournalEvents.DeliveryStage(JournalStageName.Queued, JournalOutcome.Ok, lane, DeliveryReasonCode.None, waited),
            (DeliveryLaneCode.Typed, "typed") =>
                JournalEvents.DeliveryStage(JournalStageName.Typed, JournalOutcome.Ok, lane, DeliveryReasonCode.None, waited),
            (DeliveryLaneCode.Typed, "delivered") or (DeliveryLaneCode.Mailbox, "read") =>
                JournalEvents.DeliveryStage(JournalStageName.Confirmed, JournalOutcome.Ok, lane, DeliveryReasonCode.None, waited),
            (DeliveryLaneCode.Typed, "unconfirmed") =>
                JournalEvents.DeliveryStage(JournalStageName.Confirmed, JournalOutcome.TimedOut, lane, reason ?? DeliveryReasonCode.Unconfirmed, waited),
            (DeliveryLaneCode.Typed or DeliveryLaneCode.Mailbox, "refused") =>
                JournalEvents.DeliveryRefused(JournalOutcome.Refused, lane, Reason(r.Reason), waited),
            (DeliveryLaneCode.Typed or DeliveryLaneCode.Mailbox, "dropped") =>
                JournalEvents.DeliveryRefused(JournalOutcome.Cancelled, lane, Reason(r.Reason), waited),
            // A ring's header is stamped when it is written; for a close that is now, so its wait is the ring's own.
            (DeliveryLaneCode.Doorbell, "ring") =>
                JournalEvents.DeliveryStage(JournalStageName.Typed, JournalOutcome.Ok, lane, reason ?? DeliveryReasonCode.None, null),
            (DeliveryLaneCode.Doorbell, "ring-settled") =>
                JournalEvents.DeliveryStage(JournalStageName.Confirmed, JournalOutcome.Ok, lane, DeliveryReasonCode.None, null),
            (DeliveryLaneCode.Doorbell, "ring-retired") when r.Reason == "lane-clear" =>
                JournalEvents.DeliveryStage(JournalStageName.Handled, JournalOutcome.Ok, lane, DeliveryReasonCode.LaneClear, null),
            (DeliveryLaneCode.Doorbell, "ring-retired") =>
                JournalEvents.DeliveryRefused(JournalOutcome.Cancelled, lane, Reason(r.Reason), null),
            _ => null,
        };
    }

    // The closed reason for a refusal or drop; any other wording is Other, never its text.
    internal static DeliveryReasonCode Reason(string? reason) => reason switch
    {
        "ttl" => DeliveryReasonCode.Ttl,
        "superseded" => DeliveryReasonCode.Superseded,
        "targetEnded" or "target-ended" => DeliveryReasonCode.TargetEnded,
        "revoked authority" or "revokedAuthority" or "revoked" => DeliveryReasonCode.Revoked,
        "restart: pending payload unavailable" or "pendingPayloadUnavailable" => DeliveryReasonCode.PayloadUnavailable,
        "invalid restored reply body" => DeliveryReasonCode.InvalidBody,
        "noDispatcher" => DeliveryReasonCode.NoDispatcher,
        "authorityChanged" => DeliveryReasonCode.AuthorityChanged,
        "laneStopped" => DeliveryReasonCode.LaneStopped,
        "invalidDurableBinding" => DeliveryReasonCode.InvalidDurableBinding,
        "queueUnavailable" => DeliveryReasonCode.QueueUnavailable,
        "priorityRefused" => DeliveryReasonCode.PriorityRefused,
        "tooLargeToVerify" => DeliveryReasonCode.TooLargeToVerify,
        "purged" => DeliveryReasonCode.Purged,
        "account-changed" => DeliveryReasonCode.AccountChanged,
        "not-typed" => DeliveryReasonCode.NotTyped,
        "lane-clear" => DeliveryReasonCode.LaneClear,
        "lowDisk" => DeliveryReasonCode.LowDisk,
        "storeFull" => DeliveryReasonCode.StoreFull,
        "mailboxUnavailable" => DeliveryReasonCode.MailboxUnavailable,
        _ => DeliveryReasonCode.Other,
    };
}

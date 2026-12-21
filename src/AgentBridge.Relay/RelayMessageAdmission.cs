namespace AgentBridge.Relay;

// Why one message-put was admitted or refused. The keys are the fixed codes the sender already
// receives, so evidence never needs the capsule, principal or session, and S6 can reuse them.
public enum RelayMessageAdmissionReason
{
    Queued, DeliveredToHost, Unsupported, NotApproved, BadRequest, RequestConflict,
    QueueBound, AccountBound, Expired, ExpiredRetention, MigrationRequired, Unavailable, RoleRefused
}

// TargetHost is null when the put named no valid host; Request is empty when it named no request.
public sealed record RelayMessageAdmissionRecord(string Account, string SenderDevice, string? TargetHost,
    Guid Request, RelayMessageAdmissionReason Reason)
{
    public bool Admitted => Reason is RelayMessageAdmissionReason.Queued or RelayMessageAdmissionReason.DeliveredToHost;
    public string Key => RelayMessageAdmission.Key(Reason);
}

// What the relay itself authenticated for a queued put, kept in the same conditional write as the
// capsule: the host socket's account and device, admitted because the enforced roster approved both
// hosts. Never the capsule's inner sender claim; O1's verifiable proof package is not modelled here.
public sealed record RelayMessageEvidence(string Account, string Device, string Profile)
{
    public const string HostSocketRoster = "host-socket+roster-enforce/1";
}

// Called once per put after its outcome is final. Implementations must not throw or block.
public interface IRelayMessageAdmissionLog
{
    void Record(RelayMessageAdmissionRecord record);
}

public static class RelayMessageAdmission
{
    public static string Key(RelayMessageAdmissionReason reason) => reason switch
    {
        RelayMessageAdmissionReason.Queued => RelayMessageQueue.Queued,
        RelayMessageAdmissionReason.DeliveredToHost => RelayMessageQueue.DeliveredToHost,
        RelayMessageAdmissionReason.Unsupported => "unsupported",
        RelayMessageAdmissionReason.NotApproved => "not-approved",
        RelayMessageAdmissionReason.BadRequest => "bad-request",
        RelayMessageAdmissionReason.RequestConflict => "request-conflict",
        RelayMessageAdmissionReason.QueueBound => "queue-bound",
        RelayMessageAdmissionReason.AccountBound => "account-bound",
        RelayMessageAdmissionReason.Expired => "expired",
        RelayMessageAdmissionReason.ExpiredRetention => "expired-retention",
        RelayMessageAdmissionReason.MigrationRequired => "migration-required",
        RelayMessageAdmissionReason.Unavailable => "unavailable",
        RelayMessageAdmissionReason.RoleRefused => "role-refused",
        _ => throw new ArgumentOutOfRangeException(nameof(reason))
    };

    // Exactly one reason per outcome. An unrecognised code or state is never evidence of
    // admission: it records as Unavailable, a refusal the sender may retry with the same request.
    public static RelayMessageAdmissionReason Classify(RelayMessageQueue.Receipt? receipt, string? error) =>
        error is not null ? error switch
        {
            "unsupported" => RelayMessageAdmissionReason.Unsupported,
            "not-approved" => RelayMessageAdmissionReason.NotApproved,
            "bad-request" => RelayMessageAdmissionReason.BadRequest,
            "request-conflict" => RelayMessageAdmissionReason.RequestConflict,
            "queue-bound" => RelayMessageAdmissionReason.QueueBound,
            "account-bound" => RelayMessageAdmissionReason.AccountBound,
            "migration-required" => RelayMessageAdmissionReason.MigrationRequired,
            "stale" or "no-holder" or "closed" or "killed" or "busy" or "unknown" => RelayMessageAdmissionReason.RoleRefused,
            _ => RelayMessageAdmissionReason.Unavailable
        }
        : receipt switch
        {
            { State: RelayMessageQueue.Queued, Reason: null } => RelayMessageAdmissionReason.Queued,
            { State: RelayMessageQueue.DeliveredToHost, Reason: null } => RelayMessageAdmissionReason.DeliveredToHost,
            { State: "failed", Reason: "expired" } => RelayMessageAdmissionReason.Expired,
            { State: "expired-retention", Reason: null } => RelayMessageAdmissionReason.ExpiredRetention,
            _ => RelayMessageAdmissionReason.Unavailable
        };
}

// Production default: one structured log line per put, carrying only the reason key and request id.
public sealed class LoggedRelayMessageAdmissions(ILogger log) : IRelayMessageAdmissionLog
{
    public void Record(RelayMessageAdmissionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Admitted)
        { log.LogInformation("Relay message ingress admitted: {Code} {Request}", record.Key, record.Request); }
        else { log.LogWarning("Relay message ingress refused: {Code} {Request}", record.Key, record.Request); }
    }
}

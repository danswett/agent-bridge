namespace AgentBridge.Roster;

// Inert: the host's half of a supervisor handoff, signed with its own hostSign key (the host passes
// HostSignKey.Sign). The host first sends Notice(lease) and records the relay's reply with Acknowledge. Delegate
// gives a supervisor a delegation only for the epoch the relay has acknowledged, and only while the host's
// transport lease still holds at it. So a successor gets nothing, and the transport stays down, until the relay
// has fenced every earlier epoch. Renewal is the same call before NotAfter.
public sealed class SupervisorDelegationIssuer(string account, string host, Func<string> generation,
    Func<byte[], byte[]> sign, Func<long, bool> leaseHolds, TimeProvider? time = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly object gate = new();
    long acknowledged;

    public long Acknowledged { get { lock (gate) { return acknowledged; } } }

    public SupervisorEpochNotice Notice(long lease)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, 0);
        var notice = new SupervisorEpochNotice(account, generation(), host, lease, []);
        return notice with { Signature = sign(notice.SigningBytes()) };
    }

    // The relay's reply carries its durable epoch after the raise. Raise-only: a late reply for an older notice never
    // lowers what was acknowledged, and an epoch past the host's lease (another notice won) delegates nothing.
    public void Acknowledge(long relayEpoch)
    {
        lock (gate) { if (relayEpoch > acknowledged) { acknowledged = relayEpoch; } }
    }

    public SupervisorDelegation? Delegate(long lease, byte[] supervisor)
    {
        if (lease <= 0 || supervisor is not { Length: 65 } || !P256.IsPoint(supervisor) || lease != Acknowledged ||
            !leaseHolds(lease))
        { return null; }
        var record = new SupervisorDelegation(account, generation(), host, lease, [.. supervisor],
            SupervisorDelegation.InboxTransport, clock.GetUtcNow().Add(Lifetime).ToUnixTimeSeconds(), []);
        return record with { Signature = sign(record.SigningBytes()) };
    }
}

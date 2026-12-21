using System.Security.Cryptography;
using AgentBridge.Roster;

namespace AgentBridge.Relay;

public sealed class SupervisorDelegationException(string code) : Exception("Supervisor delegation: " + code)
{
    public string Code => code;
}

// Inert: the caller supplies the authenticated account, its current trusted roster, the relay's durable epoch
// for the host (SupervisorEpochStore) and a fresh challenge it issued for this connection.
// The hostSign point always comes from that roster, never from the connection.
public static class SupervisorDelegationVerifier
{
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(1);
    public const int ChallengeBytes = 32;

    public static void Verify(SupervisorDelegation delegation, string account, RosterVerifier roster, long epoch,
        DateTimeOffset now)
    {
        if (delegation is null || delegation.Supervisor is not { Length: 65 } || !P256.IsPoint(delegation.Supervisor) ||
            delegation.Scope is null || delegation.Lease <= 0)
        { throw new SupervisorDelegationException("record"); }
        Signed(delegation.Account, delegation.Generation, delegation.Host, delegation.Signature,
            delegation.SigningBytes, account, roster);
        if (delegation.Scope != SupervisorDelegation.InboxTransport) { throw new SupervisorDelegationException("scope"); }
        var seconds = now.ToUnixTimeSeconds();
        if (delegation.NotAfter <= seconds) { throw new SupervisorDelegationException("expired"); }
        if (delegation.NotAfter > seconds + (long)MaxLifetime.TotalSeconds) { throw new SupervisorDelegationException("lifetime"); }
        // No epoch notice yet means no delegation is current: the handoff has not reached the relay.
        if (epoch <= 0) { throw new SupervisorDelegationException("epoch-unknown"); }
        if (delegation.Lease != epoch) { throw new SupervisorDelegationException("stale-lease"); }
    }

    public static void VerifyPossession(SupervisorDelegation delegation, ReadOnlySpan<byte> challenge, byte[]? proof)
    {
        if (delegation?.Supervisor is not { Length: 65 } || !P256.IsPoint(delegation.Supervisor) ||
            challenge.Length != ChallengeBytes || proof is not { Length: > 0 and <= 72 } || P256.ReadDer(proof) is null)
        { throw new SupervisorDelegationException("possession"); }
        var bytes = delegation.PossessionBytes(challenge);
        if (!Checked(() => P256.Verify(delegation.Supervisor, bytes, proof)))
        { throw new SupervisorDelegationException("possession"); }
    }

    public static void Verify(SupervisorEpochNotice notice, string account, RosterVerifier roster)
    {
        if (notice is null || notice.Lease <= 0) { throw new SupervisorDelegationException("record"); }
        Signed(notice.Account, notice.Generation, notice.Host, notice.Signature, notice.SigningBytes, account, roster);
    }

    static void Signed(string recordAccount, string generation, string host, byte[]? signature, Func<byte[]> bytes,
        string account, RosterVerifier roster)
    {
        if (!RelayTargetKeyStore.Account(recordAccount) || !RelayTargetKeyStore.Id(host) ||
            !RelayTargetKeyStore.Id(generation))
        { throw new SupervisorDelegationException("record"); }
        if (recordAccount != account || roster.Account != account) { throw new SupervisorDelegationException("account-mismatch"); }
        if (generation != roster.Generation) { throw new SupervisorDelegationException("generation-mismatch"); }
        if (RelayTargetKeyStore.ApprovedHost(host, roster) is not { } device)
        { throw new SupervisorDelegationException("device-unapproved"); }
        if (signature is not { Length: > 0 and <= 72 } || P256.ReadDer(signature) is not { } rs || !P256.IsLowS(rs.S) ||
            !Checked(() => P256.Verify(device.HostSign!, bytes(), signature)))
        { throw new SupervisorDelegationException("signature"); }
    }

    static bool Checked(Func<bool> verify)
    {
        try { return verify(); }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or InvalidOperationException) { return false; }
    }
}

using AgentBridge.Transport;

namespace AgentBridge.AgentEnvelope;

// Permissions are descriptive only; neither tool permissions nor launch history authorize messages.
public sealed record DurableMessageSession(string Session, string Instance, bool Live, string? Permissions = null);

// Current authenticated host snapshots, not capsule metadata or retained launch records.
public sealed record DurableMessageEligibilityContext(string Account, string TargetHost,
    DurableMessageSession Sender, DurableMessageSession Target, byte[] SenderKey, byte[] SigningKey,
    P256KeyPair? TargetKey, bool Killed, bool SenderApproved, bool TargetApproved);

public static class DurableMessageEligibility
{
    public static AdmittedDurableMessage Admit(int signingVersion, DurableMessageBinding openedBinding, DurableMessageClaim claim,
        ReadOnlySpan<byte> body, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> deviceProof,
        DurableMessageEligibilityContext current)
    {
        if (current is null) { throw new CapsuleException("account"); }
        if (current.Sender is not { Live: true } sender || current.Target is not { Live: true } target)
        { throw new CapsuleException("session-unavailable"); }
        var authority = new DurableMessageContext(current.Account, current.TargetHost, target.Session, target.Instance,
            current.SenderKey, current.SigningKey, current.TargetKey, current.Killed,
            current.SenderApproved, current.TargetApproved, null, default);
        var admitted = DurableMessageAdmission.Authenticate(signingVersion, openedBinding, claim, body, signature, deviceProof,
            authority, requireLaunchEvidence: false);
        if (admitted.Principal.Session != sender.Session || admitted.Principal.Instance != sender.Instance)
        { throw new CapsuleException("sender-incarnation"); }
        return admitted;
    }
}

using System.Globalization;

namespace AgentBridge.Roster;

// A host's hostSign-signed grant of inbox transport to one supervisor's own key, for one lease epoch.
// No key moves (docs/design/inbox-supervisor-delegation.md).
public sealed record SupervisorDelegation(string Account, string Generation, string Host, long Lease,
    byte[] Supervisor, string Scope, long NotAfter, byte[] Signature)
{
    public const string InboxTransport = "inbox-transport";

    public byte[] SigningBytes() => Framing.F(Framing.Label("agent-bridge supervisor delegation v1"),
        Framing.Utf8(Account), Framing.Utf8(Generation), Framing.Utf8(Host), Number(Lease), Supervisor,
        Framing.Utf8(Scope), Number(NotAfter));

    // The supervisor signs this with its own key to prove it holds it, for one relay-issued challenge.
    public byte[] PossessionBytes(ReadOnlySpan<byte> challenge) => Framing.F(
        Framing.Label("agent-bridge supervisor possession v1"), Framing.Sha256(SigningBytes()), challenge.ToArray());

    internal static byte[] Number(long value) => Framing.Utf8(value.ToString(CultureInfo.InvariantCulture));
}

// The host's signed statement of its current transport lease epoch. The relay only ever raises its copy;
// raising it past a delegation's lease is also how the host revokes that delegation.
public sealed record SupervisorEpochNotice(string Account, string Generation, string Host, long Lease, byte[] Signature)
{
    public byte[] SigningBytes() => Framing.F(Framing.Label("agent-bridge supervisor epoch v1"),
        Framing.Utf8(Account), Framing.Utf8(Generation), Framing.Utf8(Host), SupervisorDelegation.Number(Lease));
}

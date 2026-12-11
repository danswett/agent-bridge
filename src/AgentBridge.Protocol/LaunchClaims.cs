namespace AgentBridge.Protocol;

// The claim key a claimed launch's session row carries on the roster (docs/design/native-launcher.md,
// 4.4): an opaque caller label such as "agent-bridge#5073|builder". It may refuse a duplicate launch;
// it never grants, routes or ends anything, and the relay checks only its shape, never its grammar.
public static class LaunchClaims
{
    public const string RelayCapability = "rosterClaimV1";
    public const string ReservationCapability = "launchClaimReservationsV1";
    public const int MaxLength = 200;

    // Printable ASCII with no space, like the fleet grammar's keys: the row is relay-visible text from an
    // untrusted host, so a key the launch store took (any non-control character) may still not fit here.
    public static bool Valid(string? claim) => claim is { Length: > 0 and <= MaxLength } && claim.All(c => c is > ' ' and <= '~');
}

namespace AgentBridge.Protocol;

public static class RegistrySessionStates
{
    public const string RelayCapability = "rosterAwaitingAnswer";
    public const string AwaitingAnswer = "awaitingAnswer";

    // The closed published vocabulary, in wire order; the PWA projection (pwa/js/roster/field-catalog.js) is generated from it.
    public static IReadOnlyList<string> Known { get; } = ["working", "waiting", "idle", "ending", "errored", AwaitingAnswer];

    public static bool IsKnown(string? state) => state is not null && Known.Contains(state);
}

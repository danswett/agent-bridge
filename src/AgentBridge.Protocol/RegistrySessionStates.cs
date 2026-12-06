namespace AgentBridge.Protocol;

public static class RegistrySessionStates
{
    public const string RelayCapability = "rosterAwaitingAnswer";
    public const string AwaitingAnswer = "awaitingAnswer";

    public static bool IsKnown(string? state) =>
        state is "working" or "waiting" or "idle" or "ending" or "errored" or AwaitingAnswer;
}

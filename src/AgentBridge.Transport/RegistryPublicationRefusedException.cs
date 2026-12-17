namespace AgentBridge.Transport;

public sealed class RegistryPublicationRefusedException : InvalidOperationException
{
    public string Reason { get; }

    public RegistryPublicationRefusedException(string? reason)
        : base("registry publication refused: " + Clean(reason)) => Reason = Clean(reason);

    static string Clean(string? reason) => reason is "not-allowed" or "too-large" or "bad-record" or "stale" or "conflict" or "backpressure"
        ? reason : "unknown";
}

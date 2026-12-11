namespace AgentBridge.Host;

// #6415: the one place that decides whether accepted words may expire, for the typed lane and the mailbox alike.
// Reliable words (owner, system, an agent's urgent and its default normal) never expire; only an agent's fyi notice does.
// Any other class or priority fails safe to reliable.
internal static class MessageRetention
{
    internal static readonly TimeSpan NoticeTtl = TimeSpan.FromMinutes(30);
    // #6415 makes #6187's 4-hour normal TTL opt-in. Setting this to TimeSpan.FromHours(4) reverts that in one line.
    internal static readonly TimeSpan? NormalTtl = null;

    internal static TimeSpan? Ttl(DeliveryClass sender, string? priority) => sender != DeliveryClass.Agent ? null : priority switch
    {
        "fyi" => NoticeTtl,
        "normal" => NormalTtl,
        _ => null,
    };

    // The mailbox's journaled class word ("owner", "system", "agent").
    internal static TimeSpan? Ttl(string senderClass, string? priority) => senderClass == "agent" ? Ttl(DeliveryClass.Agent, priority) : null;
}

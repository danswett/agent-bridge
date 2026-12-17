namespace AgentBridge.Host.Lite;

// #5412: at most six agent.send attempts a minute from one caller to one session (machine/node), whatever
// the outcome, busy included. The seventh is refused as senderRate before it leaves this host. The windows
// are in memory, so a host restart resets them; past 1024 live pairs a new pair is refused (fails closed).
// The refusal is made here before anything leaves, so it vouches NothingSent: an expects-reply send reads it as refused.
public sealed class LiteSendLimits(ILiteSender inner, AgentCredentials credentials, Func<DateTimeOffset>? clock = null) : ILiteSender
{
    public const string Code = "senderRate";

    // agent.receipt asks the wrapped sender, so wrapping changes nothing it can do.
    public ILiteSender Inner => inner;

    // Pair-only: no per-target window, so callers sharing a target add no target bookkeeping.
    readonly AgentLimits limits = new(clock, messagesPerPairPerMinute: 6, messagesPerTargetPerMinute: null);

    // The refusal echoes a valid caller request ID (#5839), so the caller can correlate it; else it gets a fresh one.
    public Task<LiteOutcome> SendAsync(AgentCredential caller, LiteSendInput input, CancellationToken ct) =>
        // Keyed by the routed node: a send that targets the full id of that execution (#7151) shares its window.
        limits.CheckMessage(credentials.PrincipalOf(caller), input.Machine + "/" + (AgentBridge.Protocol.FleetSessionId.IsCanonical(input.Session) ? "agent_bridge_" + input.Session.Replace("-", "")[..16] : input.Session)).Allowed
            ? inner.SendAsync(caller, input, ct)
            : Task.FromResult(new LiteOutcome(LiteKind.Refused, Code,
                AgentLiteSender.ValidRequest(input.Request) ? input.Request! : Guid.NewGuid().ToString("D")) { NothingSent = true });
}

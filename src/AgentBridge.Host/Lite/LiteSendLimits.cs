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

    public Task<LiteOutcome> SendAsync(AgentCredential caller, LiteSendInput input, CancellationToken ct) =>
        limits.CheckMessage(credentials.PrincipalOf(caller), input.Machine + "/" + input.Session).Allowed
            ? inner.SendAsync(caller, input, ct)
            : Task.FromResult(new LiteOutcome(LiteKind.Refused, Code, Guid.NewGuid().ToString("D")) { NothingSent = true });
}

using System.Text.Json;

namespace AgentBridge.Relay;

// A deployment-controlled APNs target: the bundle topic and environment a target name maps to.
public sealed class ApnsTarget
{
    public string Topic { get; set; } = "";
    public bool Production { get; set; }
}

public sealed record ApnsPrepared(Uri Origin, string Topic, string Token, byte[] Body);

public sealed record ApnsOutcome(string Status, string? Error = null, ApnsPrepared? Request = null)
{
    public const string Ready = "ready", Configuration = "configuration", Invalid = "invalid", TooLarge = "too-large", RateLimited = "rate-limited";
}

// The APNs boundary (design ios-push-path.md A3): it validates a host's native frame and builds the
// exact APNs request. Transport and provider tokens are A4.
public sealed class ApnsGateway(RelayOptions options, TimeProvider? clock = null)
{
    readonly RelayOptions options = options;
    readonly TimeProvider clock = clock ?? TimeProvider.System;

    public ApnsOutcome Prepare(string accountId, string hostId, JsonElement frame) => new(ApnsOutcome.Configuration, "not built");
}

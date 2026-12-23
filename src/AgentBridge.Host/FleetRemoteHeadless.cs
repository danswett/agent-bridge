using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Codec = AgentBridge.Roster.Codec;

namespace AgentBridge.Host;

// Phase 1 (owner, Dec 15; grantless): serves convert to headless signed by another host of this account for one of its agent sessions,
// in FleetRemoteLaunch's fixed order with every refusal before any side effect: lite kill, own-peer trust, envelope verify (action
// session.to-headless), request binding, restart warm-up and replay, then the stated subject must hash to the signed one. The conversion
// itself (in-turn, asking, own session) and its audit rows are SessionService's, as for an agent on this machine.
public sealed class FleetRemoteHeadless(SessionService sessions, AgentAuditLog? audit, ILiteMode mode, TimeProvider? clock = null, DateTimeOffset? startedAt = null)
{
    public const string Op = "fleet.to-headless";
    internal sealed record Input(int Version, Guid Request, string Session);
    readonly ILiteMode gate = mode ?? throw new ArgumentNullException(nameof(mode));
    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly RateCap rates = new(clock ?? TimeProvider.System);
    readonly FleetActionReplayCache replays = new(4096, TimeSpan.FromSeconds(30), startedAt ?? (clock ?? TimeProvider.System).GetUtcNow());

    internal static bool Valid(Input? input) => input is { Version: 1 } && input.Request != Guid.Empty
        && Guid.TryParseExact(input.Session, "D", out var id) && id != Guid.Empty && input.Session == id.ToString("D");

    public async Task<ToHeadlessResult> ReceiveAsync(LiteChannel channel, JsonElement data)
    {
        if (!gate.On) { return Refused("kill-switch"); }
        if (channel.Untrusted is not null) { return Refused("policy"); }
        // Refusals are metered per peer, so a peer cannot fill the audit; an authenticated conversion is not.
        ToHeadlessResult Reject(string reason, Input? verified = null)
        {
            if (!rates.Allow(channel.PeerId, Op)) { return Refused("policy"); }
            if (verified is not null)
            {
                audit?.Append(new AgentAuditEntry("in", verified.Request.ToString("D"), AgentProtocol.Principal(channel.PeerId, "unmatched"), [],
                    SessionHeadless.Op, verified.Session, "refused", reason));
            }
            return Refused(reason);
        }
        FleetActionSigned signed; Input? input; byte[] point = [];
        try
        {
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("envelope", out var e) || e.ValueKind != JsonValueKind.Object
                || !e.TryGetProperty("body", out var body) || !e.TryGetProperty("signature", out var sig)
                || !data.TryGetProperty("convert", out var convert) || !data.TryGetProperty("signPoint", out var p)
                || body.GetString() is not { } b || sig.GetString() is not { } s || !Codec.TryBase64Url(p.GetString() ?? "", out point))
            { return Reject("bad-argument"); }
            signed = new(b, s);
            input = convert.Deserialize<Input>(ProtocolJson.Options);
            if (!Valid(input)) { return Reject("bad-argument"); }
        }
        catch (Exception x) when (x is InvalidOperationException or JsonException)
        { return Reject("bad-argument"); }

        var now = time.GetUtcNow();
        FleetActionBody action;
        try { action = FleetActionEnvelope.Verify(signed, point, channel.Account, channel.PeerId, channel.Self, now, FleetActionEnvelope.HeadlessAction); }
        catch (InvalidDataException) { return Reject("policy"); }
        if (action.GrantId != Guid.Empty.ToString("D") || action.Request != input!.Request
            || action.PayloadSha256 != FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)))
        { return Reject("policy", input); }
        if (replays.WarmingUp(now)) { return Reject("warming-up", input); }
        if (!replays.TryAdd(action, now)) { return Reject("policy", input); }
        if (FleetGrantLaunch.Stated(data) is not { Account: { } a, SourceHost: { } h, Session: { } se, Credential: { } c, ProcessInstance: { } pi }
            || a != action.Account || h != action.SourceDevice || h != channel.PeerId
            || FleetActionEnvelope.SubjectDigest(a, h, se, c, pi.Pid, pi.StartedAt.UtcTicks) != action.Subject)
        { return Reject("scope", input); }
        // A verified request the session refuses (in-turn, asking, own session) is metered too, so a peer cannot loop it; a conversion is refunded.
        if (!rates.TryAllow(channel.PeerId, Op, out var token)) { return Refused("policy"); }
        var result = await sessions.ConvertToHeadlessAsync(input.Session, audit, "in", AgentProtocol.Principal(h, se), [], self: se, agent: true,
            request: input.Request.ToString("D"));
        if (result.Outcome == ToHeadlessOutcome.Converted) { rates.Refund(channel.PeerId, Op, token); return result; }
        return Refused(Code(result.Reason));
    }

    // The codes that may cross between hosts, either way: this host's refusals and the conversion's own (LaunchService, StopService,
    // Discovery's holder check). Anything else, a new code included, is "refused" until it is listed here.
    internal static readonly IReadOnlySet<string> Codes = new HashSet<string>(StringComparer.Ordinal)
    {
        "kill-switch", "policy", "bad-argument", "warming-up", "scope", "no-session", "headless-unavailable", "own-session",
        "reply-path-not-ready", "session-ended", "folder-unknown", "console-did-not-exit", "already-headless", "in-turn", "lane-error",
        "asking", "not-ready", "busy", "composer-busy", "other-holder", "holders-unknown", "exit-not-typed", "host-stopping",
        "not-copilot", "process-unknown", "unsupported-platform", "refused",
    };

    // Only a listed code crosses back to the other host; the two free-text refusals have codes of their own.
    internal static string Code(string? reason) => reason switch
    {
        "no such session" => "no-session",
        "this host cannot convert sessions to headless" => "headless-unavailable",
        { } code when Codes.Contains(code) => code,
        _ => "refused",
    };

    static ToHeadlessResult Refused(string reason) => new(ToHeadlessOutcome.Refused, reason);
}

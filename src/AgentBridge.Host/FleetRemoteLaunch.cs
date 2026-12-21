using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Codec = AgentBridge.Roster.Codec;

namespace AgentBridge.Host;

// G9b2b (docs/design/fleet-grants.md, "Remote targets" and "Remote subject attestation"): serves a signed fleet.launch from another
// host of this account. Own-peer trust, envelope verification, request binding and replay precede the shared launch pipeline.
// Malformed and granted traffic is metered; authenticated grantless launches and watches are not.
// signPoint is believed only because it arrived on this channel, which the sender's device key authenticates (as in lite);
// the hostSign suspension is temporary, and a signed roster replaces this later.
public sealed class FleetRemoteLaunch(AgentPipeLaunch launch, GrantStore grants, ILiteMode mode, TimeProvider? clock = null, DateTimeOffset? startedAt = null)
{
    public const string Op = "fleet.launch";
    // The kill gate is required, so a wiring that forgets it cannot fail open.
    readonly ILiteMode gate = mode ?? throw new ArgumentNullException(nameof(mode));

    // The one place the receiver is built: Program calls this once per host, after the launch pipeline exists, so the service serves fleet.launch
    // and every request shares ONE replay cache and ONE 2.5-minute warm-up. A second call returns the instance already wired.
    internal static FleetRemoteLaunch Wire(SessionService service, AgentPipeLaunch pipeline, GrantStore grants, ILiteMode mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        return service.FleetRemoteLaunch ??= new FleetRemoteLaunch(pipeline, grants, mode);
    }
    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly RateCap rates = new(clock ?? TimeProvider.System);
    // Warm-up: for about 2.5 minutes after a start nothing is accepted, so an envelope sealed before a restart cannot replay. A verified,
    // correctly bound envelope refused only by the warm-up says so (`warming-up`), so the sender knows to retry the same request id.
    readonly FleetActionReplayCache replays = new(4096, TimeSpan.FromSeconds(30), startedAt ?? (clock ?? TimeProvider.System).GetUtcNow());

    // The host log: one line per received request with its id, the peer and the outcome, so a refusal is found on the target as on the sender.
    // A request refused before its envelope verified is logged at most at the RateCap pace per peer, so unsigned traffic cannot roll the log.
    internal Action<string>? Log { get; set; }
    readonly RateCap unverifiedLogs = new(clock ?? TimeProvider.System);

    public async Task<FleetLaunchReceipt> ReceiveAsync(LiteChannel channel, JsonElement data, Task? closed = null)
    {
        var started = time.GetTimestamp();
        var verified = new System.Runtime.CompilerServices.StrongBox<bool>();
        var receipt = await ReceiveCoreAsync(channel, data, closed, verified);
        if (Log is null || !verified.Value && !unverifiedLogs.Allow(channel.PeerId, Op)) { return receipt; }
        AgentPipeLaunch.Write(Log, string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"fleet remote launch received: request={(receipt.Request == Guid.Empty ? "none" : receipt.Request.ToString("D"))} peer={(channel.PeerId is { Length: >= 8 } p ? p[..8] : "other")} outcome={receipt.Result.Outcome.ToString().ToLowerInvariant()} reason={receipt.Reason ?? "none"} ms={(long)time.GetElapsedTime(started).TotalMilliseconds}"));
        return receipt;
    }

    async Task<FleetLaunchReceipt> ReceiveCoreAsync(LiteChannel channel, JsonElement data, Task? closed, System.Runtime.CompilerServices.StrongBox<bool> verified)
    {
        // The lite kill (ILiteMode.On, the same switch as lite messaging) turns remote launch off, before any parse or side effect.
        if (!gate.On) { return Refuse("kill-switch"); }
        if (channel.Untrusted is not null) { return Refuse("policy"); }
        FleetLaunchReceipt Reject(string reason, FleetLaunchInput? rejected = null, string? peer = null) =>
            Refuse(rates.Allow(channel.PeerId, Op) ? reason : "policy", rejected, peer);
        FleetActionSigned signed; FleetLaunchInput input; byte[] point = [];
        try
        {
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("envelope", out var e) || e.ValueKind != JsonValueKind.Object
                || !e.TryGetProperty("body", out var body) || !e.TryGetProperty("signature", out var sig)
                || !data.TryGetProperty("launch", out var launchData) || !data.TryGetProperty("signPoint", out var p)
                || body.GetString() is not { } b || sig.GetString() is not { } s || !Codec.TryBase64Url(p.GetString() ?? "", out point))
            { return Reject("bad-argument"); }
            signed = new(b, s);
            input = FleetGrantLaunch.Parse(launchData);
        }
        catch (Exception x) when (x is FleetLaunchDenied or InvalidOperationException or JsonException)
        { return Reject("bad-argument"); }

        var now = time.GetUtcNow();
        FleetActionBody action;
        try { action = FleetActionEnvelope.Verify(signed, point, channel.Account, channel.PeerId, channel.Self, now); }
        catch (InvalidDataException) { return Reject("policy", input); }
        verified.Value = true;
        if (action.GrantId != input.Grant.ToString("D") || action.Request != input.Request
            || action.PayloadSha256 != FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)))
        { return Reject("policy", input, channel.PeerId); }
        if (replays.WarmingUp(now)) { return Reject("warming-up", input, channel.PeerId); }
        if (!replays.TryAdd(action, now)) { return Reject("policy", input, channel.PeerId); }

        // Phase 1 (#6381, #6384): no grant names the subject, so the sender states it beside the envelope. It is believed only when it
        // hashes to the subject digest the sender's own device key signed, for this account and the authenticated peer device.
        if (FleetGrantLaunch.Ungranted(input))
        {
            return FleetGrantLaunch.Stated(data) is { Account: { } a, SourceHost: { } h, Session: { } se, Credential: { } c, ProcessInstance: { } pi } stated
                && a == action.Account && h == action.SourceDevice && h == channel.PeerId
                && FleetActionEnvelope.SubjectDigest(a, h, se, c, pi.Pid, pi.StartedAt.UtcTicks) == action.Subject
                ? await launch.LaunchGrantedRemoteAsync(stated, input, closed) : Reject("scope", input, channel.PeerId);
        }
        if (!rates.Allow(channel.PeerId, Op)) { return Refuse("policy", input, channel.PeerId); }
        var found = grants.TryGetUsable(input.Grant);
        if (!found.Usable) { return Refuse(FleetGrantLaunch.StoreReason(found.Problem), input, channel.PeerId); }
        // The envelope's generation is diagnostic only. As for a local launch (G5), the generation is the one this host's own
        // store holds when the launch is prepared, and dispatch rechecks that same generation, so revoke or reissue refuses.
        var subject = found.Grant!.Subjects.FirstOrDefault(s => s.Account == action.Account && s.SourceHost == action.SourceDevice
            && FleetActionEnvelope.SubjectDigest(s.Account, s.SourceHost, s.Session, s.Credential, s.ProcessInstance.Pid,
                s.ProcessInstance.StartedAt.UtcTicks) == action.Subject);
        return subject is null ? Refuse("scope", input, channel.PeerId) : await launch.LaunchGrantedRemoteAsync(subject, input);
    }

    // Before the envelope verified the caller is not authenticated, so nothing is written for it (a peer cannot fill the audit by sending
    // junk). From verification on it is the peer device, and every refusal is audited (fleet-grants.md, "Audit and threats"): pass its id.
    FleetLaunchReceipt Refuse(string reason, FleetLaunchInput? input = null, string? verifiedPeer = null) =>
        FleetGrantLaunch.Receipt(null, new(LaunchOutcome.Refused), input,
            verifiedPeer is not null && input is not null ? launch.AuditRemoteRefusal(verifiedPeer, input, reason) : reason);
}

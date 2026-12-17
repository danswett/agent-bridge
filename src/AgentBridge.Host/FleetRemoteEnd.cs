using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Codec = AgentBridge.Roster.Codec;

namespace AgentBridge.Host;

// G10 (docs/design/fleet-grants.md, "Remote targets" and "Remote subject attestation"): serves a signed fleet.end from another host of
// this account, in the same fixed order as FleetRemoteLaunch and with every refusal before any side effect: own-peer trust, per-peer
// rate cap, envelope verify (action fleet.end), request binding, replay with the restart warm-up, then the receiving host's own grant
// is the authority through the shared stop gate (FleetStopCommands), which audits, counts and stops without force or confirmation.
public sealed class FleetRemoteEnd(FleetStopCommands stop, GrantStore grants, ILiteMode mode, TimeProvider? clock = null, DateTimeOffset? startedAt = null)
{
    readonly ILiteMode gate = mode ?? throw new ArgumentNullException(nameof(mode));
    public const string Op = FleetStopCommands.Op;
    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly RateCap rates = new(clock ?? TimeProvider.System);
    readonly FleetActionReplayCache replays = new(4096, TimeSpan.FromSeconds(30), startedAt ?? (clock ?? TimeProvider.System).GetUtcNow());

    public async Task<FleetStopReceipt> ReceiveAsync(LiteChannel channel, JsonElement data)
    {
        // The lite kill (ILiteMode.On, the same switch as lite messaging) turns remote end off, before any parse or side effect, like FleetRemoteLaunch.
        if (!gate.On) { return Refuse("kill-switch"); }
        if (channel.Untrusted is not null) { return Refuse("policy"); }
        // As for remote launch, only rejects are metered: the Chief ending many idle workers is not throttled.
        FleetStopReceipt Reject(string reason, FleetStopInput? rejected = null, string? peer = null) =>
            Refuse(rates.Allow(channel.PeerId, Op) ? reason : "policy", rejected, peer);
        FleetActionSigned signed; FleetStopInput input; JsonElement end; byte[] point = [];
        try
        {
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("envelope", out var e) || e.ValueKind != JsonValueKind.Object
                || !e.TryGetProperty("body", out var body) || !e.TryGetProperty("signature", out var sig)
                || !data.TryGetProperty("end", out end) || !data.TryGetProperty("signPoint", out var p)
                || body.GetString() is not { } b || sig.GetString() is not { } s || !Codec.TryBase64Url(p.GetString() ?? "", out point))
            { return Reject("bad-argument"); }
            signed = new(b, s);
            input = end.Deserialize<FleetStopInput>(ProtocolJson.Options) ?? throw new JsonException();
            if (input.Version != 1 || input.Request == Guid.Empty) { return Reject("bad-argument"); }
        }
        catch (Exception x) when (x is InvalidOperationException or JsonException)
        { return Reject("bad-argument"); }

        var now = time.GetUtcNow();
        FleetActionBody action;
        try { action = FleetActionEnvelope.Verify(signed, point, channel.Account, channel.PeerId, channel.Self, now, FleetActionEnvelope.EndAction); }
        catch (InvalidDataException) { return Reject("policy", input); }  // not verified: nothing is written for an unauthenticated peer
        if (action.GrantId != input.Grant.ToString("D") || action.Request != input.Request
            || action.PayloadSha256 != FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)))
        { return Reject("policy", input, channel.PeerId); }
        if (!replays.TryAdd(action, now)) { return Reject("policy", input, channel.PeerId); }
        // Phase 1 (owner, Dec 13): no grant names the subject, so the sender states it beside the envelope, believed only when it hashes to
        // the subject digest the sender's own device key signed, for this account and the authenticated peer device (as for remote launch).
        // Its refusals from the shared stop path spend the peer's reject cap too (gpt on #7718): a peer past it is refused before the stop path,
        // and an end that goes ahead spends nothing, so the Chief ending many idle workers at once is not throttled.
        if (input.Grant == Guid.Empty)
        {
            if (FleetGrantLaunch.Stated(data) is not { Account: { } a, SourceHost: { } h, Session: { } se, Credential: { } c, ProcessInstance: { } pi } stated
                || a != action.Account || h != action.SourceDevice || h != channel.PeerId
                || FleetActionEnvelope.SubjectDigest(a, h, se, c, pi.Pid, pi.StartedAt.UtcTicks) != action.Subject)
            { return Reject("scope", input, channel.PeerId); }
            if (!rates.TryAllow(channel.PeerId, Op, out var peek)) { return Refuse("policy", input, channel.PeerId); }
            rates.Refund(channel.PeerId, Op, peek);
            var receipt = await stop.HandleRemoteAsync(stated, end);
            if (receipt.Outcome == "refused") { rates.Allow(channel.PeerId, Op); }
            return receipt;
        }
        if (!rates.Allow(channel.PeerId, Op)) { return Refuse("policy", input, channel.PeerId); }

        var found = grants.TryGetUsable(input.Grant);
        if (!found.Usable) { return Refuse(FleetGrantLaunch.StoreReason(found.Problem), input, channel.PeerId); }
        // The envelope's generation is diagnostic only: the stop gate checks the generation this host's own store holds.
        var subject = found.Grant!.Subjects.FirstOrDefault(s => s.Account == action.Account && s.SourceHost == action.SourceDevice
            && FleetActionEnvelope.SubjectDigest(s.Account, s.SourceHost, s.Session, s.Credential, s.ProcessInstance.Pid,
                s.ProcessInstance.StartedAt.UtcTicks) == action.Subject);
        return subject is null ? Refuse("scope", input, channel.PeerId) : await stop.HandleRemoteAsync(subject, end);
    }

    // Before the envelope verified the caller is not authenticated, so nothing is written for it (a peer cannot fill the audit by sending junk).
    // From verification on it is the peer device, and every refusal is audited (fleet-grants.md, "Audit and threats"): pass its id.
    FleetStopReceipt Refuse(string reason, FleetStopInput? input = null, string? verifiedPeer = null) =>
        new(input?.Request ?? Guid.Empty, input?.Grant ?? Guid.Empty, 0, "refused",
            verifiedPeer is not null && input is not null ? stop.AuditRemoteRefusal(verifiedPeer, input, reason) : reason);
}

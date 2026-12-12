using System.Text.Json;
using AgentBridge.AgentEnvelope;
using Codec = AgentBridge.Roster.Codec;

namespace AgentBridge.Host.Lite;

// S3 row 2 (docs/design/native-launcher-remote-slot.md sections 3-4): the SOURCE side of fleet.launch.revalidate. The remote
// launch sender remembers each forwarded launch's exact binding and original caller credential before it sends, in memory only
// (no durable field or format). A source restart forgets them, so a later challenge is refused `unavailable` and nothing is signed.
// The target's challenge and this host's answer are signed by the hosts' device keys; the sign point travels beside each, believed
// only because the channel is authenticated by the peer's device key (the lite rule).
public sealed class LaunchSlotResponder(AgentCredentials credentials, ILiteMode mode, Func<(IEnvelopeSigner Sign, byte[] Point)?> signer,
    TimeProvider? clock = null, Func<int, AgentBridge.Host.Fleet.Grants.GrantProcessObservation>? observe = null)
{
    public const string Op = LaunchSlotRevalidation.PeerOperation;
    public const string Unavailable = "unavailable";
    // Longer than any target's start-queue wait (at most 10 minutes); a challenge after that finds nothing and is refused.
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);
    internal const int MaxForwards = 4096, MaxNonces = 4096;
    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly Func<int, AgentBridge.Host.Fleet.Grants.GrantProcessObservation> observed = observe ?? FleetGrantLaunch.Observe;
    readonly Dictionary<(string Target, Guid Request), Forward> forwards = [];
    readonly Dictionary<(string Peer, string Nonce), DateTimeOffset> answered = [];
    sealed record Forward(LaunchSlotBinding Binding, AgentCredential Caller, bool Ungranted, DateTimeOffset Started, DateTimeOffset Until);

    // Before the original send. `aliveAt` is taken before the sender's own liveness check of this caller, so a process holding the PID
    // that started at or after it is a successor and is never remembered. The process seen now is the exact incarnation the answer
    // later requires. Unobserved, nothing is remembered and a challenge refuses. When full, the oldest is forgotten: its challenge then
    // refuses, never answers live.
    internal void Remember(LaunchSlotBinding binding, AgentCredential caller, bool ungranted, DateTimeOffset aliveAt)
    {
        if (observed(caller.RootPid) is not { Status: AgentBridge.Host.Fleet.Grants.GrantProcessStatus.Live, Instance: { } seen }
            || seen.StartedAt >= aliveAt) { return; }
        var now = time.GetUtcNow();
        lock (forwards)
        {
            foreach (var old in forwards.Where(f => f.Value.Until <= now).Select(f => f.Key).ToArray()) { forwards.Remove(old); }
            if (forwards.Count >= MaxForwards) { forwards.Remove(forwards.MinBy(f => f.Value.Until).Key); }
            forwards[(binding.TargetHost, binding.RequestId)] = new(binding, caller, ungranted, seen.StartedAt, now + Retention);
        }
    }

    // Through SessionService after the host-role check. Anything that is not a verified challenge for a launch this host forwarded,
    // within its window and not seen before, is refused with the one fixed code and nothing is signed.
    internal JsonElement Answer(LiteChannel from, JsonElement data)
    {
        if (from.Untrusted is not null || !Read(data, out var signed, out var point) || RequestOf(signed) is not { } request)
        { throw Refused(); }
        Forward? forward;
        lock (forwards) { forward = forwards.GetValueOrDefault((from.PeerId, request)); }
        var now = time.GetUtcNow();
        if (forward is null || forward.Until <= now || forward.Binding.Account != from.Account) { throw Refused(); }
        LaunchSlotChallenge challenge;
        try { challenge = LaunchSlotRevalidation.VerifyChallenge(signed, point, forward.Binding, now); }
        catch (Exception e) when (e is EnvelopeException or ArgumentException or FormatException) { throw Refused(); }
        lock (answered)
        {
            foreach (var old in answered.Where(n => n.Value <= now).Select(n => n.Key).ToArray()) { answered.Remove(old); }
            if (answered.Count >= MaxNonces || !answered.TryAdd((from.PeerId, challenge.Nonce), challenge.ExpiresAt)) { throw Refused(); }
        }
        var result = Judge(forward);
        // Making the key can wait on its file lock: the answer is sealed only if the result and window still hold afterward.
        if (signer() is not { } sign || Judge(forward) != result) { throw Refused(); }
        var at = time.GetUtcNow();
        var answer = new LaunchSlotAnswer(challenge, new(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero), result);
        if (!LaunchSlotRevalidation.InWindow(answer, at)) { throw Refused(); }
        var sealedAnswer = LaunchSlotRevalidation.SealAnswer(answer, sign.Sign);
        if (Judge(forward) != result || !LaunchSlotRevalidation.InWindow(challenge, time.GetUtcNow())) { throw Refused(); }
        return JsonSerializer.SerializeToElement(new { answer = new { body = sealedAnswer.Body, signature = sealedAnswer.Signature },
            signPoint = Codec.Base64Url(sign.Point) });
    }

    // Section 3: kill gate first; then the exact original credential and process. Only a verified end is caller-ended, a credential
    // no longer held or permitted is policy, and evidence that cannot be read is unavailable.
    string Judge(Forward f)
    {
        if (!mode.On) { return "kill-switch"; }
        var c = f.Caller;
        if (credentials.Problem is not null) { return Unavailable; }
        if (!credentials.RootAlive(c.RootPid, c.RootStartUtc)) { return credentials.RootGone(c.RootPid, c.RootStartUtc) ? "caller-ended" : Unavailable; }
        // The incarnation check above allows a second of start-time slack; the process must also be the exact one seen at the forward.
        if (observed(c.RootPid) is not { Status: AgentBridge.Host.Fleet.Grants.GrantProcessStatus.Live, Instance: { } now } || now.StartedAt != f.Started)
        { return Unavailable; }
        if (credentials.Held(c.Id) is not { } held || held.Session != c.Session || held.RootPid != c.RootPid || held.RootStartUtc != c.RootStartUtc)
        { return "policy"; }
        var s = f.Binding.Subject;
        try { FleetGrantLaunch.Subject(credentials, s.Account, s.SourceHost, held, f.Ungranted); }
        catch (FleetLaunchDenied) { return "policy"; }
        return "live";
    }

    static bool Read(JsonElement data, out LaunchSlotSigned signed, out byte[] point)
    {
        (signed, point) = (null!, []);
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("challenge", out var c) || c.ValueKind != JsonValueKind.Object
            || !c.TryGetProperty("body", out var b) || b.ValueKind != JsonValueKind.String || !c.TryGetProperty("signature", out var g)
            || g.ValueKind != JsonValueKind.String || !data.TryGetProperty("signPoint", out var p) || p.ValueKind != JsonValueKind.String
            || !Codec.TryBase64Url(p.GetString()!, out point)) { return false; }
        signed = new(b.GetString()!, g.GetString()!);
        return true;
    }

    // Only to find the remembered forward; VerifyChallenge then checks every signed field against it.
    static Guid? RequestOf(LaunchSlotSigned signed)
    {
        if (signed.Body.Length > LaunchSlotRevalidation.MaxBodyBytes * 2 || !Codec.TryBase64Url(signed.Body, out var raw)) { return null; }
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("requestId", out var r)
                && r.ValueKind == JsonValueKind.String && Guid.TryParseExact(r.GetString(), "D", out var id) ? id : null;
        }
        catch (JsonException) { return null; }
    }

    static InvalidOperationException Refused() => new(Unavailable);
}

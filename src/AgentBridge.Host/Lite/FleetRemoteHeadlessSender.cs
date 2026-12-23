using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// Phase 1 (owner, Dec 15; grantless): the source host of convert to headless on another host of this account. As FleetRemoteLaunchSender, it
// judges the local agent credential afresh, seals a FleetActionEnvelope (action session.to-headless) with the host key, states the subject
// beside it, sends once and never retries or queues. Only fixed codes come back: a lost answer is `unconfirmed`, never a resend.
public sealed class FleetRemoteHeadlessSender(IFleetLaunchLink link, AgentCredentials credentials, ILiteMode mode,
    Func<(IEnvelopeSigner Sign, byte[] Point)?> signer, TimeProvider? clock = null, TimeSpan? watchEvery = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    // The target's own waits add up to about 3 minutes (typing /exit, 30 s for the console to exit, 120 s for its keeper), so with margin;
    // the MCP tool waits longer still for a remote conversion.
    public static readonly TimeSpan RequestWait = TimeSpan.FromMinutes(4);
    // Fixed-code lines for each attempt (request, target, outcome, reason code or failure type); never free text from the peer.
    public Action<string>? Log { get; init; }
    readonly TimeProvider time = clock ?? TimeProvider.System;

    public bool IsRemote(string? target) => FleetRemoteLaunchSender.IsRemote(link.Self, target);

    public async Task<ToHeadlessResult> SendAsync(AgentCredential caller, string session, string target, CancellationToken ct)
    {
        var request = Guid.NewGuid();
        string? cause = null;
        var result = await AttemptAsync(caller, new(1, request, session.ToLowerInvariant()), target, ct, why => cause = why);
        // Only a well-formed device or node id is logged, and only its first 8 hex; any other target is "other".
        var device = Wire.IsDeviceId(target) ? target[..8] : IsNodeId(target) ? target[13..21] : "other";
        Log?.Invoke($"fleet remote to-headless: request={request:D} target={device} outcome={result.Outcome.ToString().ToLowerInvariant()} {(cause is { } c ? "cause=" + c : "reason=" + (result.Reason ?? "none"))}");
        return result;
    }

    async Task<ToHeadlessResult> AttemptAsync(AgentCredential caller, FleetRemoteHeadless.Input input, string target, CancellationToken ct, Action<string> cause)
    {
        static ToHeadlessResult Refused(string reason) => new(ToHeadlessOutcome.Refused, reason);
        if (!FleetRemoteHeadless.Valid(input)) { return Refused("bad-argument"); }
        if (!mode.On) { return Refused("kill-switch"); }
        var account = link.Account;
        if (string.IsNullOrEmpty(account)) { return Refused("target-offline"); }
        Fleet.Grants.GrantSubject subject;
        try { subject = FleetGrantLaunch.Subject(credentials, account, link.Self, caller, ungranted: true); }
        catch (FleetLaunchDenied) { return Refused("policy"); }
        var signed = signer();
        // Making the key can wait on its file lock: a kill or a caller that lapsed meanwhile signs and sends nothing.
        if (!mode.On) { return Refused("kill-switch"); }
        if (signed is not { } sign || !credentials.IsLive(caller) || link.Account != account) { return Refused("policy"); }
        var device = Resolve(target);
        if (device is null) { return Refused("target-offline"); }
        if (device == link.Self) { return Refused("policy"); }
        var body = new FleetActionBody(account, link.Self, FleetActionEnvelope.SubjectDigest(subject.Account, subject.SourceHost, subject.Session,
            subject.Credential, subject.ProcessInstance.Pid, subject.ProcessInstance.StartedAt.UtcTicks), device, FleetActionEnvelope.HeadlessAction,
            Guid.Empty.ToString("D"), 0, input.Request, FleetActionEnvelope.NewNonce(), time.GetUtcNow() + Lifetime,
            FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)));
        JsonElement request;
        try
        {
            request = JsonSerializer.SerializeToElement(new { envelope = FleetActionEnvelope.Seal(body, sign.Sign), convert = input,
                signPoint = AgentBridge.Roster.Codec.Base64Url(sign.Point), subject = FleetGrantLaunch.StatedSubject.Of(subject) }, ProtocolJson.Options);
        }
        catch (ArgumentException) { return Refused("policy"); }
        // From here the request may have reached the peer: a failure or a cancel is unconfirmed, never a resend with a fresh nonce.
        try
        {
            // Read by hand: a reply with no outcome must never deserialize to the enum's first value, Converted.
            // The lite kill cancels the request while it waits on the relay or the answer, as for a remote launch.
            var reply = await RequestWatchedAsync(device, account, request, ct);
            var outcome = reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            var reason = reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return outcome == "converted" ? new(ToHeadlessOutcome.Converted)
                : outcome == "refused" ? Refused(FleetRemoteHeadless.Code(reason))
                : Unconfirmed("invalid-result");
        }
        catch (LitePeerNotTrustedException) { return Refused("peer-not-trusted"); }
        catch (LitePeerOfflineException) { return Refused("target-offline"); }
        catch (Exception e) { return Unconfirmed(mode.On ? e.GetType().Name : "kill-switch"); }

        ToHeadlessResult Unconfirmed(string why) { cause(why); return Refused("unconfirmed"); }
    }

    async Task<JsonElement> RequestWatchedAsync(string device, string account, JsonElement request, CancellationToken ct)
    {
        using var flight = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watching = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            try
            {
                using var tick = new PeriodicTimer(watchEvery ?? TimeSpan.FromMilliseconds(500));
                while (await tick.WaitForNextTickAsync(watching.Token))
                {
                    if (!mode.On) { flight.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
        });
        try { return await link.RequestAsync(device, account, FleetRemoteHeadless.Op, request, flight.Token); }
        finally { watching.Cancel(); await watcher; }
    }

    static bool IsNodeId(string target) => target.Length == 29 && target.StartsWith("agent_bridge_", StringComparison.Ordinal) && target[13..].All(Uri.IsHexDigit);

    // A 32-hex device id, or the node id (agent_bridge_ + first 16 hex) resolved against present hosts only.
    string? Resolve(string target)
    {
        var hosts = link.Presence.Where(p => p.Kind == "host").Select(p => p.Id).ToList();
        if (Wire.IsDeviceId(target)) { return target == link.Self || hosts.Contains(target) ? target : null; }
        if (target.Length != 29 || !target.StartsWith("agent_bridge_", StringComparison.Ordinal)) { return null; }
        var matches = hosts.Where(id => id.StartsWith(target[13..], StringComparison.Ordinal)).Distinct().ToList();
        return matches.Count == 1 ? matches[0] : null;
    }
}

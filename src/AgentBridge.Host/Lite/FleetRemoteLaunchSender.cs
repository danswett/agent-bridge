using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Codec = AgentBridge.Roster.Codec;
using Pin = (string Account, string Self, string Device);

namespace AgentBridge.Host.Lite;

// What the sender needs of the relay link for one fleet request to a peer: who this host is, who is present, one request.
// The real link is the relay connection (G9c2); tests use a fake. RequestAsync must honour `ct` and throw
// LitePeerOfflineException when nothing could be sent.
public interface IFleetLaunchLink
{
    string Self { get; }
    string Account { get; }
    IReadOnlyList<PresenceEntry> Presence { get; }
    PresenceSnapshot? AuthenticatedPresence => null;
    Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct);
}

// G9c1 (docs/design/fleet-grants.md, "Remote targets"): the source host of a remote `fleet launch --target`. It judges the
// local agent credential afresh (the AP1 check the receiver relies on), seals a FleetActionEnvelope with the host key, sends once,
// and reports a typed receipt. It never retries (except a peer's `warming-up` refusal, below), never queues for an offline peer and never falls back to HA.
public sealed class FleetRemoteLaunchSender(IFleetLaunchLink link, AgentCredentials credentials, ILiteMode mode,
    Func<(IEnvelopeSigner Sign, byte[] Point)?> signer, TimeProvider? clock = null,
    AgentAuditLog? audit = null, TimeSpan? watchEvery = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan WarmUpRetryEvery = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan WarmUpRetryBudget = TimeSpan.FromSeconds(180);
    // How long the relay request of a launch without a watch waits for the target's answer: its start plus the 20 s ready wait, with margin.
    public static readonly TimeSpan RequestWait = TimeSpan.FromSeconds(90);
    // How long a local caller without --wait holds a remote launch: in the worst case four attempts of 130 s each (roster read 30 s, relay open 10 s,
    // relay request 90 s), each retry 60 s after the previous refusal (700 s), plus margin. Without it the 15-second pipe default would report a
    // warm-up retry as unconfirmed.
    public static readonly TimeSpan CallerWait = TimeSpan.FromMinutes(12);
    // Fixed-code lines for each remote launch attempt (request, target, outcome, reason code or failure type); never free text from the peer.
    public Action<string>? Log { get; init; }
    public IScopedFleetRoster? AvailabilityRoster { get; init; }
    public LaunchSlotResponder? SlotResponder { get; init; }
    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly LocalApi.RefusalAudits refusals = new(clock ?? TimeProvider.System);

    // True when the request names a host other than this one (by device id or node id): the local grant path never serves it.
    public bool IsRemote(string? target) => IsRemote(link.Self, target);
    public static bool IsRemote(string self, string? target) =>
        target is not null && !(self.Length >= 16 && (target == self || target == "agent_bridge_" + self[..16]));

    // ILiteMode.On is the remote-launch kill switch on the source host: it reads the agentMessaging.remote setting and any recorded lite kill, the same check
    // AgentLiteSender makes for messaging, and it is made before AND after signing and while waiting for the reply.
    bool On() => mode.On;

    public async Task<FleetLaunchReceipt> SendAsync(AgentCredential caller, FleetLaunchInput input, CancellationToken ct)
    {
        // #6839 (owner ruling): a peer still in its restart replay warm-up refused a verified envelope before any effect, so the same request id is sent
        // again with a fresh envelope until the warm-up (120 s + 30 s skew) has passed. Every attempt makes every pre-send check again, on the first
        // attempt's account, source and target; only `warming-up` is retried, never another refusal or an unconfirmed result. The interval (60 s, the
        // receiver's RateCap window) puts at most one refusal per launch in any window, so up to RateCap.PerMinute (6) concurrent launches to one restarting
        // peer never hit its refusal cap; the send at +180 s lands after the warm-up. A peer still warming up at the end is reported as `warming-up`.
        // Whether retry k is made depends only on its slot, start + k * 60 s from the FIRST send, so slow attempts cannot skip the last one. It is sent
        // no earlier than its slot AND 60 s after the previous refusal was received: the receiver records a refusal before replying, so its refusals of
        // this launch are always at least one RateCap window apart, however long signing, the roster read or the relay open took.
        var start = time.GetUtcNow();
        Pin? pin = null;
        for (var k = 1; ; k++)
        {
            var cause = new System.Runtime.CompilerServices.StrongBox<string?>();
            var attempted = time.GetTimestamp();
            var (receipt, sent) = await AttemptAsync(caller, input, pin, ct, cause);
            AgentPipeLaunch.Write(Log, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"fleet remote launch: request={input.Request:D} target={Short(input.Target)} attempt={k} outcome={receipt.Result.Outcome.ToString().ToLowerInvariant()} {(cause.Value is { } why ? "cause=" + why : "reason=" + (receipt.Reason ?? "none"))} ms={(long)time.GetElapsedTime(attempted).TotalMilliseconds}"));
            var refused = time.GetUtcNow();
            pin ??= sent;
            var slot = start + k * WarmUpRetryEvery;
            if (receipt.Result.Outcome != LaunchOutcome.Refused || receipt.Reason != "warming-up" || sent is null
                || slot > start + WarmUpRetryBudget) { return receipt; }
            var due = slot > refused + WarmUpRetryEvery ? slot : refused + WarmUpRetryEvery;
            try { if (due - time.GetUtcNow() is var wait && wait > TimeSpan.Zero) { await Task.Delay(wait, time, ct); } ct.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException) { return receipt; }
        }
    }

    // A device or node id shortened to its first eight hex digits, for logs.
    static string Short(string? target) => target is null ? "none" : (target.StartsWith("agent_bridge_", StringComparison.Ordinal) ? target[13..] : target) is { Length: >= 8 } id ? id[..8] : "other";

    async Task<(FleetLaunchReceipt Receipt, Pin? Sent)> AttemptAsync(AgentCredential caller, FleetLaunchInput input, Pin? pin, CancellationToken ct,
        System.Runtime.CompilerServices.StrongBox<string?> cause)
    {
        // A refusal before anything is sent is the source host's own refused use: it is audited here with the same row and the same hourly limiter every other
        // refused launch uses (LocalApi.AuditRefusal, the function the receiver audit of #4170 also writes through). Owner (Dec 14): a row that cannot be written is
        // logged and the refusal keeps its own reason; nothing was sent either way.
        (FleetLaunchReceipt, Pin?) Refuse(string reason)
        {
            if (audit is not null)
            {
                try { LocalApi.AuditRefusal(credentials.PrincipalOf(caller), caller.Chain, LaunchProtocol.Launch, JsonSerializer.SerializeToElement(input, ProtocolJson.Options), audit, reason, refusals); }
                catch (InvalidOperationException) { AgentPipeLaunch.Write(Log, $"fleet remote launch: request={input.Request:D} refused {reason}; its refusal audit row was not written"); }
            }
            return (FleetGrantLaunch.Receipt(null, new(LaunchOutcome.Refused), input, reason), null);
        }
        if (!On()) { return Refuse("kill-switch"); }
        var account = link.Account;
        if (string.IsNullOrEmpty(account)) { return Refuse("target-offline"); }
        // A warm-up retry is the same operation: it goes only from the same account and device to the same target device.
        if (pin is { } same && (account != same.Account || link.Self != same.Self)) { return Refuse("policy"); }
        GrantSubject subject;
        // S3 row 2: the caller is verified alive at or after this instant (LaunchSlotResponder.Remember).
        var aliveAt = time.GetUtcNow();
        try { subject = FleetGrantLaunch.Subject(credentials, account, link.Self, caller, FleetGrantLaunch.Ungranted(input)); }
        catch (FleetLaunchDenied) { return Refuse("policy"); }
        var signed = signer();
        // Making the key can wait on its file lock: a kill, a settings change or a caller that lapsed meanwhile signs and sends nothing.
        if (!On()) { return Refuse("kill-switch"); }
        if (signed is not { } sign) { return Refuse("policy"); }
        try { FleetGrantLaunch.Subject(credentials, account, link.Self, caller, FleetGrantLaunch.Ungranted(input)); }
        catch (FleetLaunchDenied) { return Refuse("policy"); }
        HashSet<string>? available = null;
        string? unread = null;
        var source = link.Self;
        if (AvailabilityRoster is { } roster)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), time);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            using var fresh = RegistryReads.Scope(true);
            // Eng (#7524 follow-up): a failed roster read is read once more within the same 30 s. Owner (Dec 14): a launch is never refused for the
            // host's own bookkeeping, so a roster that still can't be read only skips this precheck. The target must still be a present host, and an
            // offline one answers target-offline from the send itself.
            for (var read = 1; available is null && unread is null; read++)
            {
                try
                {
                    var snapshot = await roster.ReadScopedAsync(deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (snapshot.FleetScope != account) { return Refuse("policy"); }
                    available = (HashSet<string>)snapshot.CompleteRead(() => snapshot.Machines.Where(m => m.Online)
                        .Select(m => m.Id).ToHashSet(StringComparer.Ordinal));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
                    or InvalidOperationException or TimeoutException or OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) { return Refuse("unavailable"); }
                    var why = RosterCause(e);
                    // Dec 15: a sending host that has just restarted or updated is briefly still publishing its own registry update.
                    // That is waited out, a read every PendingRetry until the same 30 s deadline, not counted as one of the two failures.
                    // A permanent registry reason (unsupported) is not waited out: FleetList.TransientLookup decides, as fleet.find does.
                    if (why is "roster-publicationPending" or "roster-registryUnavailable" && FleetList.TransientLookup(e) && !deadline.IsCancellationRequested)
                    {
                        try { await Task.Delay(PendingRetry, time, deadline.Token); read--; continue; }
                        catch (OperationCanceledException) { }
                    }
                    if (ct.IsCancellationRequested) { return Refuse("unavailable"); }
                    if (read >= 2 || deadline.IsCancellationRequested) { unread = why; RosterRefused?.Invoke(why); }
                }
            }
            if (unread is not null)
            { AgentPipeLaunch.Write(Log, $"fleet remote launch: request={input.Request:D} target={Short(input.Target)} roster unread cause={unread}; sent without the availability precheck"); }
            // A fresh roster read may wait for a reconnect; authority and presence must still be current afterward.
            if (!On()) { return Refuse("kill-switch"); }
            if (link.Account != account || link.Self != source) { return Refuse("policy"); }
            try { FleetGrantLaunch.Subject(credentials, account, source, caller, FleetGrantLaunch.Ungranted(input)); }
            catch (FleetLaunchDenied) { return Refuse("policy"); }
        }
        var device = Resolve(input.Target);
        if (device is null) { return Refuse(input.Target is null ? "policy" : "target-offline"); }
        if (device == link.Self || pin is { } to && device != to.Device) { return Refuse("policy"); }
        if (available is not null && !available.Contains(device)) { return Refuse("target-offline"); }

        // Generation 0: the sender never learns the grant generation (person-only state); the receiver fences on its own (G5).
        var payloadSha = FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options));
        var body = new FleetActionBody(account, link.Self, FleetActionEnvelope.SubjectDigest(subject.Account, subject.SourceHost,
            subject.Session, subject.Credential, subject.ProcessInstance.Pid, subject.ProcessInstance.StartedAt.UtcTicks), device,
            FleetActionEnvelope.LaunchAction, input.Grant.ToString("D"), 0, input.Request, FleetActionEnvelope.NewNonce(),
            time.GetUtcNow() + Lifetime, payloadSha);
        JsonElement request;
        try
        {
            var envelope = FleetActionEnvelope.Seal(body, sign.Sign);
            var point = Codec.Base64Url(sign.Point);
            // Phase 1 (#6381, #6384): no grant names the subject, so it travels beside the envelope that signs its digest.
            request = FleetGrantLaunch.Ungranted(input)
                ? JsonSerializer.SerializeToElement(new { envelope, launch = input, signPoint = point, subject = FleetGrantLaunch.StatedSubject.Of(subject) },
                    ProtocolJson.Options)
                : JsonSerializer.SerializeToElement(new { envelope, launch = input, signPoint = point }, ProtocolJson.Options);
        }
        catch (ArgumentException) { return Refuse("policy"); }
        // S3 row 2: the target revalidates this exact binding at its start slot; the binding is the admitted payload's digest.
        SlotResponder?.Remember(new(account, source, device, input.Request, payloadSha, input.Grant, new(subject.Account, subject.SourceHost,
            subject.Session, subject.Credential, subject.ProcessInstance.Pid, subject.ProcessInstance.StartedAt)), caller, FleetGrantLaunch.Ungranted(input), aliveAt);

        // From here a request may have reached the peer: any failure, a cancel, or a kill while waiting is unconfirmed, never a resend with a fresh nonce.
        try
        {
            var (reply, _) = await RequestWatchedAsync(device, account, FleetRemoteLaunch.Op, request, ct);
            if (input.WatchUntil is not null && (!credentials.IsLive(caller) || link.Account != account))
            { return Refuse("policy"); }
            var receipt = FleetLaunchCommands.ReadReceipt(reply);
            // The peer's receipt is rebuilt from fixed fields only (outcome, canonical session id, permissions, counters, a fixed reason code): no free-text
            // reason, no peer cwd or trust question is passed through. Anything that does not fit is not a result this host can show.
            return Normalize(receipt, input) is { } peer ? (peer, (account, source, device)) : Unconfirmed("invalid-receipt");
        }
        catch (LitePeerNotTrustedException) { return Refuse("peer-not-trusted"); }
        catch (LitePeerOfflineException) { return Refuse("target-offline"); }
        catch (Exception e) { return Unconfirmed(e.GetType().Name); }

        (FleetLaunchReceipt, Pin?) Unconfirmed(string why)
        {
            cause.Value = why;
            return (FleetGrantLaunch.Receipt(null, new(LaunchOutcome.Unconfirmed), input, null), null);
        }
    }

    // Owner, Dec 13 (Phase 1 is grantless): `fleet end --target` by the target's own launch record (FleetStopCommands decides what is sent).
    // Sealed and sent once like a launch, with the subject stated beside the envelope; no warm-up retry, the end being repeatable by request id.
    // Anything after the send that is not a well-formed receipt is unconfirmed, never retried.
    // `stillChief` re-reads this host's Chief role (#10503): the Chief may send an end at any scope, only while it is still the Chief
    // before signing and after, and its role withdrawn while the answer is awaited cancels it.
    // `machine` re-reads this host's own off-switches (FleetStopCommands.MachineOff) with the lite kill; `admittedChief`: FleetStopCommands
    // admitted the end for the Chief, so it is sent only as the Chief's, never downgraded to the caller's own standing.
    // `restrictionsOff` re-reads this host's agents.restrictions, as a local by-record end does (FleetStopCommands): with restrictions on
    // (or unread, null) only a depth-0 launch-scoped caller may send one, checked before signing and again before sending; with them off it
    // still needs read+reply+launch (adopted included), never read or read+reply (#10240).
    public async Task<FleetStopReceipt> SendEndAsync(AgentCredential caller, FleetStopInput input, Func<bool>? stillChief, CancellationToken ct,
        Func<bool>? restrictionsOff = null, Func<bool>? machine = null, bool admittedChief = false)
    {
        bool Ungranted() => restrictionsOff?.Invoke() == true;
        FleetStopReceipt Done(string outcome, string? reason, string? session = null) => new(input.Request, input.Grant, 0, outcome, reason, session);
        // As for a launch, a refusal before anything is sent is this host's own refused use, audited with the same row and hourly limiter;
        // if the row cannot be written, that is the refusal.
        FleetStopReceipt Refuse(string reason)
        {
            if (audit is not null)
            {
                try { LocalApi.AuditRefusal(credentials.PrincipalOf(caller), caller.Chain, Ops.SessionStop, JsonSerializer.SerializeToElement(input, ProtocolJson.Options), audit, reason, refusals); }
                catch (InvalidOperationException) { return Done("refused", "audit-unavailable"); }
            }
            return Done("refused", reason);
        }
        bool Open() => On() && machine?.Invoke() != false;
        if (!Open()) { return Refuse("kill-switch"); }
        // #10503: the Chief ends by record at whatever scope its launch gave it; stillChief re-reads the role before signing and after.
        // Only an end admitted for the Chief is sent as one: a role set after admission never promotes it (no Chief audit row was written).
        var chief = admittedChief && stillChief?.Invoke() == true;
        if (admittedChief && !chief) { return Refuse("policy"); }
        var account = link.Account;
        var device = Resolve(input.Target);
        if (string.IsNullOrEmpty(account) || device is null) { return Refuse("target-offline"); }
        if (device == link.Self || input.Grant != Guid.Empty || caller.Scope != AgentProtocol.ScopeReadReplyLaunch && !chief) { return Refuse("policy"); }
        GrantSubject subject;
        try { subject = FleetGrantLaunch.Subject(credentials, account, link.Self, caller, Ungranted() || chief); }
        catch (FleetLaunchDenied) { return Refuse("policy"); }
        var signed = signer();
        // Making the key can wait on its file lock: a kill, a caller that lapsed or a Chief role withdrawn meanwhile signs and sends nothing.
        if (!Open()) { return Refuse("kill-switch"); }
        if (signed is not { } sign || !credentials.IsLive(caller) || link.Account != account) { return Refuse("policy"); }
        if (chief && stillChief?.Invoke() != true) { return Refuse("policy"); }
        try { FleetGrantLaunch.Subject(credentials, account, link.Self, caller, Ungranted() || chief); }
        catch (FleetLaunchDenied) { return Refuse("policy"); }
        if (input.ChiefOverride == true && stillChief?.Invoke() != true) { return Refuse("person-required"); }
        // The receiver ends only on its own device id, so the payload it verifies names that, never a node id.
        var end = input with { Target = device };
        JsonElement request;
        try
        {
            var body = new FleetActionBody(account, link.Self, FleetActionEnvelope.SubjectDigest(subject.Account, subject.SourceHost, subject.Session,
                subject.Credential, subject.ProcessInstance.Pid, subject.ProcessInstance.StartedAt.UtcTicks), device, FleetActionEnvelope.EndAction,
                end.Grant.ToString("D"), 0, end.Request, FleetActionEnvelope.NewNonce(), time.GetUtcNow() + Lifetime,
                FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(end, ProtocolJson.Options)));
            request = JsonSerializer.SerializeToElement(new { envelope = FleetActionEnvelope.Seal(body, sign.Sign), end, signPoint = Codec.Base64Url(sign.Point),
                subject = FleetGrantLaunch.StatedSubject.Of(subject) }, ProtocolJson.Options);
        }
        catch (ArgumentException) { return Refuse("policy"); }
        // Jz-6D: sealing signs with the key, which can wait too; a kill, an off-switch or a Chief role withdrawn meanwhile sends nothing.
        if (!Open()) { return Refuse("kill-switch"); }
        if (chief && stillChief?.Invoke() != true) { return Refuse("policy"); }
        // From here the end may have reached the peer: a kill, or a sealed Chief attestation whose role is withdrawn, while the relay opens or the answer
        // is awaited cancels it, reported unconfirmed.
        Func<bool>? hold = chief || input.ChiefOverride == true ? () => stillChief?.Invoke() == true : null;
        try
        {
            var (reply, cancelled) = await RequestWatchedAsync(device, account, FleetRemoteEnd.Op, request, ct, hold);
            if (cancelled) { return Done("unconfirmed", "unavailable"); }
            var r = reply.Deserialize<FleetStopReceipt>(ProtocolJson.Options);
            string? session = r?.SessionId is { } full && Guid.TryParseExact(full, "D", out var id) && id != Guid.Empty ? id.ToString("D") : null;
            // Fixed fields only: an outcome, a known refusal code and a canonical session id; ended only for the very session asked for.
            return r is null || r.Request != input.Request || r.Grant != input.Grant ? Done("unconfirmed", "unavailable")
                : r.Outcome == "ended" && r.Reason is null && session is not null && string.Equals(session, input.Session, StringComparison.OrdinalIgnoreCase)
                    ? Done("ended", null, session)
                : r.Outcome == "refused" && r.Reason is { } why && FleetEndCommands.Reasons.Contains(why, StringComparer.Ordinal) ? Done("refused", why, session)
                : Done("unconfirmed", "unavailable", session);
        }
        catch (LitePeerNotTrustedException) { return Refuse("peer-not-trusted"); }
        catch (LitePeerOfflineException) { return Refuse("target-offline"); }
        catch (Exception) { return Done("unconfirmed", "unavailable"); }
    }

    // One relay request, cancelled if the lite kill turns on, or `hold` stops holding, while the relay opens or the answer is awaited (checked every tick).
    // `Cancelled` also reports a request cancelled, killed or no longer held by the time its answer is back, even if the link completed it.
    async Task<(JsonElement Reply, bool Cancelled)> RequestWatchedAsync(string device, string account, string op, JsonElement request, CancellationToken ct,
        Func<bool>? hold = null)
    {
        bool Holds() => On() && hold?.Invoke() != false;
        using var flight = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watching = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            try
            {
                using var tick = new PeriodicTimer(watchEvery ?? TimeSpan.FromMilliseconds(500));
                while (await tick.WaitForNextTickAsync(watching.Token))
                {
                    if (!Holds()) { flight.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
        });
        JsonElement reply;
        try { reply = await link.RequestAsync(device, account, op, request, flight.Token); }
        finally { watching.Cancel(); await watcher; }
        return (reply, flight.IsCancellationRequested || !Holds());
    }

    internal static FleetLaunchReceipt? Normalize(FleetLaunchReceipt? r, FleetLaunchInput input)
    {
        if (r is null || r.Request != input.Request || r.Grant != input.Grant || r.Result is null || !Enum.IsDefined(r.Result.Outcome) || r.Generation < 0
            || r.Permissions is not (null or "ask" or "allowAll")) { return null; }
        string? session = null;
        if (r.Result.Session is { } full)
        {
            if ((!Guid.TryParseExact(full, "D", out var id) && !Guid.TryParseExact(full, "N", out id)) || id == Guid.Empty) { return null; }
            session = id.ToString("D");
        }
        if (r.Registered && (r.Result.Outcome != LaunchOutcome.Started || session is null || r.Permissions is null)) { return null; }
        var caps = r.Caps;
        // Sanitizing invalid caps or an unknown reason must never manufacture legacy registration proof.
        if (caps is { } c && (c.Hourly is <= 0 or > 1000 || c.Daily is <= 0 or > 5000 || c.Live is <= 0 or > 100)) { return null; }
        // Only a granted receipt needs the legacy marker; a grantless Started receipt never carries caps or a reason.
        if (r.Registered && input.Grant != Guid.Empty && caps is null && r.Reason != "policy") { return null; }
        var usage = r.Usage is { } u && u.Hourly >= 0 && u.Daily >= 0 && u.Live >= 0 ? u : null;
        // A reason outside the fixed codes is never shown: an unknown one becomes the generic code, "unconfirmed" for an
        // unconfirmed result and "policy" for any other. The result's text is dropped, but a Copilot account refusal's validated cause (#9088).
        var code = r.Reason is null ? null : FleetLaunchCommands.Reasons.Contains(r.Reason, StringComparer.Ordinal) ? r.Reason
            : r.Result.Outcome == LaunchOutcome.Unconfirmed ? "unconfirmed" : "policy";
        return new(input.Request, input.Grant, r.Generation, new(r.Result.Outcome, FleetLaunchCommands.Detail(code, r.Result.Reason)) { Session = session },
            r.Permissions, r.Registered, usage, caps, code);
    }

    // A 32-hex device id, or the 29-character node id (agent_bridge_ + first 16 hex) resolved against present hosts only.
    // RosterStats: each launch whose roster read failed (its availability precheck skipped), by its cause.
    internal Action<string>? RosterRefused { get; init; }

    string? Resolve(string? target)
    {
        if (target is null) { return null; }
        var hosts = link.Presence.Where(p => p.Kind == "host").Select(p => p.Id).ToList();
        if (Wire.IsDeviceId(target)) { return target == link.Self || hosts.Contains(target) ? target : null; }
        if (target.Length != 29 || !target.StartsWith("agent_bridge_", StringComparison.Ordinal)) { return null; }
        var matches = hosts.Where(id => id.StartsWith(target[13..], StringComparison.Ordinal)).Distinct().ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    // Which roster refusal stopped a launch, as a fixed word for the sending host's log line (Dec 15: the type alone,
    // roster-InvalidOperationException, could not say which of eight refusals it was). Never the message, which can name accounts.
    internal static readonly TimeSpan PendingRetry = TimeSpan.FromMilliseconds(250);

    internal static string RosterCause(Exception e) => "roster-" + (e.Message switch
    {
        var m when m.StartsWith("refused: off:", StringComparison.Ordinal) => "off",
        var m when m.StartsWith("refused: notConnected:", StringComparison.Ordinal) => "notConnected",
        var m when m.StartsWith("refused: notSameAccount:", StringComparison.Ordinal) => "notSameAccount",
        var m when m.Contains("isn't connected to the relay", StringComparison.Ordinal) => "disconnected",
        var m when m.Contains("connection changed", StringComparison.Ordinal) => "connectionChanged",
        var m when m.Contains("account changed", StringComparison.Ordinal) || m.Contains("no authenticated account scope", StringComparison.Ordinal) => "accountChanged",
        var m when m.Contains("still being published", StringComparison.Ordinal) => "publicationPending",
        var m when m.Contains("local fleet registry unavailable", StringComparison.Ordinal) => "registryUnavailable",
        var m when m.Contains("membership changed", StringComparison.Ordinal) => "membershipChanged",
        var m when m.Contains("retained fleet", StringComparison.Ordinal) => "retainedChanged",
        _ => e.GetType().Name,
    });
}

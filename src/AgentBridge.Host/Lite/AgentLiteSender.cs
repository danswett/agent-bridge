using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Protocol;
using Codec = AgentBridge.Roster.Codec;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// The relay raised Undeliverable, or the peer could not be reached at all: nothing was sent.
public sealed class LitePeerOfflineException(string message) : Exception(message)
{
    // What the sender's custody did with it (#6952): None or Released is undeliverable, Held pending, Kept unconfirmed.
    public LiteCustodyFate Fate { get; init; }
}
// A present host that is not a trusted own-account peer (G9c2): the sender refuses it as peer-not-trusted and sends nothing.
// Code is the same-person rule's named refusal (notSameAccount or notPeer) when a lite send raised it (#5881).
public sealed class LitePeerNotTrustedException(string message, string? code = null) : Exception(message)
{
    public string Code { get; } = code ?? LiteReceiver.NotPeer;
}

// What the sender needs of the relay link: who this host is, who is present, and one request to a peer.
// The real one is RelayLiteLink; tests use a fake channel. SendAsync must honour `ct`: the 10 s limit and
// a mode switched off both arrive as a cancelled token.
public interface ILiteLink
{
    string Self { get; }
    string Account { get; }
    IReadOnlyList<PresenceEntry> Presence { get; }
    Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct);
}

// AP5-lite L3 (#728, #1351): sends a signed own-agent envelope to a present host of the same account (no pin) and reports
// one typed outcome. Never resends, and never reports delivered without the receiver's acknowledgement.
public sealed class AgentLiteSender(
    ILiteMode mode, ILiteLink link, Func<AgentCredential, bool> credentialLive, Func<(IEnvelopeSigner Sign, byte[] Point)?> signer,
    byte[] staticPublic, TimeProvider? time = null, TimeSpan? ackTimeout = null, TimeSpan? watchEvery = null) : ILiteSender, ILiteReceipts
{
    public const string OfflineText = "that machine is offline; nothing was queued";
    public const string OfflineKept = "offline now, but an earlier or overlapping attempt with this request id may have arrived";
    public const string HeldText = "held: that machine is offline; this host keeps the message and sends it, same request id, when it is back";
    // #6952: how long a host last seen present still counts as briefly away (a restart or update), so a send to it is held, not refused.
    public static readonly TimeSpan Remembered = TimeSpan.FromHours(24);
    public const string NoCredential = "credential", NoSigner = "no-sign-key", NotPeer = LiteReceiver.NotPeer, Malformed = LiteReceiver.Malformed, BadMachine = "badMachine", NoSuchMachine = "noSuchMachine";
    public const int MaxReceiptRecords = 64, MaxTotalReceiptRecords = 256;
    public const string TimedOut = "timeout", ModeSwitchedOff = "mode switched off", ChannelLost = "channel lost", BadAck = "unreadable acknowledgement", UnprovenRefusal = "unproven refusal";

    readonly TimeProvider time = time ?? TimeProvider.System;
    readonly string machine = Wire.DeviceId(staticPublic);
    readonly TimeSpan ackTimeout = ackTimeout ?? TimeSpan.FromSeconds(10);
    readonly TimeSpan watchEvery = watchEvery ?? TimeSpan.FromMilliseconds(500);
    readonly string instance = Codec.Base64Url(RandomNumberGenerator.GetBytes(12));
    static readonly string Zero12 = Codec.Base64Url(new byte[12]);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> seen = new(StringComparer.Ordinal);

    // Records which hosts are present now for this account and forgets any not seen for Remembered (memory only: a sender restart forgets).
    internal void Observe()
    {
        var now = time.GetUtcNow();
        var account = link.Account;
        foreach (var p in link.Presence) { if (p.Kind == "host") { seen[account + "/" + p.Id] = now; } }
        foreach (var (id, at) in seen) { if (now - at > Remembered) { seen.TryRemove(id, out _); } }
    }

    internal RelayMessageSender? Relay { get; init; }

    // Stable sender ownership survives credential replacement and evictable lookup records; late envelopes can leave a 150 s receipt.
    sealed record Sent(string Credential, string Account, string Request, string Machine, string Session, string Digest, DateTimeOffset Until);
    static string Digest(string? text) => Codec.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? "")));
    readonly object recordsGate = new();
    readonly List<Sent> records = [];
    readonly Dictionary<(string Account, string Sender, string Request), Sent> bindings = [];

    string? Remember(string tag, string sender, string account, string request, LiteSendInput input, long issuedAt, bool lookup = true)
    {
        lock (recordsGate)
        {
            var now = time.GetUtcNow(); records.RemoveAll(s => s.Until <= now);
            var until = DateTimeOffset.FromUnixTimeSeconds(issuedAt).AddSeconds(EnvelopeBody.MaxLifetimeSeconds);
            var sent = new Sent(tag, account, request, input.Machine, input.Session, Digest(input.Text), until);
            if (!lookup)
            {
                foreach (var key in bindings.Where(p => p.Value.Until <= now).Select(p => p.Key).ToList()) { bindings.Remove(key); }
                var id = (account, sender, request);
                if (bindings.TryGetValue(id, out var prior) && (prior.Machine != sent.Machine || prior.Session != sent.Session || prior.Digest != sent.Digest)) { return "requestReused"; }
                if (!bindings.ContainsKey(id) && bindings.Count >= ReplayStore.Max) { return "requestCapacity"; }
                bindings[id] = sent with { Until = until.AddSeconds(UnverifiedEnvelope.MaxSkewSeconds) + ReplayStore.Lifetime };
                return null;
            }
            if (until <= now) { return null; }
            if (records.Count(s => s.Credential == tag) >= MaxReceiptRecords) { records.RemoveAt(records.FindIndex(s => s.Credential == tag)); }
            if (records.Count >= MaxTotalReceiptRecords) { records.RemoveAt(0); }
            records.Add(sent);
            return null;
        }
    }

    Sent? Recorded(AgentCredential caller, string request)
    {
        lock (recordsGate)
        {
            var now = time.GetUtcNow(); records.RemoveAll(s => s.Until <= now);
            var owned = records.Where(s => s.Credential == Tag(caller.Id) && s.Request == request);
            return owned.LastOrDefault(s => s.Account == link.Account) ?? owned.LastOrDefault();
        }
    }

    async Task WatchModeAsync(Func<bool> open, CancellationTokenSource flight, Action switchedOff, CancellationToken stopping)
    {
        try
        {
            using var tick = new PeriodicTimer(watchEvery, time);
            while (await tick.WaitForNextTickAsync(stopping).ConfigureAwait(false))
            {
                if (!open()) { switchedOff(); flight.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    internal static bool ValidRequest(string? request) =>
        Guid.TryParseExact(request, "D", out var id) && id != Guid.Empty && id.ToString("D") == request;

    public async Task<LiteOutcome> SendAsync(AgentCredential caller, LiteSendInput input, CancellationToken ct)
    {
        // Off still echoes a valid caller ID, so the caller can correlate the failure with its request.
        if (!mode.On) { return new LiteOutcome(LiteKind.Off, "off", ValidRequest(input.Request) ? input.Request! : ""); }
        DeliveryPriorityRequest.Validate(input.Priority, input.Reason, input.Topic);
        var request = input.Request ?? Guid.NewGuid().ToString("D");
        // Every refusal made here is local and before anything left this host; a receiver's refusal is built at the ack below.
        LiteOutcome Out(LiteKind kind, string? code) => new(kind, code, request) { NothingSent = kind == LiteKind.Refused };

        if (input.Request is not null && !ValidRequest(input.Request)) { return Out(LiteKind.Refused, "badRequest"); }
        if (input.ReplyTo == Guid.Empty || input.ReplyTo is not null && (caller.Kind != "session" || !FleetSessionId.IsCanonical(caller.Session)))
        { return Out(LiteKind.Refused, "badReplyTo"); }
        if (string.IsNullOrEmpty(input.Text) || input.Text.Length > LiteReceiver.MaxText || string.IsNullOrEmpty(input.Session)) { return Out(LiteKind.Refused, Malformed); }
        // Checked afresh, before anything is signed: a credential revoked or expired since the pipe call signs nothing.
        var script = caller.Kind == "script";
        if ((script ? !AgentCredentials.ValidScript(caller, machine)
            : caller.Kind != "session" || string.IsNullOrEmpty(caller.Session) || caller.Principal is not null)
            || !credentialLive(caller)) { return Out(LiteKind.Refused, NoCredential); }

        // Presence comes from the relay; names are display only and cannot retarget an absent device ID.
        // One account is read here and held through signing and the opened channel, so a sign-in meanwhile sends nothing.
        var account = link.Account;
        if (!Wire.IsDeviceId(input.Machine)) { return Out(LiteKind.Refused, MachineRefusal(input.Machine, BadMachine, "must be an exact device ID; names never route")); }
        // #6873: a send that leaves this host also needs the fleet relay flag; every later check and the watch below read Open().
        var relayed = input.Machine != link.Self;
        bool Open() => relayed && mode is FleetMode fleet ? fleet.RelayOn : mode.On;
        if (!Open()) { return Out(LiteKind.Off, "off"); }
        // X2b: a composed relay route takes another machine's plain agent message whether or not the target is present now.
        if (Relay is { } relay && !script && input is { Priority: "normal", Reason: null, Topic: null, SentAt: null, ReplyTo: null } && input.Machine != link.Self && !string.IsNullOrEmpty(account))
        { return await relay.SendAsync(account, machine, caller.Session, input, request, Open, () => credentialLive(caller), ct).ConfigureAwait(false); }
        Observe();
        var ids = input.Machine == link.Self ? [link.Self]
            : link.Presence.Where(p => p.Kind == "host" && p.Id == input.Machine).Select(p => p.Id).Distinct().ToList();
        if (string.IsNullOrEmpty(account)) { return Out(LiteKind.Undeliverable, OfflineText); }
        // #6952: an agent's send to a host present lately but away now (restarting, updating) is held in custody, not refused; a retry of a
        // request custody already holds is answered from that custody (held or unconfirmed), however long ago the host was seen.
        Func<string, string, object, CancellationToken, Task<LiteAck>> send = link.SendAsync;
        if (ids.Count == 0 && !script && link is CustodialLiteLink custodial && !string.IsNullOrEmpty(account)
            && (seen.ContainsKey(account + "/" + input.Machine) || input.Request is { } held && custodial.Holds(Guid.ParseExact(held, "D"))))
        { (ids, send) = ([input.Machine], custodial.HoldAbsentAsync); }
        if (ids.Count == 0) { return Out(LiteKind.Refused, MachineRefusal(input.Machine, NoSuchMachine, "is unknown or offline; nothing was queued")); }
        var peerId = ids[0];
        var signed = signer();
        // Making the key can wait up to 30 s on its file lock; messaging turned off or a caller that lapsed meanwhile signs nothing.
        if (!Open()) { return Out(LiteKind.Off, "off"); }
        if (signed is not { } key) { return Out(LiteKind.Refused, NoSigner); }
        if (!credentialLive(caller)) { return Out(LiteKind.Refused, NoCredential); }

        var from = new LiteSender(account, link.Self, Codec.Base64Url(SHA256.HashData(staticPublic)), caller.Session, script ? "" : instance,
            Codec.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(caller.Id))[..16]), script ? "" : "agent", script ? "" : "agent-bridge",
            script ? "script" : "agent", script ? caller.Principal : null);
        return await FlyAsync(from, input, request, peerId, account, key, Open, send, ct, Tag(caller.Id), caller.Principal ?? caller.Session).ConfigureAwait(false);
    }

    // The credential tag the envelope signs for an agent (its id's hash), which a custody resend still carries: receipts are kept by it.
    static string Tag(string credentialId) => Codec.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(credentialId))[..16]);

    // LiteSenderResend: a held item proven never to have left is sent again under its request id, re-sealed for the principal it was
    // first sealed with (this host, its session and credential tag). A script's item, one held before items carried that, a host or
    // account not present now, no custodial link, and messaging off all skip it (null); the receiver dedups by request id. The custodial
    // link re-checks, atomically with the attempt, that the item is still held and idle (else refused CustodialLiteLink.Stale).
    internal async Task<LiteOutcome?> ResendAsync(LiteCustodyItem item, CancellationToken ct)
    {
        bool Open() => mode is FleetMode fleet ? fleet.RelayOn : mode.On;
        if (link is not CustodialLiteLink custodial || item is not { Kind: "agent", Credential: { } credential } || !mode.On || !Open() || item.Peer == link.Self || link.Account != item.Account
            || !link.Presence.Any(p => p.Kind == "host" && p.Id == item.Peer) || signer() is not { } key || !Open()) { return null; }
        var from = new LiteSender(item.Account, link.Self, Codec.Base64Url(SHA256.HashData(staticPublic)), item.Sender, instance, credential, "agent", "agent-bridge", "agent");
        var input = new LiteSendInput(item.Peer, item.Session, item.Text, item.At.ToUnixTimeSeconds(), item.Priority, item.Reason, item.Request.ToString("D"), item.Topic, item.ReplyTo);
        return await FlyAsync(from, input, input.Request!, item.Peer, item.Account, key, Open, custodial.ResendAsync, ct, credential, item.Sender).ConfigureAwait(false);
    }

    async Task<LiteOutcome> FlyAsync(LiteSender from, LiteSendInput input, string request, string peerId, string account, (IEnvelopeSigner Sign, byte[] Point) key,
        Func<bool> Open, Func<string, string, object, CancellationToken, Task<LiteAck>> send, CancellationToken ct, string tag, string sender)
    {
        long issuedAt = 0;
        // An unconfirmed send keeps a small record for agent.receipt (#3891); so does a receiver's refusal, which an expects-reply pipe reports unconfirmed.
        LiteOutcome Out(LiteKind kind, string? code) { if (kind == LiteKind.Unconfirmed) { Remember(tag, sender, account, request, input, issuedAt); } return new(kind, code, request) { NothingSent = kind == LiteKind.Refused }; }
        LiteOutcome ReceiverRefused(string code) { Remember(tag, sender, account, request, input, issuedAt); return new(LiteKind.Refused, code, request); }
        var data = Encoding.UTF8.GetBytes(input.Text);
        byte[] envelope;
        issuedAt = time.GetUtcNow().ToUnixTimeSeconds();
        try { envelope = LiteProfile.Seal(from, new LiteTarget(peerId, input.Session, Zero12), request, data, issuedAt, key.Sign); }
        catch (EnvelopeException) { return Out(LiteKind.Refused, Malformed); }
        if (Remember(tag, sender, account, request, input, issuedAt, lookup: false) is { } refusal) { return Out(LiteKind.Refused, refusal); }

        using var timeout = new CancellationTokenSource(ackTimeout, time);
        using var flight = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var watching = new CancellationTokenSource();
        var switchedOff = false;
        // The mode can be turned off while we wait; the receiver may already have typed the text, so that is unconfirmed.
        async Task WatchAsync()
        {
            try
            {
                using var tick = new PeriodicTimer(watchEvery, time);
                while (await tick.WaitForNextTickAsync(watching.Token).ConfigureAwait(false))
                {
                    if (!Open()) { switchedOff = true; flight.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
        }
        var watcher = WatchAsync();
        LiteOutcome Unconfirmed(string code) => Out(LiteKind.Unconfirmed, switchedOff || !Open() ? ModeSwitchedOff : code);
        try
        {
            var message = new Dictionary<string, object?>
            {
                ["envelope"] = Codec.Base64Url(envelope), ["text"] = input.Text, ["killEpoch"] = mode.KillEpoch,
                ["signPoint"] = Codec.Base64Url(key.Point), ["sentAt"] = Math.Min(input.SentAt ?? issuedAt, issuedAt),
                ["priority"] = input.Priority, ["reason"] = input.Reason, ["topic"] = input.Topic,
            };
            if (input.ReplyTo is { } replyTo) { message["replyTo"] = replyTo; }
            var ack = await send(peerId, account, message, flight.Token).ConfigureAwait(false);
            if (ack.KillEpoch > mode.KillEpoch) { mode.RaiseEpoch(ack.KillEpoch); }
            if (switchedOff || !Open()) { return Out(LiteKind.Unconfirmed, ModeSwitchedOff); }
            // An off receiver refuses before parsing the envelope, so it has no verified request id.
            // Still a receiver refusal, so NothingSent stays false like the "refused" arm below (#5910).
            if (ack.Request == "" && ack.Status == "refused" && ack.Code == LiteReceiver.Off) { return ReceiverRefused(LiteReceiver.Off); }
            if (ack.Request != request) { return Out(LiteKind.Unconfirmed, BadAck); }
            if (input.ReplyTo is not null && ack.ReplyTo != input.ReplyTo && ack.Status is "delivered" or "pending" or "queued")
            { return Out(LiteKind.Unconfirmed, BadAck); }
            return (ack.Status switch
            {
                "delivered" => Out(LiteKind.Delivered, null) with { At = ack.At?.ToUniversalTime() },
                "pending" => Out(LiteKind.Pending, ack.Code),
                "queued" => Out(LiteKind.Queued, ack.Code),
                "unconfirmed" => Out(LiteKind.Unconfirmed, ack.Code),
                // The receiver's refusal is not proof nothing was typed (a fault or MayHaveBeenSent refusal), so NothingSent stays false.
                "refused" => ReceiverRefused(ack.Code ?? "refused"),
                _ => Out(LiteKind.Unconfirmed, BadAck),
            }) with { Attention = AgentBridge.Protocol.LaneDeliveryStop.IsText(ack.Attention) ? ack.Attention : null, ReplyTo = ack.ReplyTo };
        }
        catch (LitePeerOfflineException e)
        { return switchedOff || !Open() ? Out(LiteKind.Unconfirmed, ModeSwitchedOff) : e.Fate switch { LiteCustodyFate.Held => Out(LiteKind.Pending, HeldText) with { ReplyTo = input.ReplyTo }, LiteCustodyFate.Kept => Out(LiteKind.Unconfirmed, OfflineKept), _ => Out(LiteKind.Undeliverable, OfflineText) }; }
        // Not this person's present host (#5881): refused before anything was sent, with the same-person rule's own code.
        catch (LitePeerNotTrustedException e) { return Out(LiteKind.Refused, e.Code); }
        // The sender's own custody could not hold it (#6399): refused before anything left this host.
        catch (LiteCustodyException e) { return Out(LiteKind.Refused, e.Code); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Unconfirmed(TimedOut); }
        catch (TimeoutException) { return Unconfirmed(TimedOut); }
        catch (Exception e) when (e is not OperationCanceledException) { return Unconfirmed(ChannelLost); }
        // The watcher must be finished before the sources are disposed, or its next tick would fault unobserved.
        finally { watching.Cancel(); await watcher.ConfigureAwait(false); }
    }

    static readonly string[] ReceiptOutcomes = ["delivered", "refused", "pending", "queued", "unconfirmed", "in-flight"];

    // Asks the target what an unconfirmed send's first attempt became, with a signed probe that never types (#3875). Null: no such record (nothing is sent).
    // Only an answered receipt can say `refused`; any failure of the lookup itself is `unknown` ("lookup: ..."), so the send stays uncertain.
    public async Task<LiteReceiptReply?> ReceiptAsync(AgentCredential caller, string request, CancellationToken ct)
    {
        if (Recorded(caller, request) is not { } sent) { return null; }
        LiteReceiptReply Unknown(string? code) => new("unknown", code, request);
        // #6873: a probe to another host also needs the fleet relay flag, as the send it asks about did.
        bool Open() => mode.On && (sent.Machine == link.Self || mode is not FleetMode fleet || fleet.RelayOn);
        if (!Open()) { return Unknown("lookup: off"); }
        var script = caller.Kind == "script";
        if ((script ? !AgentCredentials.ValidScript(caller, machine)
            : caller.Kind != "session" || string.IsNullOrEmpty(caller.Session) || caller.Principal is not null)
            || !credentialLive(caller)) { return Unknown("lookup: " + NoCredential); }
        var (account, peerId) = (sent.Account, sent.Machine);
        if (link.Account != account) { return Unknown("lookup: " + LiteReceiver.NotSameAccount); }
        if (string.IsNullOrEmpty(account) || (peerId != link.Self && !link.Presence.Any(p => p.Kind == "host" && p.Id == peerId))) { return Unknown("lookup: offline"); }
        var signed = signer();
        if (!Open()) { return Unknown("lookup: off"); }
        if (link.Account != account) { return Unknown("lookup: " + LiteReceiver.NotSameAccount); }
        if (signed is not { } key) { return Unknown("lookup: " + NoSigner); }
        if (!credentialLive(caller)) { return Unknown("lookup: " + NoCredential); }

        var from = new LiteSender(account, link.Self, Codec.Base64Url(SHA256.HashData(staticPublic)), caller.Session, script ? "" : instance,
            Codec.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(caller.Id))[..16]), script ? "" : "agent", script ? "" : "agent-bridge",
            script ? "script" : "agent", script ? caller.Principal : null);
        byte[] envelope;
        try { envelope = LiteProfile.SealReceipt(from, new LiteTarget(peerId, sent.Session, Zero12), request, time.GetUtcNow().ToUnixTimeSeconds(), key.Sign); }
        catch (EnvelopeException) { return Unknown("lookup: " + Malformed); }

        // The limit runs on the injected clock like the record expiry and the mode watcher, as in SendAsync.
        using var timeout = new CancellationTokenSource(ackTimeout, time);
        using var flight = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var watching = new CancellationTokenSource();
        var switchedOff = false;
        var watcher = Task.Run(() => WatchModeAsync(Open, flight, () => switchedOff = true, watching.Token));
        try
        {
            var ack = await link.SendAsync(peerId, account, new { envelope = Codec.Base64Url(envelope), text = "", killEpoch = mode.KillEpoch, signPoint = Codec.Base64Url(key.Point) }, flight.Token);
            if (ack.KillEpoch > mode.KillEpoch) { mode.RaiseEpoch(ack.KillEpoch); }
            if (switchedOff || !Open()) { return Unknown("lookup: off"); }
            if (link.Account != account) { return Unknown("lookup: " + LiteReceiver.NotSameAccount); }
            if (ack.Request != request) { return Unknown("lookup: " + BadAck); }
            switch (ack.Status)
            {
                case "unknown": return Unknown(null);
                case "refused": return Unknown("lookup: refused:" + (ack.Code ?? "refused"));
                // Only this status says the first attempt was refused before anything typed (#3891).
                case "receipt-refused" when ack.DataSha256 == sent.Digest && ack.Code is { Length: > 0 } code && !code.Contains(':'): return new LiteReceiptReply("refused", code, request);
                // An older receiver's `refused:<code>` may be a refusal that typed, so it stays uncertain.
                case "receipt" when ack.Code is { Length: > 0 } code:
                    if (code.StartsWith("refused:", StringComparison.Ordinal) && code.Length > "refused:".Length) { return Unknown("lookup: " + UnprovenRefusal); }
                    return ack.DataSha256 == sent.Digest && ReceiptOutcomes.Contains(code) && code != "refused" ? new LiteReceiptReply(code, null, request) : Unknown("lookup: " + BadAck);
                default: return Unknown("lookup: " + BadAck);
            }
        }
        catch (LitePeerOfflineException) { return Unknown("lookup: offline"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Unknown("lookup: " + (switchedOff || !Open() ? "off" : TimedOut)); }
        catch (TimeoutException) { return Unknown("lookup: " + TimedOut); }
        catch (Exception e) when (e is not OperationCanceledException) { return Unknown("lookup: " + ChannelLost); }
        finally { watching.Cancel(); await watcher; }
    }

    internal static string MachineRefusal(string? machine, string code, string reason)
    {
        var id = machine is { Length: > 64 } ? machine[..(char.IsHighSurrogate(machine[63]) ? 63 : 64)] + "..." : machine ?? "<missing>";
        return $"refused: {code}: machine ID {JsonSerializer.Serialize(id)} {reason}";
    }

    // The host's own sender; credentials are judged by the store. Cross-machine sends go through the host's durable custody (#6399).
    public static AgentLiteSender ForHost(string profileFolder, ILiteMode mode, ILiteLink link, AgentCredentials? credentials, byte[] staticPublic, LiteSenderOutbox? outbox = null) =>
        new(mode, OperatingSystem.IsWindows() ? new CustodialLiteLink(link, outbox ?? new LiteSenderOutbox(profileFolder)) : link,
            c => credentials?.IsLive(c) == true, HostSigner(profileFolder, mode), staticPublic);

    // The agent signing key is made on first use while the mode is on (no pin or setup step), then held.
    // A damaged key file is refused, never replaced.
    public static Func<(IEnvelopeSigner Sign, byte[] Point)?> HostSigner(string profileFolder, ILiteMode mode)
    {
        AgentSignKey? key = null;
        var gate = new object();
        return () =>
        {
            lock (gate)
            {
                try { key ??= AgentSignKey.OpenOrCreate(profileFolder, mode.On); }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException) { return null; }
                return (new KeySigner(key), key.PublicPoint);
            }
        };
    }

    sealed class KeySigner(AgentSignKey key) : IEnvelopeSigner
    {
        public byte[] Sign(ReadOnlySpan<byte> message) => key.Sign(message);
    }
}

// The link on the live relay connection, attached and detached as the host connects and disconnects.
public sealed class RelayLiteLink(LiteReceiver? localReceiver = null, byte[]? localStatic = null, Func<string>? localAccount = null) : ILiteLink, IFleetLaunchLink
{
    sealed record Current(RelayClient Relay, ChannelHub Hub);
    Current? now;
    readonly byte[]? localStatic = localStatic?.ToArray();
    readonly string localId = localStatic is null ? "" : Wire.DeviceId(localStatic);

    public void Attach(RelayClient? relay, ChannelHub? hub) => Volatile.Write(ref now, relay is null || hub is null ? null : new Current(relay, hub));
    public string Self => now?.Relay.DeviceId ?? localId;
    public string Account => now?.Relay.AccountId ?? localAccount?.Invoke() ?? "";
    public IReadOnlyList<PresenceEntry> Presence => now?.Relay.Presence ?? [];
    public PresenceSnapshot? AuthenticatedPresence
    {
        get
        {
            var current = Volatile.Read(ref now);
            var snapshot = current?.Relay.Snapshot;
            return current is not null && !current.Relay.Completion.IsCompleted && snapshot?.Previous is not null
                && ReferenceEquals(current, Volatile.Read(ref now)) ? snapshot : null;
        }
    }

    // G9c2: one request to a present host of this account on its own channel, judged by the same own-peer rule as a lite send.
    // Nothing is sent to a peer the rule refuses; the channel is always closed; a failure after the send is the caller's to treat as unconfirmed.
    public async Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
    {
        var l = Volatile.Read(ref now) ?? throw new LitePeerOfflineException("not connected to the relay");
        if (peerId == l.Relay.DeviceId) { throw new LitePeerOfflineException("not another host"); }
        SecureChannel ch;
        try { ch = await l.Hub.OpenAsync(peerId, TimeSpan.FromSeconds(10)); }
        catch (IOException e) { throw new LitePeerOfflineException(e.Message); }
        try
        {
            var c = LiteChannel.Of(ch);
            if ((c.Account != account ? LiteReceiver.NotSameAccount : c.Untrusted) is { } why) { throw new LitePeerNotTrustedException($"not a present host of this account ({why})"); }
            var until = op == FleetRemoteLaunch.Op && request.TryGetProperty("launch", out var launch)
                && launch.TryGetProperty("watchUntil", out var watch) && watch.TryGetDateTimeOffset(out var deadline)
                ? deadline + AgentBridge.Protocol.LaunchWatch.ReplyMargin : (DateTimeOffset?)null;
            var responseTask = ch.RequestAsync(op, request, until is null ? TimeSpan.FromSeconds(30) : Timeout.InfiniteTimeSpan, ct);
            var response = until is { } at
                ? await AgentBridge.Protocol.LaunchWatch.UntilAsync(responseTask, at, TimeProvider.System, ct) : await responseTask;
            // The channel wraps a served reply as { ok, result }; the sender reads the bare result. Anything else is a lost answer.
            if (!response.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True || !response.TryGetProperty("result", out var result))
            { throw new IOException("the peer did not answer the launch"); }
            return result.Clone();
        }
        finally { await l.Hub.CloseAsync(ch); }
    }

    public async Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct)
    {
        if (localReceiver is not null && peerId == localId)
        {
            var currentAccount = localAccount?.Invoke() ?? "";
            if (string.IsNullOrEmpty(currentAccount) || account != currentAccount || Self != localId) { throw new LitePeerOfflineException("local account changed"); }
            ct.ThrowIfCancellationRequested();
            return await localReceiver.ReceiveAsync(new LiteChannel(localId, "host", localStatic, localId, currentAccount, true),
                JsonSerializer.SerializeToElement(request), ct);
        }
        var l = Volatile.Read(ref now) ?? throw new LitePeerOfflineException("not connected to the relay");
        return await SendAfterOpenAsync(l.Hub.OpenAsync(peerId, TimeSpan.FromSeconds(10)), ch =>
            // The opened channel is judged by the same rule the receiver uses; nothing is sent to a peer it refuses (#5881).
            SamePersonSend.SendAsync(LiteChannel.Of(ch), account, request, new RelayChannelDelivery(ch), ct), ch => l.Hub.CloseAsync(ch), ct);
    }

    internal static async Task<LiteAck> SendAfterOpenAsync<T>(
        Task<T> opening, Func<T, Task<LiteAck>> send, Func<T, Task> close,
        CancellationToken ct, Action<AggregateException>? faultObserved = null)
    {
        async Task<LiteAck> SendOpenedAsync()
        {
            T channel;
            try { channel = await opening; }
            catch (IOException e) { throw new LitePeerOfflineException(e.Message); }
            try
            {
                ct.ThrowIfCancellationRequested();
                return await send(channel);
            }
            finally { await close(channel); }
        }

        var sending = SendOpenedAsync();
        try { return await sending.WaitAsync(ct); }
        finally
        {
            // Opening cannot be cancelled. Its eventual channel must close, and faults after
            // the caller stops waiting must still be observed even without a test callback.
            _ = sending.ContinueWith(t =>
            {
                var failure = t.Exception!;
                faultObserved?.Invoke(failure);
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}

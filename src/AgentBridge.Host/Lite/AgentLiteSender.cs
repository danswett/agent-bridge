using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Delivery.Staging;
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

// u69 PR2b: what a long send needs of the link besides ILiteLink: the relay's blob store. The real one is RelayLiteLink.
public interface ILiteBlobLink
{
    // The largest stored blob the relay takes now; 0 when it has no blob store.
    long BlobMaxBytes { get; }
    Task<LiteBlob> PutAsync(string peerId, string path, CancellationToken ct);
    Task DeleteAsync(string blobId);
}
public sealed record LiteBlob(string Id, byte[] Key, byte[] Sha256, long Size);

// AP5-lite L3 (#728, #1351): sends a signed own-agent envelope to a present host of the same account (no pin) and reports
// one typed outcome. Never resends, and never reports delivered without the receiver's acknowledgement.
public sealed class AgentLiteSender(
    ILiteMode mode, ILiteLink link, Func<AgentCredential, bool> credentialLive, Func<(IEnvelopeSigner Sign, byte[] Point)?> signer,
    byte[] staticPublic, TimeProvider? time = null, TimeSpan? ackTimeout = null, TimeSpan? watchEvery = null) : ILiteSender
{
    public const string OfflineText = "that machine is offline; nothing was queued";
    public const string OfflineKept = "offline now, but an earlier or overlapping attempt with this request id may have arrived";
    public const string HeldText = "held: that machine is offline; this host keeps the message and sends it, same request id, when it is back";
    // #6952: how long a host last seen present still counts as briefly away (a restart or update), so a send to it is held, not refused.
    public static readonly TimeSpan Remembered = TimeSpan.FromHours(24);
    public const string NoCredential = "credential", NoSigner = "no-sign-key", NotPeer = LiteReceiver.NotPeer, Malformed = LiteReceiver.Malformed, BadMachine = "badMachine", NoSuchMachine = "noSuchMachine";
    public const string TimedOut = "timeout", ModeSwitchedOff = "mode switched off", ChannelLost = "channel lost", BadAck = "unreadable acknowledgement";
    // u69 PR2b: a long send's own refusals, all made before the receiver saw anything.
    public const string UpgradeRequired = "upgradeRequired", LongNeedsOnline = "longNeedsOnline", BlobUnavailable = LiteReceiver.BlobUnavailable, LongTextChanged = "longTextChanged";
    // A long send's upload is given up after this; the CLI waits for agent.send a little longer, so it always hears the outcome.
    public static readonly TimeSpan LongUploadFor = TimeSpan.FromMinutes(10), LongSendReplyTimeout = TimeSpan.FromMinutes(12);

    readonly TimeProvider time = time ?? TimeProvider.System;
    readonly string machine = Wire.DeviceId(staticPublic);
    readonly TimeSpan ackTimeout = ackTimeout ?? TimeSpan.FromSeconds(10);
    readonly TimeSpan watchEvery = watchEvery ?? TimeSpan.FromMilliseconds(500);
    readonly string instance = Codec.Base64Url(RandomNumberGenerator.GetBytes(12));
    // Keys the ids of a send's files (LiteAttachments.PutAsync), so a retry of a request names the same ones and no other agent can guess them.
    readonly byte[] fileKey = RandomNumberGenerator.GetBytes(32);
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
    // Agent attachments (S1): this host's attachment store, which a send to a session here puts its files in. Null takes none.
    public Func<AttachmentStore?>? Files { get; init; }
    // e-s: the target supervisor's availability answer (inbox-contract §7.2); null (production today) asks nothing.
    public ILiteAvailability? Availability { get; init; }
    // The contract's code for a send held while its target host updates; not acceptance (InboxHost.Updating).
    public const string HostUpdating = "pending: host-updating";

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
        // Files go only from an agent to a session on this machine for now: another machine has no copy of them (slice S2).
        if (input.Files.Count > 0 && (relayed || script)) { return Out(LiteKind.Refused, $"{LiteAttachments.Unsupported}: {LiteAttachments.Remote}"); }
        if (input.Files.Count > 0 && Files?.Invoke() is null) { return Out(LiteKind.Refused, $"{LiteAttachments.Unsupported}: this host takes no attachments now; nothing was sent"); }
        if (input.LongText is { } longText) { return await SendLongAsync(caller, input, longText, request, account, script, Open, ct).ConfigureAwait(false); }
        // X2b: a composed relay route takes another machine's plain agent message whether or not the target is present now.
        // O1: it carries the same signed lite envelope a direct send would, so the receiver checks it against this host's pinned key.
        if (Relay is { } relay && !script && input is { Priority: "normal", Reason: null, Topic: null, SentAt: null, ReplyTo: null } && input.Machine != link.Self && !string.IsNullOrEmpty(account))
        {
            // Signed only when the outbox prepares a new capsule: a retry of one it holds re-puts that capsule without the key.
            var relayFrom = From(account, caller, script);
            return await relay.SendAsync(account, machine, caller.Session, input, request,
                (text, issuedAt) => LiteProfile.Seal(relayFrom, new LiteTarget(input.Machine, input.Session, Zero12), request, text, issuedAt,
                    (signer() ?? throw new RelayMessageSender.NoSignerException()).Sign),
                Open, () => credentialLive(caller), ct).ConfigureAwait(false);
        }
        Observe();
        var ids = input.Machine == link.Self ? [link.Self]
            : link.Presence.Where(p => p.Kind == "host" && p.Id == input.Machine).Select(p => p.Id).Distinct().ToList();
        if (string.IsNullOrEmpty(account)) { return Out(LiteKind.Undeliverable, OfflineText); }
        // #6952: an agent's send to a host present lately but away now (restarting, updating) is held in custody, not refused; a retry of a
        // request custody already holds is answered from that custody (held or unconfirmed), however long ago the host was seen.
        Func<string, string, object, CancellationToken, Task<LiteAck>> send = link.SendAsync;
        // e-s: an absent target whose supervisor answers updating (a matching open update generation) is held the same way, answered
        // pending host-updating. Any other answer, or none, leaves the path below unchanged.
        var heldText = HeldText;
        int? retryAfter = null;
        if (ids.Count == 0 && !script && link is CustodialLiteLink updatingLink && !string.IsNullOrEmpty(account)
            && await LiteAvailabilityQuery.AskAsync(Availability, account, input.Machine, time, ct).ConfigureAwait(false) is { State: LiteAvailability.Updating } updating)
        { (ids, send, heldText, retryAfter) = ([input.Machine], updatingLink.HoldAbsentAsync, HostUpdating, LiteAvailabilityQuery.Seconds(updating.RetryAfter)); }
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

        var from = From(account, caller, script);
        if (input.Files.Count == 0) { return await FlyAsync(from, input, request, peerId, account, key, Open, send, ct, heldText, retryAfter).ConfigureAwait(false); }
        // Put in the store under the principal the receiver names this sender by, so only this agent's message can claim them.
        var store = Files!.Invoke() ?? throw new InvalidOperationException();
        var peer = LiteAttachments.Peer(link.Self, caller.Session);
        IReadOnlyList<LiteFile> files;
        try { files = await LiteAttachments.PutAsync(store, peer, input.Files, ct, request, fileKey).ConfigureAwait(false); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return Out(LiteKind.Refused, $"{LiteAttachments.Unsupported}: {e.Message}"); }
        // Reading the files can take a while: messaging turned off or a credential revoked meanwhile sends nothing.
        if (!Open() || !credentialLive(caller))
        {
            LiteAttachments.Discard(store, peer, files);
            return Open() ? Out(LiteKind.Refused, NoCredential) : Out(LiteKind.Off, "off");
        }
        LiteOutcome sent;
        try { sent = await FlyAsync(from, input, request, peerId, account, key, Open, send, ct, heldText, retryAfter, files).ConfigureAwait(false); }
        catch { LiteAttachments.Discard(store, peer, files); throw; }
        // Kept only where the receiver may have taken them: one it claimed is its own, and Discard leaves it.
        if (sent.Kind is not (LiteKind.Delivered or LiteKind.Queued or LiteKind.Unconfirmed)) { LiteAttachments.Discard(store, peer, files); }
        return sent;
    }

    // u69 PR2b: a long send goes only to another machine present now, straight over its channel: no relay lane route and no custody,
    // whose resend would need the file. The text is uploaded as a sealed relay blob for that host alone, and the envelope signs its hash.
    async Task<LiteOutcome> SendLongAsync(AgentCredential caller, LiteSendInput input, LiteLongText longText, string request, string account, bool script,
        Func<bool> Open, CancellationToken ct)
    {
        LiteOutcome Out(LiteKind kind, string? code) => new(kind, code, request) { NothingSent = kind == LiteKind.Refused };
        if (script || longText.Bytes is < 1 or > LongMessages.MaxBytes) { return Out(LiteKind.Refused, Malformed); }
        if (input.Machine == link.Self) { return Out(LiteKind.Refused, "badRequest"); }
        if (string.IsNullOrEmpty(account)) { return Out(LiteKind.Undeliverable, OfflineText); }
        Observe();
        if (!link.Presence.Any(p => p.Kind == "host" && p.Id == input.Machine))
        { return Out(LiteKind.Refused, MachineRefusal(input.Machine, LongNeedsOnline, "is offline; long text goes only to a machine online now; nothing was sent")); }
        var direct = link is CustodialLiteLink custodial ? custodial.Inner : link;
        if (direct is not ILiteBlobLink blobs || blobs.BlobMaxBytes <= 0 || blobs.BlobMaxBytes < BlobFormat.StoredSize(longText.Bytes)) { return Out(LiteKind.Refused, BlobUnavailable); }
        var signed = signer();
        if (!Open()) { return Out(LiteKind.Off, "off"); }
        if (signed is not { } key) { return Out(LiteKind.Refused, NoSigner); }
        if (!credentialLive(caller)) { return Out(LiteKind.Refused, NoCredential); }
        LiteBlob blob;
        // The upload is bounded, so the agent.send caller's wait (LongSendReplyTimeout) always outlasts it.
        using (var uploading = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            uploading.CancelAfter(LongUploadFor);
            try { blob = await blobs.PutAsync(input.Machine, longText.Path, uploading.Token).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested) { return Out(LiteKind.Refused, BlobUnavailable); }
        }
        // The file may have changed since agent.send checked it: only the bytes it checked are sent.
        var changed = blob.Size != longText.Bytes || Codec.Base64Url(blob.Sha256) != longText.Sha256;
        if (changed || !Open() || !credentialLive(caller))
        {
            await DeleteAsync(blobs, blob).ConfigureAwait(false);
            return changed ? Out(LiteKind.Refused, LongTextChanged) : !Open() ? Out(LiteKind.Off, "off") : Out(LiteKind.Refused, NoCredential);
        }
        LiteAck? answer = null;
        try
        {
            var outcome = await FlyAsync(From(account, caller, script), input, request, input.Machine, account, key, Open, direct.SendAsync, ct, blob: blob, answered: a => answer = a).ConfigureAwait(false);
            // The receiver refuses blobMalformed and blobUnavailable before it claims a reply marker or queues anything: nothing was typed.
            return outcome is { Kind: LiteKind.Refused, Code: BlobUnavailable or LiteReceiver.BlobMalformed } && answer is { Status: "refused" } refusal && refusal.Request == request
                ? outcome with { NothingSent = true } : outcome;
        }
        // The receiver owns the blob once it answers queued, pending or delivered for this request; on every other outcome it is deleted here.
        finally { if (answer is not { Status: "queued" or "pending" or "delivered" } owned || owned.Request != request) { await DeleteAsync(blobs, blob).ConfigureAwait(false); } }
    }

    static async Task DeleteAsync(ILiteBlobLink blobs, LiteBlob blob)
    {
        try { await blobs.DeleteAsync(blob.Id).ConfigureAwait(false); }
        catch (Exception) { }
    }

    LiteSender From(string account, AgentCredential caller, bool script) =>
        new(account, link.Self, Codec.Base64Url(SHA256.HashData(staticPublic)), caller.Session, script ? "" : instance,
            Codec.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(caller.Id))[..16]), script ? "" : "agent", script ? "" : "agent-bridge",
            script ? "script" : "agent", script ? caller.Principal : null);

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
        return await FlyAsync(from, input, input.Request!, item.Peer, item.Account, key, Open, custodial.ResendAsync, ct).ConfigureAwait(false);
    }

    async Task<LiteOutcome> FlyAsync(LiteSender from, LiteSendInput input, string request, string peerId, string account, (IEnvelopeSigner Sign, byte[] Point) key,
        Func<bool> Open, Func<string, string, object, CancellationToken, Task<LiteAck>> send, CancellationToken ct, string heldText = HeldText, int? retryAfter = null,
        IReadOnlyList<LiteFile>? files = null, LiteBlob? blob = null, Action<LiteAck>? answered = null)
    {
        LiteOutcome Out(LiteKind kind, string? code) => new(kind, code, request) { NothingSent = kind == LiteKind.Refused };
        files ??= [];
        var data = LiteAttachments.Bind(input.Text, files);
        byte[] envelope;
        var issuedAt = time.GetUtcNow().ToUnixTimeSeconds();
        try
        {
            envelope = blob is not null ? LiteProfile.SealHashed(from, new LiteTarget(peerId, input.Session, Zero12), request, Codec.Base64Url(blob.Sha256), issuedAt, key.Sign)
                : LiteProfile.Seal(from, new LiteTarget(peerId, input.Session, Zero12), request, data, issuedAt, key.Sign);
        }
        catch (EnvelopeException) { return Out(LiteKind.Refused, Malformed); }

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
                ["envelope"] = Codec.Base64Url(envelope), ["killEpoch"] = mode.KillEpoch,
                ["signPoint"] = Codec.Base64Url(key.Point), ["sentAt"] = Math.Min(input.SentAt ?? issuedAt, issuedAt),
                ["priority"] = input.Priority, ["reason"] = input.Reason, ["topic"] = input.Topic,
            };
            // u69 PR2b: a long send carries its blob, never text; the key, true size and hash travel only inside this channel.
            if (blob is null) { message["text"] = input.Text; }
            else { message["blob"] = new Dictionary<string, object> { ["id"] = blob.Id, ["key"] = Codec.Base64Url(blob.Key), ["size"] = blob.Size, ["sha256"] = Codec.Base64Url(blob.Sha256) }; }
            if (input.ReplyTo is { } replyTo) { message["replyTo"] = replyTo; }
            LiteAttachments.Write(message, files);
            var ack = await send(peerId, account, message, flight.Token).ConfigureAwait(false);
            answered?.Invoke(ack);
            if (ack.KillEpoch > mode.KillEpoch) { mode.RaiseEpoch(ack.KillEpoch); }
            if (switchedOff || !Open()) { return Out(LiteKind.Unconfirmed, ModeSwitchedOff); }
            // An older receiver refuses a request without text as malformed before parsing it, so with no request id: nothing was typed.
            if (blob is not null && ack is { Status: "refused", Code: Malformed, Request: "" }) { return Out(LiteKind.Refused, UpgradeRequired); }
            // An off receiver refuses before parsing the envelope, so it has no verified request id.
            // Still a receiver refusal, so NothingSent stays false like the "refused" arm below (#5910).
            if (ack.Request == "" && ack.Status == "refused" && ack.Code == LiteReceiver.Off) { return new(LiteKind.Refused, LiteReceiver.Off, request); }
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
                "refused" => new(LiteKind.Refused, ack.Code ?? "refused", request),
                _ => Out(LiteKind.Unconfirmed, BadAck),
            }) with { Attention = AgentBridge.Protocol.LaneDeliveryStop.IsText(ack.Attention) ? ack.Attention : null, ReplyTo = ack.ReplyTo };
        }
        catch (LitePeerOfflineException e)
        { return switchedOff || !Open() ? Out(LiteKind.Unconfirmed, ModeSwitchedOff) : e.Fate switch { LiteCustodyFate.Held => Out(LiteKind.Pending, heldText) with { ReplyTo = input.ReplyTo, RetryAfter = retryAfter }, LiteCustodyFate.Kept => Out(LiteKind.Unconfirmed, OfflineKept), _ => Out(LiteKind.Undeliverable, OfflineText) }; }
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

    internal static string MachineRefusal(string? machine, string code, string reason)
    {
        var id = machine is { Length: > 64 } ? machine[..(char.IsHighSurrogate(machine[63]) ? 63 : 64)] + "..." : machine ?? "<missing>";
        return $"refused: {code}: machine ID {JsonSerializer.Serialize(id)} {reason}";
    }

    // The host's own sender; credentials are judged by the store. Cross-machine sends go through the host's durable custody (#6399).
    public static AgentLiteSender ForHost(string profileFolder, ILiteMode mode, ILiteLink link, AgentCredentials? credentials, byte[] staticPublic, LiteSenderOutbox? outbox = null,
        Func<AttachmentStore?>? files = null) =>
        new(mode, OperatingSystem.IsWindows() ? new CustodialLiteLink(link, outbox ?? new LiteSenderOutbox(profileFolder)) : link,
            c => credentials?.IsLive(c) == true, HostSigner(profileFolder, mode), staticPublic) { Files = files };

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
public sealed class RelayLiteLink(LiteReceiver? localReceiver = null, byte[]? localStatic = null, Func<string>? localAccount = null) : ILiteLink, IFleetLaunchLink, ILiteBlobLink
{
    sealed record Current(RelayClient Relay, ChannelHub Hub);
    Current? now;
    readonly byte[]? localStatic = localStatic?.ToArray();
    readonly string localId = localStatic is null ? "" : Wire.DeviceId(localStatic);
    static readonly HttpClient BlobClient = BlobHttp.CreateClient();

    public long BlobMaxBytes => Volatile.Read(ref now)?.Relay.BlobMaxBytes ?? 0;

    // u69 PR2b: a long send's text, sealed into the relay's blob store for one peer host as it is uploaded.
    public async Task<LiteBlob> PutAsync(string peerId, string path, CancellationToken ct)
    {
        var l = Volatile.Read(ref now) ?? throw new LitePeerOfflineException("not connected to the relay");
        var sent = await BlobTransfer.SendFileAsync(l.Relay, BlobClient, peerId, path, ct);
        return new LiteBlob(sent.Blob, sent.Key, sent.Sha256, sent.Size);
    }

    public async Task DeleteAsync(string blobId)
    {
        if (Volatile.Read(ref now) is { } l) { await l.Relay.BlobDeleteAsync(blobId, CancellationToken.None); }
    }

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
        var ch = await OpenedForRequestAsync(l.Hub.OpenAsync(peerId, TimeSpan.FromSeconds(10)));
        try
        {
            var c = LiteChannel.Of(ch);
            if ((c.Account != account ? LiteReceiver.NotSameAccount : c.Untrusted) is { } why) { throw new LitePeerNotTrustedException($"not a present host of this account ({why})"); }
            var until = op == FleetRemoteLaunch.Op && request.TryGetProperty("launch", out var launch)
                && launch.TryGetProperty("watchUntil", out var watch) && watch.TryGetDateTimeOffset(out var deadline)
                ? deadline + AgentBridge.Protocol.LaunchWatch.ReplyMargin : (DateTimeOffset?)null;
            var responseTask = ch.RequestAsync(op, request, RequestTimeout(op, until), ct);
            var response = until is { } at
                ? await AgentBridge.Protocol.LaunchWatch.UntilAsync(responseTask, at, TimeProvider.System, ct) : await responseTask;
            // The channel wraps a served reply as { ok, result }; the sender reads the bare result. Anything else is a lost answer.
            if (!response.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True || !response.TryGetProperty("result", out var result))
            { throw new IOException("the peer did not answer the launch"); }
            return result.Clone();
        }
        finally { await l.Hub.CloseAsync(ch); }
    }

    // #7833: any fault opening the channel means the request was never sent, the rule SendAfterOpenAsync already keeps for a lite
    // send (#7502). Only an IOException read as offline here, so an unanswered handshake (TimeoutException) or a refused one
    // reached the remote launch sender as some other failure and was reported `unconfirmed`: the caller was told not to send
    // again something that never left.
    internal static async Task<T> OpenedForRequestAsync<T>(Task<T> opening)
    {
        try { return await opening; }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new LitePeerOfflineException(e.Message); }
    }

    // A watch waits for its own deadline. A first remote launch waits for the target's start and ready wait (Chief P0, Dec 13: a 20 s ready wait
    // overran 30 s and the answer was lost); every other host request keeps 30 s.
    internal static TimeSpan RequestTimeout(string op, DateTimeOffset? until) =>
        until is not null ? Timeout.InfiniteTimeSpan : op == FleetRemoteLaunch.Op ? FleetRemoteLaunchSender.RequestWait : TimeSpan.FromSeconds(30);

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
            // Any fault opening the channel (#7502: a refused or failed handshake, a dropped relay socket, an unanswered open) means
            // nothing was sent: offline, so custody holds it for resend, never a lost channel that may have left and is never resent.
            // The opening is not given `ct` (the caller's cancellation is WaitAsync's below), so even a cancellation here is the open's own.
            try { channel = await opening; }
            catch (Exception e) when (e is not OutOfMemoryException) { throw new LitePeerOfflineException(e.Message); }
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

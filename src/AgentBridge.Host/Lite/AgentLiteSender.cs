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

// AP5-lite L3 (#728, #1351): sends a signed own-agent envelope to a present host of the same account (no pin) and reports
// one typed outcome. Never resends, and never reports delivered without the receiver's acknowledgement. A send left unconfirmed
// can be looked up (agent.receipt, ReceiptAsync) with a strict probe that only reads what the receiver recorded.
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
    public const string TimedOut = "timeout", ModeSwitchedOff = "mode switched off", ChannelLost = "channel lost", BadAck = "unreadable acknowledgement";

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
    // A lost ack is looked up before it is reported (Eng, Dec 14): a few signed receipt probes, each bounded. Delivered or held durably by
    // the receiver answers delivered or queued; anything else leaves the send uncertain. Never a resend, never a new request id.
    public int LookupTries { get; init; } = 3;
    public TimeSpan LookupGap { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan LookupWait { get; init; } = TimeSpan.FromSeconds(3);
    // Agent attachments (S1): this host's attachment store, which a send to a session here puts its files in. Null takes none.
    public Func<AttachmentStore?>? Files { get; init; }
    // S2: the relay's blob store a send to another machine seals its files into, and the link that asks that host to fetch them.
    public ILiteBlobs? Blobs { get; init; }
    public IFleetLaunchLink? Requests { get; init; }
    // How often a send asks the target host how far its files have got, and for how long (a whole 100 MiB fetch is seconds on a desktop's link).
    internal TimeSpan StagePoll { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan StageFor { get; init; } = TimeSpan.FromMinutes(20);
    // #8433: how long a send waits for its blobs to be forgotten. StageFor plus this stays inside SendCommands.AttachTimeout (22 min).
    internal TimeSpan ForgetFor { get; init; } = TimeSpan.FromMinutes(1);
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
        // Files go from an agent's session credential only: a script's principal is no session the inbox could name them by.
        if (input.Files.Count > 0 && script) { return Out(LiteKind.Refused, $"{LiteAttachments.Unsupported}: a script's send takes no attachments; nothing was sent"); }
        if (input.Files.Count > 0 && !relayed && Files?.Invoke() is null) { return Out(LiteKind.Refused, $"{LiteAttachments.Unsupported}: this host takes no attachments now; nothing was sent"); }
        if (input.Files.Count > 0 && relayed && (Blobs is not { MaxBytes: > 0 } || Requests is null))
        { return Out(LiteKind.Refused, $"{LiteAttachments.Unsupported}: this host cannot reach the relay's blob store now; nothing was sent"); }
        // X2b: a composed relay route takes another machine's plain agent message whether or not the target is present now.
        // O1: it carries the same signed lite envelope a direct send would, so the receiver checks it against this host's pinned key.
        if (Relay is { } relay && !script && input.Files.Count == 0 && input is { Priority: "normal", Reason: null, Topic: null, SentAt: null, ReplyTo: null } && input.Machine != link.Self && !string.IsNullOrEmpty(account))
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
        // S2: files go only to a host present now, which fetches them while this send waits; a held message could not carry them.
        if (input.Files.Count > 0 && ids.Count == 0) { return Out(LiteKind.Refused, MachineRefusal(input.Machine, NoSuchMachine, "is not present now; a message with attachments is not held, and nothing was sent")); }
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
        if (input.Files.Count == 0) { return await FlyAsync(caller, from, input, request, peerId, account, key, Open, send, ct, heldText, retryAfter).ConfigureAwait(false); }
        if (relayed)
        {
            var (staged, refused) = await StageAsync(caller, input, request, peerId, account, Open, ct).ConfigureAwait(false);
            return staged is null ? refused! : await FlyAsync(caller, from, input, request, peerId, account, key, Open, send, ct, heldText, retryAfter, staged).ConfigureAwait(false) with { Files = staged };
        }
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
        try { sent = await FlyAsync(caller, from, input, request, peerId, account, key, Open, send, ct, heldText, retryAfter, files).ConfigureAwait(false); }
        catch { LiteAttachments.Discard(store, peer, files); throw; }
        // Kept only where the receiver may have taken them: one it claimed is its own, and Discard leaves it.
        if (sent.Kind is not (LiteKind.Delivered or LiteKind.Queued or LiteKind.Unconfirmed)) { LiteAttachments.Discard(store, peer, files); }
        return sent with { Files = files };
    }

    // S2: seals each file into the relay's blob store for the target host, then asks that host (LiteAttachments.Op, on its own channel) to
    // fetch them under this sender's principal, until every one has arrived. Null files and a refusal when any cannot: nothing was signed.
    async Task<(IReadOnlyList<LiteFile>? Files, LiteOutcome? Refused)> StageAsync(AgentCredential caller, LiteSendInput input, string request, string peerId,
        string account, Func<bool> open, CancellationToken ct)
    {
        LiteOutcome Refuse(LiteKind kind, string code) => new(kind, code, request) { NothingSent = true };
        var blobs = Blobs!;
        var sealedNow = new List<(LiteFile File, BlobRef Blob)>();
        // #8433: this host's own deadline, from the start: hashing, sealing and the target's fetch all end by it, within the caller's wait.
        var deadline = time.GetUtcNow() + StageFor;
        using var expiry = new CancellationTokenSource(StageFor, time);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
        var token = limited.Token;
        try
        {
            var hashed = await LiteAttachments.HashAsync(LiteAttachments.Peer(link.Self, caller.Session), input.Files, blobs.MaxBytes, token, request, fileKey).ConfigureAwait(false);
            foreach (var (file, path) in hashed) { sealedNow.Add((file, await blobs.PutAsync(peerId, path, file.Sha256, token).ConfigureAwait(false))); }
        }
        catch (ArgumentException e) { await ForgetAll().ConfigureAwait(false); return (null, Refuse(LiteKind.Refused, $"{LiteAttachments.Unsupported}: {e.Message}")); }
        catch (Exception e) when (e is IOException or HttpRequestException or BlobRefusedException or InvalidOperationException
            || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            await ForgetAll().ConfigureAwait(false);
            return (null, Refuse(LiteKind.Refused, $"{LiteAttachments.Failed}: the relay's blob store did not take the files ({e.GetType().Name}); nothing was sent"));
        }
        catch (OperationCanceledException) { await ForgetAll().ConfigureAwait(false); throw; }
        // Sealing up to ten large files takes a while: messaging turned off or a credential revoked meanwhile asks the target for nothing.
        if (!open()) { await ForgetAll().ConfigureAwait(false); return (null, Refuse(LiteKind.Off, "off")); }
        if (!credentialLive(caller)) { await ForgetAll().ConfigureAwait(false); return (null, Refuse(LiteKind.Refused, NoCredential)); }

        var body = JsonSerializer.SerializeToElement(LiteAttachments.Stage(caller.Session, sealedNow));
        // Once the target has taken the files it may be fetching these blobs: a later refusal (its mode turned off) forgets none of them.
        var taken = false;
        var whole = new HashSet<int>();
        try
        {
            while (true)
            {
                var answer = await Requests!.RequestAsync(peerId, account, LiteAttachments.Op, body, token).ConfigureAwait(false);
                if (answer.ValueKind != JsonValueKind.Object) { throw new IOException("the target host's answer was not an object"); }
                if (answer.TryGetProperty("refused", out var refused) && refused.ValueKind == JsonValueKind.String)
                {
                    if (!taken) { await ForgetAll().ConfigureAwait(false); }
                    return (null, Refuse(LiteKind.Refused, refused.GetString() == LiteAttachments.Unsupported
                        ? $"{LiteAttachments.Unsupported}: that host cannot fetch attachments from the relay's blob store now; nothing was sent" : refused.GetString()!));
                }
                if (!answer.TryGetProperty("files", out var states) || states.ValueKind != JsonValueKind.Array || states.GetArrayLength() != sealedNow.Count)
                { throw new IOException("the target host's answer did not name every file"); }
                taken = true;
                var complete = 0;
                var dropped = new List<(int Index, string Error)>();
                var had = new List<BlobRef>();
                foreach (var (state, i) in states.EnumerateArray().Select((x, i) => (x, i)))
                {
                    if (state.ValueKind != JsonValueKind.Object || !state.TryGetProperty("id", out var sid) || sid.ValueKind != JsonValueKind.String || sid.GetString() != sealedNow[i].File.Id)
                    { throw new IOException("the target host's answer did not name every file"); }
                    if (state.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String) { dropped.Add((i, error.GetString()!)); }
                    else if (state.TryGetProperty("complete", out var done) && done.ValueKind == JsonValueKind.True) { complete++; if (whole.Add(i)) { had.Add(sealedNow[i].Blob); } }
                }
                // Whole there: the target needs no blob for it now, and may have taken it from an earlier attempt's, never fetching this one.
                await ForgetAsync(had).ConfigureAwait(false);
                if (dropped.Count > 0)
                {
                    // The files the target dropped: their blobs are no use to it now. Those it holds or is fetching keep theirs.
                    await ForgetAsync([.. dropped.Select(d => sealedNow[d.Index].Blob)]).ConfigureAwait(false);
                    return (null, Refuse(LiteKind.Refused, $"{LiteAttachments.Failed}: {sealedNow[dropped[0].Index].File.Name}: {Flat(dropped[0].Error)}; nothing was sent"));
                }
                if (complete == sealedNow.Count) { break; }
                if (time.GetUtcNow() >= deadline) { return (null, Late()); }
                if (!open()) { return (null, Refuse(LiteKind.Off, "off")); }
                await Task.Delay(StagePoll, time, token).ConfigureAwait(false);
            }
        }
        // Neither sends anything: before the target took the files, no blob is any use to it.
        catch (LitePeerOfflineException) { if (!taken) { await ForgetAll().ConfigureAwait(false); } return (null, Refuse(LiteKind.Undeliverable, OfflineText)); }
        catch (LitePeerNotTrustedException e) { if (!taken) { await ForgetAll().ConfigureAwait(false); } return (null, Refuse(LiteKind.Refused, e.Code)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { if (!taken) { await ForgetAll().ConfigureAwait(false); } return (null, Late()); }
        catch (OperationCanceledException) { if (!taken) { await ForgetAll().ConfigureAwait(false); } throw; }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or TimeoutException)
        {
            if (!taken) { await ForgetAll().ConfigureAwait(false); }
            return (null, Refuse(LiteKind.Refused, $"{LiteAttachments.Unsupported}: that host did not take the files (an older version?); nothing was sent"));
        }
        // The fetch took a while too: the message is signed only for a caller still live, with messaging still on.
        if (!open()) { return (null, Refuse(LiteKind.Off, "off")); }
        if (!credentialLive(caller)) { return (null, Refuse(LiteKind.Refused, NoCredential)); }
        return ([.. sealedNow.Select(f => f.File)], null);

        Task ForgetAll() => ForgetAsync([.. sealedNow.Select(f => f.Blob)]);

        LiteOutcome Late() => Refuse(LiteKind.Refused, $"{LiteAttachments.Failed}: the target host had not fetched every file after {StageFor.TotalMinutes:F0} minutes; nothing was sent");

        static string Flat(string text) => new([.. text.Take(200).Select(c => char.IsControl(c) ? ' ' : c)]);
    }

    // Best effort: a blob nobody fetches is deleted by the store within two days anyway. The deletes run together and the send waits
    // for them at most ForgetFor (#8433); any still going finish on their own.
    async Task ForgetAsync(IReadOnlyList<BlobRef> blobsGone)
    {
        if (blobsGone.Count == 0) { return; }
        var all = Task.WhenAll(blobsGone.Select(Forget));
        using var stop = new CancellationTokenSource();
        await Task.WhenAny(all, Task.Delay(ForgetFor, time, stop.Token)).ConfigureAwait(false);
        stop.Cancel();

        async Task Forget(BlobRef blob)
        {
            try { await Blobs!.ForgetAsync(blob).ConfigureAwait(false); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        }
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

    // #5315, docs/protocol/agent-lite.md "Receipt lookup" sender B: a small record of each send that ended unconfirmed, never its
    // text, memory only (a restart forgets it) until issuedAt + 120 s, at most 64 per credential and 256 in all (oldest evicted).
    sealed record Unsure(string Caller, string Request, string Account, string Peer, string Session, LiteSender From, string DataSha256, DateTimeOffset Until);
    public const int UnsurePerCredential = 64, UnsureTotal = 256;
    static readonly TimeSpan UnsureFor = TimeSpan.FromSeconds(120);
    readonly List<Unsure> unsure = [];

    async Task<LiteOutcome> FlyAsync(AgentCredential caller, LiteSender from, LiteSendInput input, string request, string peerId, string account,
        (IEnvelopeSigner Sign, byte[] Point) key, Func<bool> Open, Func<string, string, object, CancellationToken, Task<LiteAck>> send, CancellationToken ct,
        string heldText, int? retryAfter, IReadOnlyList<LiteFile>? files = null)
    {
        var at = time.GetUtcNow();
        var sent = await FlyAsync(from, input, request, peerId, account, key, Open, send, ct, heldText, retryAfter, files).ConfigureAwait(false);
        // A reply is confirmed only by an ack echoing its marker, which a receipt cannot prove: it keeps no record (fail closed).
        if (sent.Kind != LiteKind.Unconfirmed || input.ReplyTo is not null) { return sent; }
        var record = new Unsure(caller.Id, request, account, peerId, input.Session, from, EnvelopeBody.HashOf(LiteAttachments.Bind(input.Text, files ?? [])), at + UnsureFor);
        lock (unsure)
        {
            Prune();
            unsure.RemoveAll(u => u.Caller == caller.Id && u.Request == request);
            if (unsure.Count(u => u.Caller == caller.Id) >= UnsurePerCredential) { unsure.Remove(unsure.First(u => u.Caller == caller.Id)); }
            if (unsure.Count >= UnsureTotal) { unsure.RemoveAt(0); }
            unsure.Add(record);
        }
        return sent;
    }

    void Prune() { var now = time.GetUtcNow(); unsure.RemoveAll(u => u.Until <= now); }

    // What the first attempt of this credential's own unconfirmed send became on the target: one signed probe (empty data, the receipt
    // action) on the same link, which the receiver answers from its replay memory and never delivers. Null for an id this credential has no
    // record of: nothing is sent. Every failure of the lookup itself is `unknown` with a `lookup:` code; only an answered receipt says refused.
    public async Task<LiteReceiptReply?> ReceiptAsync(AgentCredential caller, string request, CancellationToken ct)
    {
        Unsure? record;
        lock (unsure) { Prune(); record = unsure.LastOrDefault(u => u.Caller == caller.Id && u.Request == request); }
        if (record is null) { return null; }
        LiteReceiptReply Unknown(string why) => new("unknown", "lookup:" + why, request);
        bool Open() => record.Peer != link.Self && mode is FleetMode fleet ? fleet.RelayOn : mode.On;
        if (!mode.On || !Open()) { return Unknown("off"); }
        if (!credentialLive(caller)) { return Unknown(NoCredential); }
        (IEnvelopeSigner Sign, byte[] Point)? signed;
        // A key that cannot be loaded is a lookup failure, never an escaping exception (same set HostSigner refuses).
        try { signed = signer(); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException) { return Unknown(NoSigner); }
        // Making the key can wait on its file lock: messaging turned off or a credential revoked meanwhile probes nothing.
        if (!mode.On || !Open()) { return Unknown("off"); }
        if (!credentialLive(caller)) { return Unknown(NoCredential); }
        if (signed is not { } key) { return Unknown(NoSigner); }
        byte[] probe;
        try { probe = LiteProfile.SealReceipt(record.From, new LiteTarget(record.Peer, record.Session, Zero12), request, time.GetUtcNow().ToUnixTimeSeconds(), key.Sign); }
        catch (EnvelopeException) { return Unknown(Malformed); }
        var message = new Dictionary<string, object?>
        {
            ["envelope"] = Codec.Base64Url(probe), ["text"] = "", ["killEpoch"] = mode.KillEpoch, ["signPoint"] = Codec.Base64Url(key.Point),
        };
        using var timeout = new CancellationTokenSource(ackTimeout, time);
        using var flight = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var watching = new CancellationTokenSource();
        var switchedOff = false;
        // Messaging switched off while the probe waits cancels it, like a send, and stays off even if it comes back before the probe unwinds.
        async Task WatchAsync()
        {
            try
            {
                using var tick = new PeriodicTimer(watchEvery, time);
                while (await tick.WaitForNextTickAsync(watching.Token).ConfigureAwait(false)) { if (!Open()) { switchedOff = true; flight.Cancel(); return; } }
            }
            catch (OperationCanceledException) { }
        }
        var watcher = WatchAsync();
        try
        {
            var ack = await link.SendAsync(record.Peer, record.Account, message, flight.Token).ConfigureAwait(false);
            if (ack.KillEpoch > mode.KillEpoch) { mode.RaiseEpoch(ack.KillEpoch); }
            if (!Open()) { return Unknown("off"); }
            // The probe itself refused (an old host's lite-action, the probe budget, an off receiver): nothing is known.
            if (ack.Status == "refused") { return Unknown("refused:" + ack.Code); }
            if (ack.Request != request) { return Unknown("unreadable"); }
            if (ack.Status == "unknown") { return new("unknown", null, request); }
            // A receipt for other text under this id is not this send's outcome.
            if (ack.DataSha256 != record.DataSha256) { return Unknown("mismatch"); }
            return ack.Status switch
            {
                "receipt" when ack.Code is "delivered" or "pending" or "queued" or "unconfirmed" or "in-flight" => new(ack.Code, null, request),
                "receipt-refused" when !string.IsNullOrEmpty(ack.Code) => new("refused", ack.Code, request),
                _ => Unknown("unreadable"),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Unknown(switchedOff || !Open() ? "off" : "timeout"); }
        catch (Exception e) when (e is not OperationCanceledException) { return Unknown(switchedOff || !Open() ? "off" : e is LitePeerOfflineException ? "offline" : e is TimeoutException ? "timeout" : "channel-lost"); }
        finally { watching.Cancel(); await watcher.ConfigureAwait(false); }
    }

    async Task<LiteOutcome> FlyAsync(LiteSender from, LiteSendInput input, string request, string peerId, string account, (IEnvelopeSigner Sign, byte[] Point) key,
        Func<bool> Open, Func<string, string, object, CancellationToken, Task<LiteAck>> send, CancellationToken ct, string heldText = HeldText, int? retryAfter = null,
        IReadOnlyList<LiteFile>? files = null)
    {
        LiteOutcome Out(LiteKind kind, string? code) => new(kind, code, request) { NothingSent = kind == LiteKind.Refused };
        files ??= [];
        var data = LiteAttachments.Bind(input.Text, files);
        byte[] envelope;
        var issuedAt = time.GetUtcNow().ToUnixTimeSeconds();
        try { envelope = LiteProfile.Seal(from, new LiteTarget(peerId, input.Session, Zero12), request, data, issuedAt, key.Sign); }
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
                ["envelope"] = Codec.Base64Url(envelope), ["text"] = input.Text, ["killEpoch"] = mode.KillEpoch,
                ["signPoint"] = Codec.Base64Url(key.Point), ["sentAt"] = Math.Min(input.SentAt ?? issuedAt, issuedAt),
                ["priority"] = input.Priority, ["reason"] = input.Reason, ["topic"] = input.Topic,
            };
            if (input.ReplyTo is { } replyTo) { message["replyTo"] = replyTo; }
            LiteAttachments.Write(message, files);
            var ack = await send(peerId, account, message, flight.Token).ConfigureAwait(false);
            if (ack.KillEpoch > mode.KillEpoch) { mode.RaiseEpoch(ack.KillEpoch); }
            if (switchedOff || !Open()) { return Out(LiteKind.Unconfirmed, ModeSwitchedOff); }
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
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return await Lost(TimedOut).ConfigureAwait(false); }
        catch (TimeoutException) { return await Lost(TimedOut).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { return await Lost(ChannelLost).ConfigureAwait(false); }
        // The watcher must be finished before the sources are disposed, or its next tick would fault unobserved.
        finally { watching.Cancel(); await watcher.ConfigureAwait(false); }

        async Task<LiteOutcome> Lost(string code)
        {
            watching.Cancel();
            // A receipt carries no reply marker, so a reply send cannot be proven by one: it stays unconfirmed, as before lookups.
            if (switchedOff || !Open() || input.ReplyTo is not null) { return Unconfirmed(code); }
            var found = await LookupAsync(from, peerId, input.Session, request, account, key, EnvelopeBody.HashOf(data), Open, ct).ConfigureAwait(false);
            return !Open() ? Out(LiteKind.Unconfirmed, ModeSwitchedOff) : found ?? Unconfirmed(code);
        }
    }

    // What the receiver holds for this request: delivered, or queued (held durably), from its durable record. Null: nothing learned.
    // Success is believed only for this text: the receipt must carry the digest of the body that was admitted, and it must be this one's.
    // A reused id with edited text whose refusal was lost would otherwise borrow the earlier message's outcome.
    async Task<LiteOutcome?> LookupAsync(LiteSender from, string peerId, string session, string request, string account,
        (IEnvelopeSigner Sign, byte[] Point) key, string dataSha256, Func<bool> Open, CancellationToken ct)
    {
        for (var attempt = 0; attempt < LookupTries; attempt++)
        {
            if (attempt > 0) { await Task.Delay(LookupGap * attempt, time, ct).ConfigureAwait(false); }
            if (!Open()) { return null; }
            LiteAck ack;
            // Each probe watches the mode as a send does: switched off or killed while it opens or waits, it is cancelled and sends nothing.
            using var limit = new CancellationTokenSource(LookupWait, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            using var watching = new CancellationTokenSource();
            async Task WatchAsync()
            {
                try
                {
                    using var tick = new PeriodicTimer(watchEvery, time);
                    while (await tick.WaitForNextTickAsync(watching.Token).ConfigureAwait(false)) { if (!Open()) { linked.Cancel(); return; } }
                }
                catch (OperationCanceledException) { }
            }
            var watcher = WatchAsync();
            try
            {
                var probe = LiteProfile.SealReceipt(from, new LiteTarget(peerId, session, Zero12), request, time.GetUtcNow().ToUnixTimeSeconds(), key.Sign);
                ack = await link.SendAsync(peerId, account, new Dictionary<string, object?>
                { ["envelope"] = Codec.Base64Url(probe), ["text"] = "", ["killEpoch"] = mode.KillEpoch, ["signPoint"] = Codec.Base64Url(key.Point) }, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { if (!Open()) { return null; } continue; }
            catch (Exception e) when (e is not OperationCanceledException) { continue; }
            finally { watching.Cancel(); await watcher.ConfigureAwait(false); }
            if (ack.KillEpoch > mode.KillEpoch) { mode.RaiseEpoch(ack.KillEpoch); }
            if (!Open()) { return null; }
            if (ack.Request != request) { continue; }
            // Another body's outcome, or one the receiver cannot bind to a body: nothing learned about this text.
            if (ack.Status == "receipt" && ack.Code is "delivered" or "queued" && ack.DataSha256 != dataSha256) { return null; }
            if (ack.Status == "receipt" && ack.Code == "delivered") { return new(LiteKind.Delivered, null, request); }
            if (ack.Status == "receipt" && ack.Code == "queued") { return new(LiteKind.Queued, null, request); }
            // Unknown, or still in flight: ask again. A refused probe (off, rate, an old host) learns nothing more by asking.
            if (ack.Status is not ("unknown" or "receipt")) { return null; }
        }
        return null;
    }

    internal static string MachineRefusal(string? machine, string code, string reason)
    {
        var id = machine is { Length: > 64 } ? machine[..(char.IsHighSurrogate(machine[63]) ? 63 : 64)] + "..." : machine ?? "<missing>";
        return $"refused: {code}: machine ID {JsonSerializer.Serialize(id)} {reason}";
    }

    // The host's own sender; credentials are judged by the store. Cross-machine sends go through the host's durable custody (#6399).
    public static AgentLiteSender ForHost(string profileFolder, ILiteMode mode, ILiteLink link, AgentCredentials? credentials, byte[] staticPublic, LiteSenderOutbox? outbox = null,
        Func<AttachmentStore?>? files = null, ILiteBlobs? blobs = null) =>
        new(mode, OperatingSystem.IsWindows() ? new CustodialLiteLink(link, outbox ?? new LiteSenderOutbox(profileFolder)) : link,
            c => credentials?.IsLive(c) == true, HostSigner(profileFolder, mode), staticPublic) { Files = files, Blobs = blobs, Requests = link as IFleetLaunchLink };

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

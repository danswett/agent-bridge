using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Codec = AgentBridge.Roster.Codec;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// The acknowledgement of agent.lite.send. Code is null when delivered. KillEpoch is the receiver's, unsigned on purpose:
// it can only turn a mode off, never on.
public sealed record LiteAck(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("code"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Code,
    [property: JsonPropertyName("request")] string Request,
    [property: JsonPropertyName("killEpoch")] long KillEpoch,
    // Optional and informational (audit item 5): set when the receiver's host stopped lane delivery. Older senders ignore it.
    [property: JsonPropertyName("attention"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Attention = null,
    [property: JsonPropertyName("at"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? At = null,
    [property: JsonPropertyName("replyTo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ReplyTo = null,
    // Optional: true only on a queued answer whose protected payload and journal record this receiver flushed first. Older peers omit it.
    [property: JsonPropertyName("durable"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Durable = null)
{
    [JsonPropertyName("dataSha256"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataSha256 { get; init; }
}

// What the receiver needs to know about the channel a request came in on (read from the SecureChannel and the relay).
public sealed record LiteChannel(string PeerId, string PeerKind, byte[]? PeerStatic, string Self, string Account, bool InPresence)
{
    public static LiteChannel Of(SecureChannel c) => new(c.PeerId, c.PeerKind, c.PeerStatic, c.Relay.DeviceId, c.Relay.AccountId,
        c.Relay.Presence.Any(p => p.Id == c.PeerId && p.Kind == "host"));

    // The one trust rule for lite sends and kills (owner, Nov 19): a host the relay lists as present on this signed-in account,
    // whose channel static key hashes to its device id. No pin. Null when trusted, else the refusal code.
    public string? Untrusted => PeerKind != "host" || !InPresence || string.IsNullOrEmpty(Account) ? LiteReceiver.NotSameAccount
        : PeerStatic is not { } s || Wire.DeviceId(s) != PeerId ? LiteReceiver.NotPeer : null;
}

// AP5-lite L4 (#728): serves agent.lite.send. Refuses in a fixed order, each with its own code, and answers
// delivered only when the delivery interface says it typed the text. Types nothing itself.
public sealed class LiteReceiver(ILiteMode mode, ILiteDeliver deliver, TimeProvider? time = null, Action<string>? log = null)
{
    public const string Op = "agent.lite.send";
    public const int MaxText = 4096;
    public const string Off = "off", NotSameAccount = "notSameAccount", NotPeer = "notPeer", Replay = "replay", Busy = "busy",
        Malformed = "malformed", Rate = "rate", Sender = "lite-sender", AddMismatch = "lite-add", Target = "lite-target", DeliveryFailed = "deliveryFailed";
    // u69 PR2b, a long send (a sealed relay blob): its own codes, never plain malformed, which a sender reads as an older receiver.
    public const string BlobFetching = "blobFetching", BlobMalformed = "blobMalformed", BlobUnavailable = "blobUnavailable", BlobFailed = "blobFailed";
    public static readonly TimeSpan BlobWait = TimeSpan.FromMinutes(20);
    public const int MaxBlobFetches = 2;
    int blobFetches;
    internal int BlobFetchesInFlight => Volatile.Read(ref blobFetches);

    readonly TimeProvider time = time ?? TimeProvider.System;
    public ReplayStore Replays { get; } = new(time ?? TimeProvider.System);
    public RateCap Rates { get; } = new(time ?? TimeProvider.System);
    readonly RateCap receiptRates = new(time ?? TimeProvider.System);
    internal Action<LiteChannel, VerifiedEnvelope>? AuthenticatedActivity { get; set; }
    internal Func<VerifiedEnvelope, Guid, bool, string?>? ClaimReply { get; init; }
    // Where a long send's blob comes from and where its text is saved; without both, a long send is refused blobUnavailable.
    public IBlobSource? Blobs { get; init; }
    public string? LongMessagesFolder { get; init; }
    // The last long send's fetch and delivery, which runs after the queued answer.
    internal Task LastBlobWork { get; private set; } = Task.CompletedTask;
    // An accepted long send is saved in <long-messages>\receiving before it is answered queued, so a restart or a lost relay
    // connection resumes its fetch (ResumeLongSends) while the relay keeps the blob: its ticket lives 24 hours.
    public static readonly TimeSpan JobLifetime = TimeSpan.FromHours(24);
    public const int MaxJobAttempts = 3;
    public const string JobsFolderName = "receiving";
    static readonly JsonSerializerOptions JobJson = new(JsonSerializerDefaults.Web);
    // Saved jobs this host is running (registered before the file is written, so a resume never starts one twice), and when an
    // interrupted one may be tried again without a new relay connection: 1 minute after its first failure, 5 after its second.
    readonly HashSet<string> running = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, DateTimeOffset> retryAt = new(StringComparer.OrdinalIgnoreCase);
    // Finished jobs whose file could not be removed (held open elsewhere): never resumed by this host, removed on a later pass.
    readonly HashSet<string> finished = new(StringComparer.OrdinalIgnoreCase);
    internal static TimeSpan RetryDelay(int attempts) => TimeSpan.FromMinutes(attempts <= 1 ? 1 : 5);
    static readonly TimeSpan TimerSlack = TimeSpan.FromSeconds(1);

    public async Task<object?> ServeAsync(SecureChannel channel, JsonElement data, CancellationToken ct)
    {
        var seen = LiteChannel.Of(channel);
        return await ReceiveAsync(seen, data, ct);
    }

    public async Task<LiteAck> ReceiveAsync(LiteChannel channel, JsonElement data, CancellationToken ct)
    {
        string? target = null;
        Guid? replyTo = null;
        if (channel.Untrusted is { } untrusted) { return Refuse(untrusted); }
        var staticKey = channel.PeerStatic!;
        // L6: the sender's kill epoch rides unsigned, believed only from this authenticated present host, and only turns off.
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("killEpoch", out var k) && k.ValueKind == JsonValueKind.Number
            && k.TryGetInt64(out var killEpoch) && killEpoch > mode.KillEpoch)
        {
            mode.RaiseEpoch(killEpoch);
        }
        if (!mode.On) { return Refuse(Off); }

        // signPoint is the sender's agent signing key. It is believed only because it arrived on this channel, which the
        // sender's device static key authenticates, and the envelope it verifies must still name that device and key.
        string? text = null; UnverifiedEnvelope envelope; JsonElement blobValue = default;
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("envelope", out var e) || e.ValueKind != JsonValueKind.String
            // u69 PR2b: a request with a blob and no text is a long send; with text it is what it always was.
            || (data.TryGetProperty("text", out var t) ? t.ValueKind != JsonValueKind.String || (text = t.GetString()) is null || text.Length > MaxText : !data.TryGetProperty("blob", out blobValue))
            || !data.TryGetProperty("signPoint", out var p) || p.ValueKind != JsonValueKind.String
            || !Codec.TryBase64Url(e.GetString()!, out var bytes) || !Codec.TryBase64Url(p.GetString()!, out var signPoint)) { return Refuse(Malformed); }
        // Agent attachments (S1): the files the message names, bound into what the envelope signs.
        if (LiteAttachments.Read(data) is not { } files) { return Refuse(Malformed); }
        try { envelope = Envelope.Parse(bytes); }
        catch (EnvelopeException x) { return Refuse(x.Code, cause: LiteRefusalCause.Envelope); }

        var probe = envelope.Body.Action == LiteProfile.ReceiptAction;
        if (probe && (text is not "" || files.Count != 0)) { return Refuse(Malformed, envelope.Body.Request); }
        // From here a long send's refusal names its request: a sender reads plain malformed with no request id as an older receiver
        // that refused a request without text.
        LongBlob? blob = null;
        if (text is null && ((blob = LongBlob.Read(blobValue)) is null || files.Count != 0)) { return Refuse(BlobMalformed, envelope.Body.Request); }
        VerifiedEnvelope verified; try
        {
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            verified = probe ? LiteProfile.CheckReceipt(envelope, signPoint, channel.Account, now)
                : blob is not null ? LiteProfile.CheckHashed(envelope, signPoint, channel.Account, blob.Sha256, now)
                : LiteProfile.Check(envelope, signPoint, channel.Account, LiteAttachments.Bind(text!, files), now);
        }
        catch (EnvelopeException x) { return Refuse(x.Code, cause: LiteRefusalCause.Envelope); }
        // When the sender first asked to send (#4435): additive, optional and unsigned, so it only orders and prints, never authorizes, expires or
        // dedupes. Believed within two minutes after and a day before the envelope's own issuedAt, else ignored and said so.
        if (data.TryGetProperty("sentAt", out var sa) && sa.ValueKind != JsonValueKind.Null)
        {
            var issued = verified.Body.IssuedAt;
            verified = sa.ValueKind == JsonValueKind.Number && sa.TryGetInt64(out var sentAt) && sentAt <= issued + LiteAgentSend.SentAtSkew && sentAt >= issued - LiteAgentSend.MaxSentAge
                ? verified with { SentAt = Math.Min(sentAt, issued) } : verified with { SentAtIgnored = true };
        }

        var body = verified.Body; // trusted now: must name this channel's peer and this machine
        target = body.Target.Session;
        if (body.Principal.Machine != channel.PeerId) { return Refuse(Sender, body.Request); }
        if (body.Principal.Add != Codec.Base64Url(SHA256.HashData(staticKey))) { return Refuse(AddMismatch, body.Request); }
        if (body.Target.Machine != channel.Self) { return Refuse(Target, body.Request); }
        // Verification is the acceptance boundary: a kill before it refuses; an accepted delivery may finish.
        if (!mode.On) { return Refuse(Off, body.Request); }
        if (blob is not null && (Blobs is null || LongMessagesFolder is null)) { return Refuse(BlobUnavailable, body.Request); }
        var key = body.Account + "/" + channel.PeerId + "/" + body.Request;
        // The journal answers only the same principal about the same target session: a reused id never reports another session's attempt (#3891).
        var owner = body.Principal.SenderId + ">" + body.Target.Session;
        // A receipt lookup (#3875): what the first attempt of this id became, for the peer that made it. Never delivery, never added.
        if (probe)
        {
            if (!receiptRates.Allow(channel.PeerId, body.Request)) { return Stopped(Refuse(Rate, body.Request)); }
            // A refusal that could not have typed answers its own status (#3891); older receivers said `receipt` + `refused:<code>` even when it may have.
            return Replays.Peek(key, owner) is not { } o ? new LiteAck("unknown", null, body.Request, mode.KillEpoch)
                : new LiteAck(o.State == "refused" ? "receipt-refused" : "receipt", o.State == "refused" ? o.Code : o.State, body.Request, mode.KillEpoch) { DataSha256 = o.DataSha256 };
        }
        DeliveryPriorityRequest priority;
        try { priority = DeliveryPriorityRequest.Read(data); }
        catch (ArgumentException) { return Refuse(Malformed, body.Request); }
        verified = verified with { RequestedPriority = priority.Priority, PriorityReason = priority.Reason, Topic = priority.Topic };
        if (data.TryGetProperty("replyTo", out var reply))
        {
            if (reply.ValueKind != JsonValueKind.String || !AgentLiteSender.ValidRequest(reply.GetString()))
            { return Refuse("badReplyTo", body.Request); }
            replyTo = Guid.Parse(reply.GetString()!);
        }
        var query = deliver as ILiteReplayQuery;
        var replay = false;
        switch (Replays.Add(key, out var generation, owner, body.DataSha256))
        {
            case ReplayStore.Result.Seen:
                // A long send's repeat is never fetched again: its first attempt owns the blob.
                if (query is null || blob is not null) { return Stopped(Refuse(Replay, body.Request)); }
                replay = true; break;
            // Another sender or other text reusing an id is not a replay: refuse it before any query, so it can never answer for or advance the first receipt.
            case ReplayStore.Result.Conflict: return Stopped(Refuse(Replay, body.Request));
            case ReplayStore.Result.Full: return Stopped(Refuse(Busy, body.Request, LiteRefusalCause.ReplayFull));
        }
        long rateToken = 0;
        // Before reading durable history, a refusal (rate, or a reply marker used before a restart) cannot certify that an earlier attempt never typed.
        if (!replay && !Rates.TryAllow(channel.PeerId, body.Principal.SenderId + ">" + body.Target.Session, out rateToken)) { Replays.Record(key, generation, "unconfirmed", Rate); return Stopped(Refuse(Rate, body.Request)); }
        if (!replay) { AuthenticatedActivity?.Invoke(channel, verified); }
        // At most MaxBlobFetches long sends are fetched at once; another is refused before a reply marker is claimed or anything queued,
        // and the sender deletes its blob. The slot passes to the fetch, or is given back below.
        var slot = blob is not null;
        if (slot && Interlocked.Increment(ref blobFetches) > MaxBlobFetches)
        {
            Interlocked.Decrement(ref blobFetches);
            Rates.Refund(channel.PeerId, body.Principal.SenderId + ">" + body.Target.Session, rateToken);
            return Stopped(Done(key, generation, Refuse(BlobUnavailable, body.Request)));
        }
        // Saved before a reply marker is claimed or queued is answered: from the queued answer this host alone owns the blob (#7568).
        string? job = null;
        LongJob? saved = null;
        if (blob is not null)
        {
            saved = new LongJob(Codec.Base64Url(bytes), Codec.Base64Url(signPoint), blobValue.GetRawText(), channel.PeerId, Codec.Base64Url(staticKey), channel.Self,
                channel.Account, time.GetUtcNow().ToUnixTimeSeconds(), verified.SentAt, verified.SentAtIgnored, verified.RequestedPriority, verified.PriorityReason, verified.Topic);
            try { job = SaveJob(saved); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
                Interlocked.Decrement(ref blobFetches);
                _ = Task.Run(Drain);
                Rates.Refund(channel.PeerId, body.Principal.SenderId + ">" + body.Target.Session, rateToken);
                log?.Invoke($"lite: long send {body.Request} not saved, so refused ({x.GetType().Name})");
                return Stopped(Done(key, generation, Refuse(BlobUnavailable, body.Request)));
            }
        }
        LiteDelivery result; try
        {
            if (replyTo is { } marker && (ClaimReply is { } claim ? claim(verified, marker, replay) : "replyUnavailable") is { } refused)
            { if (!replay) { Replays.Record(key, generation, "unconfirmed", refused); } return Refuse(refused, body.Request); }
            // Queued before the fetch, which may take minutes: the sender's acknowledgement wait is seconds. From here this host owns the blob.
            if (blob is { } fetch)
            {
                var queued = Done(key, generation, new LiteAck("queued", BlobFetching, body.Request, mode.KillEpoch, ReplyTo: replyTo));
                slot = false;
                LastBlobWork = RunJob(verified, fetch, key, generation, job!, saved!);
                return Stopped(queued);
            }
            result = replay ? await query!.QueryAsync(verified, text!, files, ct) : await deliver.DeliverAsync(verified, text!, files, ct);
        }
        // Keys may have gone before it failed or was cancelled, so the journal says unconfirmed, never refused (#3875).
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { if (!replay) { Replays.Record(key, generation, "unconfirmed", DeliveryFailed); } throw; }
        catch (Exception x) when (x is not OperationCanceledException || !ct.IsCancellationRequested) { if (!replay) { Replays.Record(key, generation, "unconfirmed", DeliveryFailed); } return Stopped(Refuse(DeliveryFailed, body.Request)); }
        finally { if (slot) { Interlocked.Decrement(ref blobFetches); if (job is not null) { DeleteJob(job); lock (running) { running.Remove(job); } } _ = Task.Run(Drain); } }
        // The budget counts deliveries that may have typed. A plain refusal typed nothing (busy, notReplyTarget, composerNotEmpty, ...), so it gives the hit back:
        // otherwise busy retries lock a pair out with rate (#1117). Pending, queued, unconfirmed and a thrown delivery may have typed, so they stay spent.
        if (!replay && !result.Typed && !result.MayHaveTyped && result.Code is not null && result.Outcome is null or LiteKind.Refused) { Rates.Refund(channel.PeerId, body.Principal.SenderId + ">" + body.Target.Session, rateToken); }
        var attention = (deliver as ILiteAttention)?.Attention;
        if (!result.Typed && result.Outcome is LiteKind.Pending or LiteKind.Queued or LiteKind.Unconfirmed)
        { return Done(key, generation, new LiteAck(result.Outcome.Value.ToString().ToLowerInvariant(), result.Code, body.Request, mode.KillEpoch, attention, ReplyTo: replyTo,
            Durable: result is { Outcome: LiteKind.Queued, Durable: true } ? true : null)); }
        var ack = (result.Typed && result.Outcome is null or LiteKind.Delivered
            ? new LiteAck("delivered", null, body.Request, mode.KillEpoch, At: result.At?.ToUniversalTime(), ReplyTo: replyTo)
            : Refuse(result.Code ?? DeliveryFailed, body.Request, LiteRefusalCause.Delivery)) with { Attention = attention };
        // A refused reoffer says nothing about the first attempt; only a lane outcome can advance its receipt.
        if (!replay && (result.MayHaveTyped || query is not null && result.Outcome is null) && ack.Status == "refused") { Replays.Record(key, generation, "unconfirmed", ack.Code); return ack; }
        return replay && ack.Status == "refused" ? ack : Done(key, generation, ack);

        // Past the identity checks, every answer says when this host stopped lane delivery.
        LiteAck Stopped(LiteAck ack) => ack with { Attention = (deliver as ILiteAttention)?.Attention };
        LiteAck Refuse(string code, string request = "", LiteRefusalCause? cause = null)
        {
            LiteRefusals.Log(log, target, request, cause ?? LiteRefusals.Cause(code));
            return new("refused", code, request, mode.KillEpoch, ReplyTo: replyTo);
        }
    }

    // What this id's first attempt became, for a later receipt lookup.
    LiteAck Done(string key, long generation, LiteAck ack) { Replays.Record(key, generation, ack.Status, ack.Code); return ack; }

    static readonly UTF8Encoding Strict = new(false, true);

    // u69 PR2b: fetches a long send's blob into a fresh private file, and only if its bytes hash to what the sender signed and are UTF-8
    // saves the text with its header (LongMessages.Stage) and delivers the note naming it. The outcome is recorded for a receipt lookup
    // while the id is remembered (it may have expired by then). Its saved job goes once the outcome is known; a fetch that may yet work
    // (no relay now, a dropped connection) keeps it, and its blob, for the next relay connection, at most MaxJobAttempts times. The job
    // is marked delivering before the blob is forgotten and the note typed, so a restart never fetches again and never types twice.
    async Task FetchAndDeliverAsync(VerifiedEnvelope verified, LongBlob blob, string key, long generation, string job, LongJob saved)
    {
        var body = verified.Body;
        void Fail(string state, string code, string why)
        {
            Replays.Record(key, generation, state, code);
            DeleteJob(job);
            log?.Invoke($"lite: long send {body.Request} {state}: {code} ({why})");
        }
        // With no relay connection there is nothing to try: the next connection resumes it, without spending an attempt.
        if (Blobs!.MaxBytes <= 0) { log?.Invoke($"lite: long send {body.Request} waits for the relay"); return; }
        var attempt = saved with { Attempts = saved.Attempts + 1 };
        // An attempt not saved is not spent, so none is made: the job is tried again later, within its lifetime.
        try { WriteJob(job, attempt); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            var later = Later(job, RetryDelay(attempt.Attempts));
            log?.Invoke($"lite: long send {body.Request} could not save its attempt ({x.GetType().Name}); tried again in {later.TotalMinutes:0} min");
            return;
        }
        string? part = null;
        string text;
        try
        {
            var folder = PrivateFolder.Ensure(LongMessagesFolder!, "the long-messages folder", "nothing is delivered");
            part = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".part");
            using (var fetching = new CancellationTokenSource(BlobWait, time))
            {
                await using var file = PrivateFolder.CreateNew(part);
                await Blobs!.FetchAsync(blob.Ref, blob.Size, file, _ => { }, fetching.Token);
            }
            text = await ReadCheckedAsync(part, blob);
        }
        catch (Exception x) when (Retryable(x) && attempt.Attempts < MaxJobAttempts)
        {
            var delay = Later(job, RetryDelay(attempt.Attempts));
            log?.Invoke($"lite: long send {body.Request} fetch interrupted ({x.GetType().Name}); tried again in {delay.TotalMinutes:0} min or on the next relay connection");
            return;
        }
        catch (Exception x) { await ForgetAsync(blob); Fail("refused", BlobFailed, x.GetType().Name); return; }
        finally
        {
            if (part is not null) { try { File.Delete(part); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { } }
        }
        if (!mode.On) { await ForgetAsync(blob); Fail("refused", Off, "messaging was turned off during the fetch"); return; }
        string note;
        try { note = LongMessages.Note(LongMessages.Stage(LongMessagesFolder!, body.Target.Machine + "/" + body.Target.Session, text, time.GetUtcNow()), text.Length); }
        catch (Exception x) { await ForgetAsync(blob); Fail("refused", BlobFailed, x.GetType().Name); return; }
        // Not typed unless a restart is sure not to type it again: with neither the mark nor the job's removal confirmed, it is not delivered.
        try { WriteJob(job, attempt with { Delivering = true }); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            if (!DeleteJob(job)) { await ForgetAsync(blob); Fail("refused", DeliveryFailed, "its job could not be marked delivering"); return; }
        }
        await ForgetAsync(blob);
        LiteDelivery result;
        try
        {
            using var delivering = new CancellationTokenSource(BlobWait, time);
            result = await deliver.DeliverAsync(verified with { StagedNote = note }, note, delivering.Token);
        }
        catch (Exception x) { Fail("unconfirmed", DeliveryFailed, x.GetType().Name); return; }
        (string State, string? Code) done = result.Typed && result.Outcome is null or LiteKind.Delivered ? ("delivered", null)
            : !result.Typed && result.Outcome is LiteKind.Pending or LiteKind.Queued or LiteKind.Unconfirmed ? (result.Outcome.Value.ToString().ToLowerInvariant(), result.Code)
            : (result.MayHaveTyped ? "unconfirmed" : "refused", result.Code ?? DeliveryFailed);
        Replays.Record(key, generation, done.State, done.Code);
        DeleteJob(job);
        log?.Invoke($"lite: long send {body.Request} {done.State}{(done.Code is null ? "" : ": " + done.Code)}");
    }

    // The relay's answer, the bytes or the local file said no: trying again cannot help, except the relay's "unavailable" (its blob
    // store failing for now). Anything else (no relay now, a dropped connection, a stalled transfer) may.
    static bool Retryable(Exception x) => x is BlobRefusedException { Reason: "unavailable" }
        || x is not (InvalidDataException or BlobRefusedException or BlobIntegrityException or DecoderFallbackException or UnauthorizedAccessException);

    TimeSpan Later(string job, TimeSpan delay)
    {
        lock (running) { retryAt[job] = time.GetUtcNow() + delay; }
        _ = RetryLaterAsync(delay);
        return delay;
    }

    async Task RetryLaterAsync(TimeSpan delay)
    {
        try { await Task.Delay(delay, time); Drain(); }
        catch (Exception x) { log?.Invoke($"lite: saved long sends could not be resumed ({x.GetType().Name})"); }
    }

    void Drain()
    {
        try { ResumeSaved(early: false); }
        catch (Exception x) { log?.Invoke($"lite: saved long sends could not be resumed ({x.GetType().Name})"); }
    }

    async Task ForgetAsync(LongBlob blob) { try { await Blobs!.ForgetAsync(blob.Ref); } catch (Exception) { } }

    Task RunJob(VerifiedEnvelope verified, LongBlob blob, string key, long generation, string job, LongJob saved) => Task.Run(async () =>
    {
        try { await FetchAndDeliverAsync(verified, blob, key, generation, job, saved); }
        catch (Exception x) { log?.Invoke($"lite: long send {verified.Body.Request} failed: {x.GetType().Name}"); }
        finally
        {
            Interlocked.Decrement(ref blobFetches);
            lock (running) { running.Remove(job); }
            // Its slot may be what a saved job was waiting for.
            Drain();
        }
    });

    // u69 PR2b (#7568): resumes every saved long send not already running; the host calls it on each relay connection. Each is checked
    // again as it was accepted (its signature, at the time it was accepted, and the channel that brought it). One saved while delivering
    // may have typed, so it is never delivered again; one past the blob's lifetime or its attempts is dropped. One that finds both fetch
    // slots taken stays saved until a slot frees. Returns how many resumed. A new relay connection tries interrupted ones at once.
    // A jobs folder that cannot be listed costs only the long sends, never the relay connection that calls this.
    public int ResumeLongSends()
    {
        try { return ResumeSaved(early: true); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"lite: saved long sends could not be listed ({x.GetType().Name})");
            return 0;
        }
    }

    // One pass at a time: a pass that held a job only to find no slot has let it go before the next pass, started by the job that frees
    // a slot, looks for it.
    readonly object passes = new();
    int ResumeSaved(bool early)
    {
        lock (passes) { return ResumeSavedOnce(early); }
    }

    int ResumeSavedOnce(bool early)
    {
        if (Blobs is null || LongMessagesFolder is null) { return 0; }
        // Without a relay connection a fetch cannot start; the next connection resumes them.
        if (!early && Blobs.MaxBytes <= 0) { return 0; }
        var folder = Path.Combine(LongMessagesFolder, JobsFolderName);
        if (!Directory.Exists(folder)) { return 0; }
        var resumed = 0;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            DateTimeOffset prior;
            bool done;
            lock (running) { done = finished.Contains(path); }
            if (done) { DeleteJob(path); continue; }
            lock (running)
            {
                // A timer may fire a little before the clock reads its deadline; it counts as due.
                if (!early && retryAt.TryGetValue(path, out var at) && at - time.GetUtcNow() > TimerSlack) { continue; }
                if (!running.Add(path)) { continue; }
                // Cleared before its worker starts, so a deadline that worker sets is never lost; kept if it does not start.
                retryAt.Remove(path, out prior);
            }
            var started = false;
            try { started = Resume(path); }
            catch (Exception x) { log?.Invoke($"lite: a saved long send could not be resumed ({x.GetType().Name})"); }
            finally { lock (running) { if (!started) { running.Remove(path); if (prior != default) { retryAt.TryAdd(path, prior); } } } }
            if (started) { resumed++; }
        }
        lock (running) { foreach (var gone in retryAt.Keys.Where(p => !File.Exists(p)).ToList()) { retryAt.Remove(gone); } }
        return resumed;
    }

    bool Resume(string path)
    {
        LongJob? job = null;
        LongBlob? blob = null;
        try
        {
            job = JsonSerializer.Deserialize<LongJob>(File.ReadAllBytes(path), JobJson);
            if (job is not null) { using var d = JsonDocument.Parse(job.Blob); blob = LongBlob.Read(d.RootElement); }
        }
        // Not readable now (in use, gone) is not out of shape: it stays for the next pass.
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            if (Written(path) is { } at && time.GetUtcNow() - at > JobLifetime) { DeleteJob(path); log?.Invoke("lite: a saved long send unreadable past its blob's lifetime is dropped"); return false; }
            var later = Later(path, RetryDelay(2));
            log?.Invoke($"lite: a saved long send could not be read now ({x.GetType().Name}); tried again in {later.TotalMinutes:0} min");
            return false;
        }
        catch (JsonException) { }
        if (job is null || blob is null) { DeleteJob(path); log?.Invoke("lite: a saved long send was unreadable and is dropped"); return false; }
        bool Drop(string why)
        {
            _ = ForgetAsync(blob);
            DeleteJob(path);
            log?.Invoke($"lite: a saved long send is dropped: {why}");
            return false;
        }
        if (job.Delivering) { return Drop("the host stopped while delivering it, so it may have typed"); }
        if (time.GetUtcNow().ToUnixTimeSeconds() - job.AcceptedAt > (long)JobLifetime.TotalSeconds) { return Drop("its blob has expired"); }
        if (job.Attempts >= MaxJobAttempts) { return Drop($"its fetch failed {job.Attempts} times"); }
        if (!mode.On) { return Drop("messaging is off"); }
        VerifiedEnvelope verified;
        try
        {
            if (!Codec.TryBase64Url(job.Envelope, out var bytes) || !Codec.TryBase64Url(job.SignPoint, out var signPoint) || !Codec.TryBase64Url(job.PeerStatic, out var peerStatic))
            { return Drop("it is out of shape"); }
            verified = LiteProfile.CheckHashed(Envelope.Parse(bytes), signPoint, job.Account, blob.Sha256, job.AcceptedAt)
                with { SentAt = job.SentAt, SentAtIgnored = job.SentAtIgnored, RequestedPriority = job.Priority, PriorityReason = job.Reason, Topic = job.Topic };
            var b = verified.Body;
            if (b.Principal.Machine != job.PeerId || b.Principal.Add != Codec.Base64Url(SHA256.HashData(peerStatic)) || b.Target.Machine != job.Self)
            { return Drop("it no longer verifies"); }
        }
        catch (EnvelopeException) { return Drop("it no longer verifies"); }
        // Resumed sends share the fetch slots with new ones; one left over waits, saved, for a slot to free.
        if (Interlocked.Increment(ref blobFetches) > MaxBlobFetches) { Interlocked.Decrement(ref blobFetches); return false; }
        var body = verified.Body;
        var key = body.Account + "/" + job.PeerId + "/" + body.Request;
        Replays.Add(key, out var generation, body.Principal.SenderId + ">" + body.Target.Session, body.DataSha256);
        Replays.Record(key, generation, "queued", BlobFetching);
        LastBlobWork = RunJob(verified, blob, key, generation, path, job);
        log?.Invoke($"lite: long send {body.Request} resumed");
        return true;
    }

    // Written whole to a new file, then moved over the old: a job is never half written. It is this host's running job before its file
    // appears, so a resume on another thread never starts it too.
    string SaveJob(LongJob job)
    {
        var folder = PrivateFolder.Ensure(Path.Combine(PrivateFolder.Ensure(LongMessagesFolder!, "the long-messages folder", "no long send is accepted"), JobsFolderName),
            "the long-messages folder", "no long send is accepted");
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json");
        lock (running) { running.Add(path); }
        try { WriteJob(path, job); }
        catch { lock (running) { running.Remove(path); } throw; }
        return path;
    }

    static void WriteJob(string path, LongJob job)
    {
        var temp = path + ".tmp";
        try { PrivateFolder.WriteNew(temp, JsonSerializer.SerializeToUtf8Bytes(job, JobJson)); File.Move(temp, path, overwrite: true); }
        catch { try { File.Delete(temp); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { } throw; }
    }

    static DateTimeOffset? Written(string path)
    {
        try { return File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) : null; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return null; }
    }

    bool DeleteJob(string path)
    {
        try { File.Delete(path); lock (running) { finished.Remove(path); } return true; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            lock (running) { finished.Add(path); }
            log?.Invoke($"lite: a saved long send could not be removed ({x.GetType().Name})");
            return false;
        }
    }

    // What a long send's resume needs: the request as it arrived (envelope, signing key, blob), the channel facts it was checked against
    // and the unsigned fields it was accepted with. Holds the blob's key, so it lives only in this host's private folder.
    internal sealed record LongJob(string Envelope, string SignPoint, string Blob, string PeerId, string PeerStatic, string Self, string Account,
        long AcceptedAt, long? SentAt, bool SentAtIgnored, string Priority, string? Reason, string? Topic, int Attempts = 0, bool Delivering = false);

    // The fetched bytes are dropped here, so a long send holds only its text while it is delivered.
    static async Task<string> ReadCheckedAsync(string part, LongBlob blob)
    {
        var bytes = await File.ReadAllBytesAsync(part);
        if (bytes.Length != blob.Size || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), blob.Hash))
        { throw new InvalidDataException("the fetched text is not the text the sender signed"); }
        var text = Strict.GetString(bytes);
        if (text.Length is 0 or > LongMessages.MaxChars) { throw new InvalidDataException("the fetched text is empty or too long"); }
        return text;
    }

    // A long send's blob as agent.lite.send carries it: the relay's ticket, the 32-byte key it is sealed with, the text's size in bytes and
    // its SHA-256 (both base64url). Null when any part is missing or out of range.
    internal sealed record LongBlob(BlobRef Ref, long Size, string Sha256, byte[] Hash)
    {
        public static LongBlob? Read(JsonElement v)
        {
            if (v.ValueKind != JsonValueKind.Object || !v.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: >= 1 and <= 256 } ticket
                || !v.TryGetProperty("key", out var k) || k.ValueKind != JsonValueKind.String || k.GetString() is not { } key || !Codec.TryBase64Url(key, out var keyBytes) || keyBytes.Length != 32
                || !v.TryGetProperty("size", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt64(out var size) || size is < 1 or > LongMessages.MaxBytes
                || !v.TryGetProperty("sha256", out var h) || h.ValueKind != JsonValueKind.String || h.GetString() is not { } sha || !Codec.TryBase64Url(sha, out var hash) || hash.Length != 32)
            { return null; }
            return new(new BlobRef { Id = ticket, Key = key }, size, sha, hash);
        }
    }
}

// Verified request ids, in memory (a restart forgets them; the 120 s envelope lifetime bounds that; durable store is R6).
// At most Max ids; only expired ones are dropped, so a full table refuses rather than forgets.
public sealed class ReplayStore(TimeProvider time)
{
    public enum Result { Added, Seen, Conflict, Full }
    public const int Max = 4096;
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(150);

    // What the first attempt became (docs/protocol/agent-lite.md "Receipt lookup", #3875): a state and nothing else, never the text.
    public readonly record struct Outcome(string State, string? Code, string? DataSha256 = null);
    // The signed principal of the original request (a session, or a script's identity) keeps one sender from reading another's outcome on the same host.
    readonly record struct Entry(DateTimeOffset Until, Outcome Outcome, string Principal, long Generation);
    readonly Dictionary<string, Entry> ids = new(StringComparer.Ordinal);
    readonly object gate = new();
    long nextGeneration;
    public int Count { get { lock (gate) { return ids.Count; } } }
    public Result Add(string key, out long generation, string principal = "", string? dataSha256 = null)
    {
        generation = 0;
        lock (gate)
        {
            var now = time.GetUtcNow();
            if (ids.TryGetValue(key, out var seen) && seen.Until > now)
            {
                generation = seen.Generation;
                return string.Equals(seen.Principal, principal, StringComparison.Ordinal) && string.Equals(seen.Outcome.DataSha256, dataSha256, StringComparison.Ordinal) ? Result.Seen : Result.Conflict;
            }
            if (ids.Count >= Max)
            {
                foreach (var k in ids.Where(p => p.Value.Until <= now).Select(p => p.Key).ToList()) { ids.Remove(k); }
                if (ids.Count >= Max) { return Result.Full; }
            }
            generation = ++nextGeneration;
            ids[key] = new(now + Lifetime, new Outcome("in-flight", null, dataSha256), principal, generation);
            return Result.Added;
        }
    }

    // Fence expired attempts from a replacement entry; delivered stays terminal within its own generation.
    public void Record(string key, long generation, string state, string? code)
    {
        lock (gate) { if (ids.TryGetValue(key, out var e) && e.Generation == generation && e.Until > time.GetUtcNow() && e.Outcome.State != "delivered") { ids[key] = e with { Outcome = e.Outcome with { State = state, Code = code } }; } }
    }

    // Looks an id up without adding it: null when it is unknown, expired, or was made by another principal.
    public Outcome? Peek(string key, string principal = "")
    {
        lock (gate) { return ids.TryGetValue(key, out var e) && e.Until > time.GetUtcNow() && string.Equals(e.Principal, principal, StringComparison.Ordinal) ? e.Outcome : null; }
    }
}

// Per sending session to receiving session: 6 a minute, 60 an hour, in memory. An active pair keeps its window; only idle
// pairs are dropped. One peer holds at most MaxPerPeer pairs, so it cannot starve the rest.
// Every accepted hit has its own token, so a delivery that typed nothing gives back exactly the hit its own request took. Giving back
// "the newest hit" instead would take a later, typed send's and free the budget too early (an overlapping send admits a seventh).
public sealed class RateCap(TimeProvider time)
{
    public const int PerMinute = 6, PerHour = 60, MaxPairs = 1024, MaxPerPeer = 64;
    readonly Dictionary<(string Peer, string Pair), List<(long Id, DateTimeOffset At)>> hits = new();
    readonly object gate = new();
    long next;

    public bool Allow(string peer, string pair) => TryAllow(peer, pair, out _);

    // token is this request's own hit, for Refund; 0 when refused.
    public bool TryAllow(string peer, string pair, out long token)
    {
        token = 0;
        lock (gate)
        {
            var now = time.GetUtcNow();
            var key = (peer, pair);
            if (!hits.TryGetValue(key, out var q))
            {
                if (hits.Count >= MaxPairs || hits.Count(p => p.Key.Peer == peer) >= MaxPerPeer)
                {
                    foreach (var k in hits.Where(p => p.Value.Count == 0 || now - p.Value[^1].At >= TimeSpan.FromHours(1)).Select(p => p.Key).ToList()) { hits.Remove(k); }
                    if (hits.Count >= MaxPairs || hits.Count(p => p.Key.Peer == peer) >= MaxPerPeer) { return false; }
                }
                hits[key] = q = new();
            }
            q.RemoveAll(h => now - h.At >= TimeSpan.FromHours(1));
            if (q.Count >= PerHour || q.Count(h => now - h.At < TimeSpan.FromMinutes(1)) >= PerMinute) { return false; }
            token = ++next;
            q.Add((token, now));
            return true;
        }
    }

    // Gives back exactly the hit issued as token. A hit already pruned, a second refund, an unknown pair or token 0 (a replay) finds nothing and does nothing.
    public void Refund(string peer, string pair, long token)
    {
        lock (gate)
        {
            if (token > 0 && hits.TryGetValue((peer, pair), out var q)) { q.RemoveAll(h => h.Id == token); }
        }
    }
}
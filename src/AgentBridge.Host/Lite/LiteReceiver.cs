using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.AgentEnvelope;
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
    // Optional (#8536): LiteDoorbell's code when the target session gets no doorbell. Older senders ignore it.
    [JsonPropertyName("doorbell"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Doorbell { get; init; }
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

    readonly TimeProvider time = time ?? TimeProvider.System;
    public ReplayStore Replays { get; } = new(time ?? TimeProvider.System);
    public RateCap Rates { get; } = new(time ?? TimeProvider.System);
    readonly RateCap receiptRates = new(time ?? TimeProvider.System);
    internal Action<LiteChannel, VerifiedEnvelope>? AuthenticatedActivity { get; set; }
    internal Func<VerifiedEnvelope, Guid, bool, string?>? ClaimReply { get; init; }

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
        string? text; UnverifiedEnvelope envelope;
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("envelope", out var e) || e.ValueKind != JsonValueKind.String
            || !data.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String
            || !data.TryGetProperty("signPoint", out var p) || p.ValueKind != JsonValueKind.String
            || (text = t.GetString()) is null || text.Length > MaxText
            || !Codec.TryBase64Url(e.GetString()!, out var bytes) || !Codec.TryBase64Url(p.GetString()!, out var signPoint)) { return Refuse(Malformed); }
        // Agent attachments (S1): the files the message names, bound into what the envelope signs.
        if (LiteAttachments.Read(data) is not { } files) { return Refuse(Malformed); }
        try { envelope = Envelope.Parse(bytes); }
        catch (EnvelopeException x) { return Refuse(x.Code, cause: LiteRefusalCause.Envelope); }

        var probe = envelope.Body.Action == LiteProfile.ReceiptAction;
        if (probe && (text.Length != 0 || files.Count != 0)) { return Refuse(Malformed, envelope.Body.Request); }
        VerifiedEnvelope verified; try { verified = probe ? LiteProfile.CheckReceipt(envelope, signPoint, channel.Account, time.GetUtcNow().ToUnixTimeSeconds()) : LiteProfile.Check(envelope, signPoint, channel.Account, LiteAttachments.Bind(text, files), time.GetUtcNow().ToUnixTimeSeconds()); }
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
        var key = body.Account + "/" + channel.PeerId + "/" + body.Request;
        // The journal answers only the same principal about the same target session: a reused id never reports another session's attempt (#3891).
        var owner = body.Principal.SenderId + ">" + body.Target.Session;
        // A receipt lookup (#3875): what the first attempt of this id became, for the peer that made it. Never delivery, never added.
        if (probe)
        {
            if (!receiptRates.Allow(channel.PeerId, body.Request)) { return Stopped(Refuse(Rate, body.Request)); }
            // The durable record (Eng, Dec 14) outlives the 150 s replay memory; a confirmed delivery in memory still wins.
            // The record binds its body only by HMAC, so its answer carries a digest only from an attempt whose body the lane itself took
            // against that record (LaneBody: a lane Offer that was not refused). An inbox, refused, rate-limited or forgotten attempt lends
            // none, so the sender learns the state but cannot take it as proof for its text.
            var remembered = Replays.Peek(key, owner);
            if (remembered is not { State: "delivered" }
                && (deliver as ILiteReceiptRecord)?.Recorded(verified) is { Outcome: LiteKind.Delivered or LiteKind.Queued or LiteKind.Pending or LiteKind.Unconfirmed } held)
            {
                return new LiteAck("receipt", held.Outcome.ToString()!.ToLowerInvariant(), body.Request, mode.KillEpoch)
                { DataSha256 = remembered is { LaneBody: true } taken ? taken.DataSha256 : null };
            }
            // A refusal that could not have typed answers its own status (#3891); older receivers said `receipt` + `refused:<code>` even when it may have.
            return remembered is not { } o ? new LiteAck("unknown", null, body.Request, mode.KillEpoch)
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
        var seen = Replays.Add(key, out var generation, owner, body.DataSha256);
        var reclaimed = seen == ReplayStore.Result.Reclaimed;
        switch (seen)
        {
            // #10727 review: another attempt holds this id's lease and may still admit it, so this one never re-drives it, overwrites it or vouches.
            case ReplayStore.Result.Held when query?.Admits(verified) == true: return Stopped(new LiteAck("unconfirmed", Replay, body.Request, mode.KillEpoch, ReplyTo: replyTo));
            case ReplayStore.Result.Seen or ReplayStore.Result.Reclaimed or ReplayStore.Result.Held:
                if (query is null) { if (seen != ReplayStore.Result.Held) { new ReplayStore.Running(Replays, key, generation).Dispose(); } return Stopped(Refuse(Replay, body.Request)); }
                replay = true; break;
            // Another sender or other text reusing an id is not a replay: refuse it before any query, so it can never answer for or advance the first receipt.
            case ReplayStore.Result.Conflict: return Stopped(Refuse(Replay, body.Request));
            case ReplayStore.Result.Full: return Stopped(Refuse(Busy, body.Request, LiteRefusalCause.ReplayFull));
        }
        using var running = seen == ReplayStore.Result.Held ? null : new ReplayStore.Running(Replays, key, generation);
        long rateToken = 0;
        // Before reading durable history, a refusal (rate, or a reply marker used before a restart) cannot certify that an earlier attempt never typed.
        if (!replay && !Rates.TryAllow(channel.PeerId, body.Principal.SenderId + ">" + body.Target.Session, out rateToken)) { Replays.Record(key, generation, "unconfirmed", Rate); return Stopped(Refuse(Rate, body.Request)); }
        if (!replay) { AuthenticatedActivity?.Invoke(channel, verified); }
        LiteDelivery result; try
        {
            if (replyTo is { } marker && (ClaimReply is { } claim ? claim(verified, marker, replay) : "replyUnavailable") is { } refused)
            { if (!replay) { Replays.Record(key, generation, "unconfirmed", refused); } return Refuse(refused, body.Request); }
            result = replay ? await query!.QueryAsync(verified, text, files, ct) : await deliver.DeliverAsync(verified, text, files, ct);
        }
        // Keys may have gone before it failed or was cancelled, so the journal says unconfirmed, never refused (#3875).
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { if (!replay || reclaimed) { Replays.Record(key, generation, "unconfirmed", DeliveryFailed); } throw; }
        catch (Exception x) when (x is not OperationCanceledException || !ct.IsCancellationRequested) { if (!replay || reclaimed) { Replays.Record(key, generation, "unconfirmed", DeliveryFailed); } return Stopped(Refuse(DeliveryFailed, body.Request)); }
        // #10727 review: a lease holder replaying an id not ended inbox-busy may have had it taken, so backpressure is unconfirmed, never vouched busy.
        if (replay && !reclaimed && LiteDeliver.IsInboxBusy(result.Code))
        { return Stopped(new LiteAck("unconfirmed", result.Code![LiteDeliver.InboxBusy.Length..], body.Request, mode.KillEpoch, ReplyTo: replyTo)); }
        // The budget counts deliveries that may have typed. A plain refusal typed nothing (busy, notReplyTarget, composerNotEmpty, ...), so it gives the hit back:
        // otherwise busy retries lock a pair out with rate (#1117). Pending, queued, unconfirmed and a thrown delivery may have typed, so they stay spent.
        if (!replay && !result.Typed && !result.MayHaveTyped && result.Code is not null && result.Outcome is null or LiteKind.Refused) { Rates.Refund(channel.PeerId, body.Principal.SenderId + ">" + body.Target.Session, rateToken); }
        var attention = (deliver as ILiteAttention)?.Attention;
        // #8536: a message that went typed or was held, to a session this host's setting covers but whose reader never proved itself, says so.
        // #8562 review: the reason the deliverer recorded as it routed the message (inbox mail has none), never the reader's state read now.
        var doorbell = LiteDoorbell.IsCode(result.Doorbell) ? result.Doorbell : null;
        if (!result.Typed && result.Outcome is LiteKind.Pending or LiteKind.Queued or LiteKind.Unconfirmed)
        { return Done(key, generation, new LiteAck(result.Outcome.Value.ToString().ToLowerInvariant(), result.Code, body.Request, mode.KillEpoch, attention, ReplyTo: replyTo,
            Durable: result is { Outcome: LiteKind.Queued, Durable: true } ? true : null) { Doorbell = doorbell }, result.LaneBody); }
        var ack = (result.Typed && result.Outcome is null or LiteKind.Delivered
            ? new LiteAck("delivered", null, body.Request, mode.KillEpoch, At: result.At?.ToUniversalTime(), ReplyTo: replyTo) { Doorbell = doorbell }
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
    LiteAck Done(string key, long generation, LiteAck ack, bool laneBody = false) { Replays.Record(key, generation, ack.Status, ack.Code, laneBody); return ack; }
}

// Verified request ids, in memory (a restart forgets them; the 120 s envelope lifetime bounds that; durable store is R6).
// At most Max ids; only expired ones are dropped, so a full table refuses rather than forgets.
public sealed class ReplayStore(TimeProvider time)
{
    // #10727 review: Added, Seen and Reclaimed (Seen, ended inbox-busy, so busy may be vouched again) take the id's one lease; Held: another has it.
    public enum Result { Added, Seen, Conflict, Full, Reclaimed, Held }
    public const int Max = 4096;
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(150);

    // What the first attempt became (docs/protocol/agent-lite.md "Receipt lookup", #3875): a state and nothing else, never the text.
    public readonly record struct Outcome(string State, string? Code, string? DataSha256 = null, bool LaneBody = false);
    // The signed principal of the original request (a session, or a script's identity) keeps one sender from reading another's outcome on the same host.
    // Live: its first attempt has not recorded an outcome yet (#10727 review: it may still admit the id, so it outlives Until for its own request).
    readonly record struct Entry(DateTimeOffset Until, Outcome Outcome, string Principal, long Generation, bool Live = false);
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
            if (ids.TryGetValue(key, out var seen) && (seen.Until > now || seen.Live))
            {
                generation = seen.Generation;
                if (!Same(seen) || seen.Live) { return Same(seen) ? Result.Held : Result.Conflict; }
                ids[key] = seen with { Live = true }; return seen.Outcome.State == "refused" && LiteDeliver.IsInboxBusy(seen.Outcome.Code) ? Result.Reclaimed : Result.Seen;
            }
            if (ids.Count >= Max)
            {
                foreach (var k in ids.Where(p => p.Value.Until <= now && !p.Value.Live).Select(p => p.Key).ToList()) { ids.Remove(k); }
                if (ids.Count >= Max) { return Result.Full; }
            }
            generation = ++nextGeneration;
            ids[key] = new(now + Lifetime, new Outcome("in-flight", null, dataSha256), principal, generation, Live: true);
            return Result.Added;
        }
        bool Same(Entry e) => string.Equals(e.Principal, principal, StringComparison.Ordinal) && string.Equals(e.Outcome.DataSha256, dataSha256, StringComparison.Ordinal);
    }

    // Fence expired attempts from a replacement entry; delivered stays terminal within its own generation. laneBody, once an attempt of this
    // entry's digest had its body taken by the lane, stays: a later answer of the same entry cannot unprove it.
    public void Record(string key, long generation, string state, string? code, bool laneBody = false)
    {
        lock (gate) { if (ids.TryGetValue(key, out var e) && e.Generation == generation && e.Until > time.GetUtcNow() && e.Outcome.State != "delivered") { ids[key] = e with { Outcome = e.Outcome with { State = state, Code = code, LaneBody = e.Outcome.LaneBody || laneBody } }; } }
    }

    // An attempt running this id (a first one, or a reclaim): disposing it, however it ends, lets a retry reclaim the id and an expired one be pruned.
    public sealed class Running(ReplayStore store, string key, long generation) : IDisposable { public void Dispose() { lock (store.gate) { if (store.ids.TryGetValue(key, out var e) && e.Generation == generation) { store.ids[key] = e with { Live = false }; } } } }

    // Looks an id up without adding it: null when it is unknown, expired, or was made by another principal. Leased again, a refusal reads in-flight (#10727 review).
    public Outcome? Peek(string key, string principal = "")
    {
        lock (gate) { return ids.TryGetValue(key, out var e) && (e.Until > time.GetUtcNow() || e.Live) && string.Equals(e.Principal, principal, StringComparison.Ordinal) ? e.Live && e.Outcome.State == "refused" ? e.Outcome with { State = "in-flight", Code = null } : e.Outcome : null; }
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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

public enum DeliveryState { Enqueued, Handoff, Typed, Delivered, Acked, Dropped, Unconfirmed, Demoted, Priority, Refused }
public sealed record DeliveryJournalRecord(string Session, DeliveryHeader Header, string State,
    DateTimeOffset RecordedAt, string Hmac, int? InjectorResult = null, bool? BoxClear = null, string? Reason = null)
{
    public PriorityCapability? Capability { get; init; }
    public string? PriorityReason { get; init; }
    public string? PriorityPrevious { get; init; }
    public string? PriorityBinding { get; init; }
    public string? TerminalHmac { get; init; }
    public string? ScratchHmac { get; init; }
    public string? ReplayHmac { get; init; }
    public MailboxFields? Mailbox { get; init; }
    // #8018: keyed digest of the signed text (dataSha256) this request was admitted for; never the hash itself. Null proves nothing.
    public string? ReceiptDigest { get; init; }
}

// Node-bound evidence only: replay metadata, never payloads or key sends.
public sealed partial class DeliveryJournal : IDisposable
{
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    const string ScratchDomain = "scratch-history-v1";
    const string ScratchEpoch = "scratch-epoch-v1:";
    internal const string KeysMarked = "keys-marked";
    readonly object gate = new();
    readonly HMACSHA256 hmac;
    readonly Action<byte[]> append;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly IDictionary<(string, string), DeliveryJournalRecord> latest;
    readonly Dictionary<(string, string), DeliveryJournalRecord> handoffs = [];
    readonly HashSet<(string, string)> handoffHistory = [];
    readonly HashSet<(string, string)> droppedHistory = [];
    readonly Dictionary<(string, char), long> reserved = [];
    readonly HashSet<(string, string)> replayed = [];
    readonly HashSet<(string, string)> unverified = [];
    readonly HashSet<DeliveryJournalRecord> replayEvidence = [];
    // UUIDs with a possible send in replayEvidence: their bodies reconcile it at every restart (DeliveryJournal.Spent).
    readonly HashSet<(string, string)> sendEvidence = [];
    internal bool Uncertain { get; private set; }
    internal bool ScratchHistoryAvailable { get; private set; }
    bool scratchBlocked;
    readonly List<DeliveryJournalRecord> scratchHistory = [];
    byte[] scratchStamp = [];
    bool scratchEpoch, scratchModern, scratchDamaged;

    public DeliveryJournal(string diagnosticsFile, Action<string> log, TimeProvider? time = null)
        : this(HostKey(diagnosticsFile), b => Append(JournalFile(diagnosticsFile), b), log,
            Reservations(JournalFile(diagnosticsFile), out var tail), HeadAnchor(diagnosticsFile), time: time)
    {
        // Cut only after replay accepted every complete record: a replay refusal must leave the tail for review too.
        CutTornTail(JournalFile(diagnosticsFile), tail, log);
        ScratchHistoryAvailable = File.Exists(JournalFile(diagnosticsFile));
    }

    // HostKey has already required Windows and made this folder private.
    static IPriorityAnchor HeadAnchor(string diagnosticsFile) => OperatingSystem.IsWindows()
        ? new DpapiPriorityAnchor(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(diagnosticsFile))!, "delivery.head"))
        : throw new PlatformNotSupportedException("The priority head requires DPAPI.");

    internal DeliveryJournal(byte[] key, Action<byte[]> append, Action<string> log,
        IEnumerable<DeliveryJournalRecord>? reservations = null, IPriorityAnchor? anchor = null,
        IDictionary<(string, string), DeliveryJournalRecord>? latestRecords = null, TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        latest = latestRecords ?? new Dictionary<(string, string), DeliveryJournalRecord>();
        this.anchor = anchor;
        hmac = new HMACSHA256(key);
        CryptographicOperations.ZeroMemory(key);
        this.append = bytes =>
        {
            if (scratchBlocked) { throw new IOException("Scratch protection failed; reopen before writing delivery history."); }
            append(bytes);
            TrackScratch(bytes);
        };
        this.log = log;
        var records = (reservations ?? []).ToArray();
        ScratchHistoryAvailable = reservations is not null;
        var stateCounts = new Dictionary<DeliveryState, int>();
        var invalidStates = 0;
        var unavailableBodies = 0;
        var beforeHandoff = new Dictionary<(string, string), (DeliveryJournalRecord Prior, bool Unverified, long Order,
            DeliveryJournalRecord? First, List<DeliveryJournalRecord> Handoffs)>();
        var facts = records.Where(r => r.State == "priority" && Matches(r, "")).ToArray();
        foreach (var r in records)
        {
            var epoch = r.Session is "" && r.Reason?.StartsWith(ScratchEpoch, StringComparison.Ordinal) == true;
            var boundary = epoch && !scratchEpoch && !scratchDamaged && r.State == "dropped" && r.Header.N == 0 &&
                r.Header.From == "system" && r.Reason == ScratchEpoch + Convert.ToHexString(scratchStamp) && Matches(r, "");
            TrackScratch(JsonSerializer.SerializeToUtf8Bytes(r, ProtocolJson.Options));
            if (epoch)
            {
                if (boundary) { scratchHistory.Clear(); scratchEpoch = true; }
                else { scratchDamaged = true; scratchHistory.Add(r); log("delivery scratch epoch rejected; cleanup deferred"); }
                continue;
            }
            if (r.Mailbox is not null) { ReplayMailbox(r); continue; }
            var modern = r.ScratchHmac is { } proof && Matches(r with { Hmac = proof }, "", scratch: true);
            if (!(r.Header.N == 0 && Matches(r, "") || modern || Authentic(r)))
            {
                scratchHistory.Add(r);
                scratchDamaged |= r.Header.N == 0 || r.ScratchHmac is not null || scratchModern || scratchEpoch;
            }
            scratchModern |= modern;
            RememberTerminal(r);
            var validState = Enum.TryParse<DeliveryState>(r.State, true, out var state) && Enum.IsDefined(state);
            if (validState) { stateCounts[state] = stateCounts.GetValueOrDefault(state) + 1; }
            else { invalidStates++; }
            var id = (r.Session, r.Header.Id);
            // MACs authenticate records, not their order. Once a chain ends it cannot restart for this UUID.
            if (beforeHandoff.TryGetValue(id, out var chain))
            {
                if (state == DeliveryState.Handoff && r.Reason == KeysMarked && Advancing(r) &&
                    r.Header == chain.Prior.Header with { Seq = r.Header.Seq }) { chain.Handoffs.Add(r); }
                else if (state == DeliveryState.Demoted && chain.Prior.State == "enqueued" && r.Reason is not null &&
                    r.Header == chain.Prior.Header with { Priority = "normal" })
                {
                    chain.Handoffs.Add(r);
                    beforeHandoff[id] = chain with { Prior = r, Order = position + 1 };
                }
                else { beforeHandoff.Remove(id); }
            }
            else if (validState && state == DeliveryState.Handoff && r.Reason == KeysMarked && !handoffHistory.Contains(id) &&
                latest.TryGetValue(id, out var prior) && prior.State is "enqueued" or "demoted" && Advancing(r) &&
                r.Header == prior.Header with { Seq = r.Header.Seq })
            { beforeHandoff[id] = (prior, unverified.Contains(id), laneOrder.GetValueOrDefault(id), firstEnqueue.GetValueOrDefault(id), [prior, r]); }
            // Quarantine must not erase a possible submission when a later authentic enqueue reappears.
            if (validState && state is DeliveryState.Handoff or DeliveryState.Typed or DeliveryState.Unconfirmed)
            { handoffHistory.Add(id); }
            if (validState && state == DeliveryState.Priority) { ReplayPriority(r, facts); continue; }
            var refused = RefusePriorityChain(r, facts);
            if (refused) { beforeHandoff.Remove(id); }
            if (!validState || r.Capability is not null || r.PriorityReason is not null || r.PriorityPrevious is not null ||
                r.PriorityBinding is not null || r.Header.N == 0 && !Matches(r, ""))
            {
                if (refused) { UnconfirmedReplay(r); continue; }
                throw new InvalidDataException("Delivery journal evidence cannot enter legacy replay.");
            }
            if (state == DeliveryState.Dropped) { droppedHistory.Add(id); }
            if (r.Header.N != 0 && (refused || state is not (DeliveryState.Enqueued or DeliveryState.Demoted)))
            { unverified.Add(id); unavailableBodies++; }
            // A MAC-valid zero-body record linked to refused priority evidence is still inert history, never Dropped.
            else if (refused) { unverified.Add(id); }
            else { unverified.Remove(id); }
            if (r.Header.N != 0 && r.TerminalHmac is null && !ReplayIdentity(r) || refused) { Evidence(r); }
            SetLatest(r);
            replayed.Add(id);
            if (state != DeliveryState.Handoff || refused && r.Header.Seq is null) { continue; }
            _ = DeliveryEnvelope.Format(r.Header, "");
            handoffs[id] = r;
            var seq = r.Header.Seq!;
            var lane = (r.Session, seq[0]);
            reserved[lane] = Math.Max(reserved.GetValueOrDefault(lane), long.Parse(seq[1..], System.Globalization.CultureInfo.InvariantCulture));
        }
        // Expose candidates to body-backed recovery, but keep the possible-send fence until every record authenticates.
        var restored = 0;
        foreach (var (id, (prior, wasUnverified, order, first, chain)) in beforeHandoff)
        {
            if (!latest.TryGetValue(id, out var last) ||
                last != chain[^1] || terminals.ContainsKey(id.Item2)) { continue; }
            if (wasUnverified) { unverified.Add(id); } else { unverified.Remove(id); }
            SetLatest(prior);
            if (order != 0 && pendingBySession.TryGetValue(id.Item1, out var pending) && pending.Remove(laneOrder[id]))
            { pending.Add(laneOrder[id] = order, prior); }
            if (first is not null) { firstEnqueue[id] = first; }
            keysMarked[id] = chain;
            restored++;
        }
        FinishMailboxReplay();
        VerifyAnchor();
        if (records.Length > 0)
        {
            var counts = string.Join(", ", Enum.GetValues<DeliveryState>()
                .Select(state => $"{state.ToString().ToLowerInvariant()}={stateCounts.GetValueOrDefault(state)}"));
            log($"delivery journal replay: records={records.Length}; states: {counts}, invalid={invalidStates}; " +
                $"body unavailable={unavailableBodies}; keys-marked restored={restored}; replay is unconfirmed and inert for authority");
        }

        bool Advancing(DeliveryJournalRecord r) => r.Header.Seq is { Length: > 1 } seq &&
            long.TryParse(seq.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) &&
            n > reserved.GetValueOrDefault((r.Session, seq[0]));
    }

    static string JournalFile(string diagnosticsFile) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(diagnosticsFile))!, "delivery.jsonl");

    void TrackScratch(byte[] bytes) => scratchStamp = SHA256.HashData([.. scratchStamp, .. bytes]);

    internal bool NeedsScratchEpoch
    {
        get { lock (gate) { return !Uncertain && !scratchEpoch && !scratchDamaged && scratchHistory.Count > 0 && !mailboxDamaged; } }
    }

    internal void EstablishScratchEpoch(Action protect)
    {
        lock (gate)
        {
            if (!NeedsScratchEpoch) { throw new InvalidOperationException("Legacy scratch protection is not eligible."); }
            try { protect(); }
            catch { log("legacy scratch upgrade deferred; history kept and no epoch written"); throw; }
            ProtectScratch(() =>
            {
                // This boundary attests protection of existing artifacts, never the truth of legacy UUIDs.
                var now = time.GetUtcNow();
                var record = new DeliveryJournalRecord("", new("system", Guid.NewGuid().ToString("D"), null, now, "normal", 0),
                    "dropped", now, "", Reason: ScratchEpoch + Convert.ToHexString(scratchStamp));
                record = record with { Hmac = Convert.ToBase64String(Mac(record, "")) };
                append(JsonSerializer.SerializeToUtf8Bytes(record, ProtocolJson.Options));
                scratchHistory.Clear();
                scratchEpoch = true;
            });
        }
    }

    internal bool VerifyScratchHistory(Func<Guid, DeliveryQueueItem?>? load = null)
    {
        lock (gate)
        {
            if (load is not null)
            {
                scratchHistory.RemoveAll(r => Guid.TryParseExact(r.Header.Id, "D", out var id) &&
                    load(id) is { } item && Matches(r, item.Body));
            }
            return scratchHistory.Count == 0;
        }
    }

    internal bool AuthenticatesStoredBody(DeliveryQueueItem item)
    {
        lock (gate)
        {
            if (mailbox.TryGetValue(item.Request.ToString("D"), out var entry))
            { return SameOffer(item, entry.Class, evenHeld: true) == true; }
            return Find(item.Request) is { } record && record.Session == item.Target &&
                record.Header.From.Split(" (", StringSplitOptions.None)[0] == new DeliverySender(item.Sender.Id, Owner: item.Sender.Owner).From &&
                MatchesOffer(record, item.Body);
        }
    }

    // Mailbox initialization can fall back to typed delivery; its journal must keep the same refusal.
    internal void ProtectScratch(Action protect)
    {
        lock (gate)
        {
            try { protect(); }
            catch
            {
                Uncertain = scratchBlocked = true;
                log("delivery scratch protection failed; all journal writes refused until reopen");
                throw;
            }
        }
    }
    internal void PayloadRemovalFailed(Exception error) =>
        log($"queued payload removal failed ({error.GetType().Name}); retained for a later cleanup");

    // #6403: power loss, a full disk or an interrupted write can leave the last append without its newline. Append
    // flushes only after the newline and Write acknowledges only after Append, so that record was never acknowledged
    // or acted on, and dropping it equals crashing just before it. Before, opening threw on it (or replayed an
    // unterminated record) and every restart failed the same way, stranding accepted traffic. Only bytes after the
    // last newline are cut, and only once every complete line has parsed and replayed: a damaged complete line, a
    // replay refusal or a tail longer than one record still refuses and leaves the file as found.
    static IEnumerable<DeliveryJournalRecord> Reservations(string file, out JournalTail tail)
    {
        tail = default;
        if (!File.Exists(file)) { return []; }
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var torn = TornTail(stream);
        var complete = stream.Length - torn;
        tail = new(stream.Length, torn);
        stream.Position = 0;
        var records = new List<DeliveryJournalRecord>();
        // Split on LF over the measured prefix only, so no byte of the cut tail is ever parsed.
        var line = new MemoryStream();
        var buffer = new byte[64 * 1024];
        for (long read = 0; read < complete;)
        {
            var n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, complete - read));
            if (n == 0) { throw new EndOfStreamException("Delivery journal shrank while it was read."); }
            read += n;
            var start = 0;
            for (var i = Array.IndexOf(buffer, (byte)'\n', 0, n); i >= 0; i = Array.IndexOf(buffer, (byte)'\n', start, n - start))
            {
                line.Write(buffer, start, i - start);
                records.Add(JsonSerializer.Deserialize<DeliveryJournalRecord>(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length),
                    ProtocolJson.Options) ?? throw new InvalidDataException("Invalid delivery journal reservation."));
                line.SetLength(0);
                start = i + 1;
            }
            line.Write(buffer, start, n - start);
        }
        return records;
    }

    readonly record struct JournalTail(long Length, int Torn);

    static void CutTornTail(string file, JournalTail tail, Action<string> log)
    {
        if (tail.Torn == 0) { return; }
        using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        // The file was closed during replay; a different length means someone else wrote it, so cut nothing.
        if (stream.Length != tail.Length) { throw new InvalidDataException("Delivery journal changed while it was opened; its tail is not cut."); }
        stream.SetLength(tail.Length - tail.Torn);
        stream.Flush(true);
        log($"delivery journal torn tail dropped (bytes={tail.Torn}); every complete record is kept");
    }

    // Far above any metadata record; a longer unterminated tail is damage, not one cut append.
    const int MaxTornTail = 64 * 1024;

    static int TornTail(FileStream stream)
    {
        var length = stream.Length;
        if (length == 0) { return 0; }
        stream.Seek(-1, SeekOrigin.End);
        if (stream.ReadByte() == '\n') { return 0; }
        var window = (int)Math.Min(length, MaxTornTail + 1);
        var buffer = new byte[window];
        stream.Seek(-window, SeekOrigin.End);
        stream.ReadExactly(buffer);
        var last = Array.LastIndexOf(buffer, (byte)'\n');
        if (last < 0 && length > MaxTornTail)
        { throw new InvalidDataException("Delivery journal tail is longer than one record; it is not cut."); }
        return window - last - 1;
    }

    // marked: the caller writes Typed before any key goes, so a handoff with no later record provably typed nothing.
    internal DeliveryHeader ReserveHandoff(string session, DeliveryHeader header, string body, char lane, bool marked = false)
    {
        lock (gate)
        {
            if (lane is not ('u' or 'q')) { throw new ArgumentException("Invalid delivery lane.", nameof(lane)); }
            if (terminals.ContainsKey(header.Id)) { throw new InvalidOperationException("Terminal delivery cannot be handed off again."); }
            if (replayed.Contains((session, header.Id))) { throw new InvalidOperationException("Replayed delivery UUID cannot be handed off again."); }
            var next = checked(reserved.GetValueOrDefault((session, lane)) + 1);
            header = header with { Seq = lane + next.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            Write(session, header, body, DeliveryState.Handoff, reason: marked ? KeysMarked : null);
            return handoffs[(session, header.Id)].Header;
        }
    }

    public DeliveryState? State(string session, string id)
    {
        lock (gate)
        {
            var key = (session, id);
            return replayed.Contains(key) ? unverified.Contains(key) || handoffs.ContainsKey(key) || handoffHistory.Contains(key) ? DeliveryState.Unconfirmed : DeliveryState.Dropped :
                latest.TryGetValue(key, out var r) ? Enum.Parse<DeliveryState>(r.State, true) : null;
        }
    }

    internal DeliveryJournalRecord? Find(Guid request, string? session = null)
    {
        lock (gate)
        {
            if (terminals.TryGetValue(request.ToString("D"), out var terminal)) { return terminal; }
            var matches = latest.Values.Where(r => r.Header.Id == request.ToString("D")).ToArray();
            if (matches.Length > 1) { log("delivery UUID has conflicting sessions; explicit target binding required"); }
            return matches.Length > 1 && session is null ? null :
                matches.FirstOrDefault(r => r.Session == session) ?? matches.FirstOrDefault();
        }
    }

    internal bool MatchesOffer(DeliveryJournalRecord record, string body)
    {
        lock (gate)
        {
            return Matches(handoffs.GetValueOrDefault((record.Session, record.Header.Id), record),
                DeliveryEnvelope.Prepare(record.Header, body).Body);
        }
    }

    public DeliveryState Write(string session, DeliveryHeader header, string body, DeliveryState state,
        int? injectorResult = null, bool? boxClear = null, string? reason = null) =>
        Write(session, header, body, state, injectorResult, boxClear, reason, null);

    // refusedBy: the lane whose store refused a Refused offer, for its diagnostics record only (#737 S3).
    internal DeliveryState Write(string session, DeliveryHeader header, string body, DeliveryState state,
        int? injectorResult, bool? boxClear, string? reason, Core.Diagnostics.DeliveryLaneCode? refusedBy, string? dataSha256 = null)
    {
        lock (gate)
        {
            var owner = header.From.StartsWith("owner:", StringComparison.Ordinal);
            if (Mailed(header.Id, session, owner))
            { throw Refused(header.Id, session, owner) ? new MailboxDamagedException() : new InvalidOperationException("A mailboxed delivery is never typed."); }
            (header, body) = DeliveryEnvelope.Prepare(header, body);
            _ = DeliveryEnvelope.Format(header with { Seq = header.Seq ?? "q1" }, body);
            var id = (session, header.Id);
            if (terminals.TryGetValue(header.Id, out var terminal))
            {
                if (terminal.Session != session || terminal.Header != header || !Matches(terminal, body))
                { throw new InvalidOperationException("Terminal delivery is bound to another offer."); }
                if (state != DeliveryState.Acked && state != DeliveryState.Priority && Enum.IsDefined(state))
                { return Enum.Parse<DeliveryState>(terminal.State, true); }
            }
            latest.TryGetValue(id, out var prior);
            if (!Enum.IsDefined(state) || state == DeliveryState.Priority || state == DeliveryState.Enqueued && prior is not null ||
                prior?.State is "delivered" or "acked" or "dropped" or "refused" &&
                    !(state == DeliveryState.Acked && prior.State == "delivered") ||
                state == DeliveryState.Dropped && (prior?.State is not ("enqueued" or "demoted") ||
                    prior.Header != header || !Matches(prior, body)) ||
                state is DeliveryState.Dropped or DeliveryState.Refused && (handoffs.ContainsKey(id) || handoffHistory.Contains(id)) ||
                state == DeliveryState.Handoff && (header.Seq is null || prior?.State is not ("enqueued" or "demoted") ||
                    prior.Header != header with { Seq = prior.Header.Seq } || !Matches(prior, body)) ||
                state == DeliveryState.Demoted && (prior?.State != "enqueued" || reason is null ||
                    prior.Header != header with { Priority = prior.Header.Priority } || !Matches(prior, body)) ||
                state is DeliveryState.Typed or DeliveryState.Delivered or DeliveryState.Acked or DeliveryState.Unconfirmed &&
                    !VerifyHandoff(session, header, body) ||
                state == DeliveryState.Acked && prior?.State != "delivered")
            {
                throw new InvalidOperationException("Delivery journal transition lacks durable evidence.");
            }
            var record = new DeliveryJournalRecord(session, header, state.ToString().ToLowerInvariant(),
                DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds()), "", injectorResult, boxClear, reason)
                { ReceiptDigest = dataSha256 is null ? prior?.ReceiptDigest : Receipt(header.Id, dataSha256) };
            record = record with { Hmac = Convert.ToBase64String(Mac(record, body)) };
            if (PossibleSend(record))
            { record = record with { ReplayHmac = Convert.ToBase64String(Mac(record, "typed-replay-identity-v1")) }; }
            if (state is DeliveryState.Delivered or DeliveryState.Dropped or DeliveryState.Refused)
            { record = record with { TerminalHmac = Convert.ToBase64String(TerminalMac(record)) }; }
            // Domain-separated metadata proof verifies UUIDs after the typed payload has been removed.
            record = record with { ScratchHmac = Convert.ToBase64String(Mac(record with { Hmac = "", TerminalHmac = null, ReplayHmac = null }, "", scratch: true)) };
            try { append(JsonSerializer.SerializeToUtf8Bytes(record, ProtocolJson.Options)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Uncertain = true;
                log($"delivery journal write failed ({e.GetType().Name}); no success acknowledgement");
                if (!handoffs.ContainsKey(id))
                {
                    DiagnoseFailed(record, state == DeliveryState.Refused ? refusedBy : null);
                    throw;
                }
                SetLatest(record with { State = "unconfirmed" });
                Diagnose(record with { State = "unconfirmed" }, Core.Diagnostics.DeliveryReasonCode.JournalUnavailable);
                return DeliveryState.Unconfirmed;
            }
            RememberTerminal(record);
            SetLatest(record);
            if (state == DeliveryState.Dropped) { droppedHistory.Add(id); }
            replayed.Remove(id);
            unverified.Remove(id);
            if (state == DeliveryState.Handoff)
            {
                handoffs[id] = record;
                var seq = header.Seq!;
                var key = (session, seq[0]);
                reserved[key] = Math.Max(reserved.GetValueOrDefault(key),
                    long.Parse(seq[1..], System.Globalization.CultureInfo.InvariantCulture));
            }
            Diagnose(record, lane: refusedBy);
            return state;
        }
    }

    public bool VerifyHandoff(string session, DeliveryHeader header, string body)
    {
        lock (gate)
        {
            return handoffs.TryGetValue((session, header.Id), out var record) &&
                record.Header == header && Matches(record, body);
        }
    }

    bool Matches(DeliveryJournalRecord record, string body, bool scratch = false)
    {
        // JSON can deliver a null MAC; that is unverifiable evidence, not an exception that drops the whole journal.
        if (record.Hmac is null)
        {
            log("delivery journal verification refused (missing MAC); no success acknowledgement");
            return false;
        }
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(record.Hmac),
                Mac(record with { Hmac = "", TerminalHmac = null, ScratchHmac = null, ReplayHmac = null }, body, scratch));
        }
        catch (EncoderFallbackException)
        {
            log("delivery journal verification refused (invalid UTF-16); no success acknowledgement");
            return false;
        }
        catch (FormatException)
        { log("delivery journal verification refused (invalid MAC); no success acknowledgement"); return false; }
    }

    string Receipt(string request, string dataSha256) =>
        Convert.ToBase64String(hmac.ComputeHash(StrictUtf8.GetBytes("receipt-digest-v1\0" + request + "\0" + dataSha256)));

    // #8018: whether this request's authentic record (typed, or its mailbox row) was admitted for exactly this signed text.
    internal bool Proves(Guid request, string dataSha256)
    {
        lock (gate)
        {
            var id = request.ToString("D");
            return (Find(request) ?? (mailbox.TryGetValue(id, out var e) ? e.Accepted : null)) is { } r && Proves(r, dataSha256);
        }
    }

    // Holds the gate as every use of the one HMAC must (#8780 Q16): a caller under its own lock (the scheduler's) still shares it.
    internal bool Proves(DeliveryJournalRecord record, string dataSha256)
    {
        lock (gate)
        {
            return record.ReceiptDigest is { } held && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(held), Encoding.ASCII.GetBytes(Receipt(record.Header.Id, dataSha256)));
        }
    }

    byte[] Mac(DeliveryJournalRecord record, string body, bool scratch = false) =>
        hmac.ComputeHash(StrictUtf8.GetBytes((scratch ? ScratchDomain + "\0" : "") +
            JsonSerializer.Serialize(record, ProtocolJson.Options) + "\n" + body));

    static void Append(string file, byte[] bytes)
    {
        using var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') { throw new InvalidDataException("Delivery journal has an incomplete record; no acknowledgement."); }
        }
        stream.Write(bytes);
        stream.WriteByte((byte)'\n');
        stream.Flush(true);
    }

    static byte[] HostKey(string diagnosticsFile)
    {
        if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("Delivery journal host keys require DPAPI."); }
        var folder = Delivery.Staging.PrivateFolder.Ensure(Path.GetDirectoryName(Path.GetFullPath(diagnosticsFile))!,
            "the delivery journal folder", "no delivery journal is opened");
        var file = Path.Combine(folder, "delivery.key");
        using var lease = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(file))
        {
            var existing = ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser);
            if (existing.Length == 32) { return existing; }
            CryptographicOperations.ZeroMemory(existing);
            throw new InvalidDataException("The delivery journal key is damaged; it is not replaced.");
        }
        if (File.Exists(JournalFile(diagnosticsFile)) && new FileInfo(JournalFile(diagnosticsFile)).Length > 0)
        { throw new InvalidDataException("Delivery journal refused: reason=missingKey; existing evidence is not replaced."); }
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var stream = Delivery.Staging.PrivateFolder.CreateNew(file);
            stream.Write(ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
            stream.Flush(true);
            return key;
        }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
    }

    public void Dispose() { lock (gate) { hmac.Dispose(); } }
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Relay;

// The session facts the relay carries for an account's own devices (docs/protocol/roster.md,
// "Session registry", design docs/design/fleet-session-registry.md). A host publishes one
// snapshot of its sessions; the relay keeps the newest per machine in memory only and hands it
// to the same account's devices. Nothing here reaches the stored roster, a log or a metric.
//
// The allow-list is the point. Session names and coarse states are new relay-visible metadata, so
// a record is refused outright when it holds any member not listed here, rather than trimmed:
// a host that sends a prompt, question, path or token is broken and should hear about it.
public static class RosterFields
{
    public const int MaxRecordBytes = RegistryStreamProtocol.MaxRecordBytes;
    public const int MaxFrameBytes = RegistryStreamProtocol.MaxFrameBytes;
    public static object Advertised => new { maxRecordBytes = MaxRecordBytes, maxFrameBytes = MaxFrameBytes, stale = true };
    // The largest registry frame this reader takes; one that does not say keeps the legacy frame bound.
    public static int ReaderFrameMax(JsonElement hello) =>
        RegistryStreamProtocol.ReadCap(hello, "maxFrameBytes", AgentBridge.Transport.Wire.MaxFrame, MaxFrameBytes);
    public static bool ReaderHandlesStale(JsonElement hello) => ReaderFlag(hello, "stale");
    // A reader that assembles page sets (#6394) is sent one frame per page instead of update-needed.
    public static bool ReaderHandlesPages(JsonElement hello) => ReaderFlag(hello, "pages");
    static bool ReaderFlag(JsonElement hello, string flag) => hello.ValueKind == JsonValueKind.Object
        && hello.EnumerateObject().Count(p => p.NameEquals("registry")) == 1
        && hello.TryGetProperty("registry", out var caps) && caps.ValueKind == JsonValueKind.Object
        && caps.EnumerateObject().Count(p => p.NameEquals(flag)) == 1
        && caps.TryGetProperty(flag, out var value) && value.ValueKind == JsonValueKind.True;
    // Envelope room around a record in a registry or registry-changed frame: ids, a 64-character
    // device name and the watermark.
    public const int FrameReserve = 1024;
    // A memory bound on one machine's page set (32 x 96 KiB), not a row ceiling: rows per page are bounded only by bytes.
    public const int MaxPages = 32;
    // The same memory bound charged by bytes as pages arrive, so a shard set's page count is never a fixed ceiling.
    public const long MaxMachineBytes = (long)MaxPages * MaxRecordBytes;
    public const int MaxNameLength = 64;
    // A host that has not published for this long is shown offline, whatever its socket says:
    // a half-open socket is the case this covers.
    public static readonly TimeSpan HeartbeatWindow = TimeSpan.FromSeconds(60);

    static readonly HashSet<string> RecordMembers = ["v", "machine", "epoch", "seq", "at", "truncated", "total", "sessions", "sig", "launch", "health", "page", "pages", "view", "groups", "manifest", "shards"];
    static readonly HashSet<string> SessionMembers = ["id", "node", "name", "state", "since", "sessionId", "sessionRole", "displayRole", "claim", "metadata", "fieldObservedAt", "model", "contextUse", .. SessionEvidence.Members, .. RosterScreenProof.Members, .. RosterSessionHealth.Members];

    // Null when the record is acceptable, else the reason; epoch, seq and at come back for ordering.
    public static string? Check(JsonElement record, string machine, out string epoch, out long seq, out DateTimeOffset at)
    {
        epoch = "";
        seq = 0;
        at = default;
        if (record.ValueKind != JsonValueKind.Object) { return "bad-record"; }
        var seen = new HashSet<string>();
        foreach (var p in record.EnumerateObject())
        {
            if (!RecordMembers.Contains(p.Name) || !seen.Add(p.Name)) { return "bad-record"; }
        }
        var shard = seen.Contains("view");
        if (!seen.IsSupersetOf(["v", "machine", "epoch", "seq", "at", "truncated"])
            || !shard && (!seen.Contains("sessions") || seen.Overlaps(["groups", "manifest", "shards"]))) { return "bad-record"; }
        if (!Int(record.GetProperty("v"), out var v) || v != 1) { return "bad-record"; }
        // A host speaks only for itself.
        if (!Is(record.GetProperty("machine"), JsonValueKind.String) || record.GetProperty("machine").GetString() != machine) { return "bad-record"; }
        if (!Is(record.GetProperty("epoch"), JsonValueKind.String) || record.GetProperty("epoch").GetString() is not { } e || !IsHex16(e)) { return "bad-record"; }
        epoch = e;
        if (!Is(record.GetProperty("seq"), JsonValueKind.Number) || !record.GetProperty("seq").TryGetInt64(out seq) || seq < 1) { return "bad-record"; }
        if (!TryTime(record.GetProperty("at"), out at)) { return "bad-record"; }
        if (seen.Contains("launch") && !FleetLaunchOffers.Valid(record.GetProperty("launch"))) { return "bad-record"; }
        if (seen.Contains("health") && MachineHealth.Read(record.GetProperty("health")) is null) { return "bad-record"; }
        var truncated = record.GetProperty("truncated");
        if (truncated.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { return "bad-record"; }
        if (seen.Contains("sig") && (!Is(record.GetProperty("sig"), JsonValueKind.String) || record.GetProperty("sig").GetString() is not { Length: > 0 and <= 256 } sig || !sig.All(IsBase64Url))) { return "bad-record"; }
        // Page and set size sit inside the signed record, so a reader can prove which revision's set a page belongs to.
        if (seen.Contains("page") != seen.Contains("pages")) { return "bad-record"; }
        if (seen.Contains("pages") && (!Int(record.GetProperty("page"), out var page) || !Int(record.GetProperty("pages"), out var pages)
            || page < 0 || page >= pages)) { return "bad-record"; }
        if (!shard && PageOf(record).Pages > MaxPages) { return "too-large"; }
        if (shard) { return RosterShardEnvelope.Check(record); }
        var sessions = record.GetProperty("sessions");
        if (sessions.ValueKind != JsonValueKind.Array) { return "bad-record"; }
        if (seen.Contains("total") && (!truncated.GetBoolean() || !Int(record.GetProperty("total"), out var total) || total <= sessions.GetArrayLength())) { return "bad-record"; }
        foreach (var s in sessions.EnumerateArray())
        {
            if (!SessionOk(s)) { return "bad-record"; }
        }
        return null;
    }

    static bool SessionOk(JsonElement s)
    {
        if (s.ValueKind != JsonValueKind.Object) { return false; }
        var seen = new HashSet<string>();
        foreach (var p in s.EnumerateObject())
        {
            if (!SessionMembers.Contains(p.Name) || !seen.Add(p.Name)) { return false; }
            // The metadata budget reserves the canonical key width, not an escaped spelling.
            if (p.NameEquals("metadata") && !p.ToString().StartsWith("\"metadata\"", StringComparison.Ordinal)) { return false; }
        }
        if (!seen.IsSupersetOf(["id", "node", "state", "since"])) { return false; }
        if (!Is(s.GetProperty("id"), JsonValueKind.String) || !IsHex16(s.GetProperty("id").GetString()!)) { return false; }
        if (!Is(s.GetProperty("node"), JsonValueKind.String) || s.GetProperty("node").GetString() is not { } node
            || !node.StartsWith("agent_bridge_", StringComparison.Ordinal) || !IsHex16(node["agent_bridge_".Length..])) { return false; }
        if (seen.Contains("sessionId") && (s.GetProperty("sessionId").ValueKind != JsonValueKind.String
            || !FleetSessionId.IsCanonical(s.GetProperty("sessionId").GetString()))) { return false; }
        if (seen.Contains("sessionRole") && (s.GetProperty("sessionRole").ValueKind != JsonValueKind.String
            || SessionRoles.Known(s.GetProperty("sessionRole").GetString()) is null)) { return false; }
        if (seen.Contains("displayRole") && (s.GetProperty("displayRole").ValueKind != JsonValueKind.String
            || DisplayRoles.Known(s.GetProperty("displayRole").GetString()) is null)) { return false; }
        if (!Is(s.GetProperty("state"), JsonValueKind.String) || !RegistrySessionStates.IsKnown(s.GetProperty("state").GetString())) { return false; }
        if (!TryTime(s.GetProperty("since"), out _)) { return false; }
        try
        {
            if (!RosterModelContext.Valid(s)) { return false; }
            _ = RosterSessionHealth.Read(s);
            _ = SessionEvidence.Read(s);
            _ = RosterFieldObservedAt.Read(s);
            _ = RosterScreenProof.Read(s);
            if (seen.Contains("metadata")) { _ = RosterRoleMetadata.Read(s.GetProperty("metadata")); }
            // Inside the guard: GetString throws on a lone surrogate, which must refuse the record, not drop the socket.
            if (s.TryGetProperty("claim", out var claim) && (claim.ValueKind != JsonValueKind.String
                || !LaunchClaims.Valid(claim.GetString()))) { return false; }
        }
        catch (InvalidDataException) { return false; }
        catch (InvalidOperationException) { return false; }
        // Printable ASCII only: a name is display text from an untrusted source.
        return !seen.Contains("name") || (Is(s.GetProperty("name"), JsonValueKind.String)
            && s.GetProperty("name").GetString() is { Length: > 0 and <= MaxNameLength } name && name.All(c => c is >= ' ' and <= '~'));
    }

    // A record without page members is a whole one-page set, as every record was before page sets.
    public static (int Page, int Pages) PageOf(JsonElement record) =>
        record.TryGetProperty("pages", out var pages) ? (record.GetProperty("page").GetInt32(), pages.GetInt32()) : (0, 1);

    static bool Int(JsonElement e, out int n) { n = 0; return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out n); }
    static bool Is(JsonElement e, JsonValueKind kind) => e.ValueKind == kind;
    static bool IsHex16(string s) => s.Length == 16 && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    static bool IsBase64Url(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    static bool TryTime(JsonElement e, out DateTimeOffset t)
    {
        t = default;
        return e.ValueKind == JsonValueKind.String && e.GetString() is { Length: <= 40 } s
            && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t);
    }
}

// The newest accepted record per machine, in memory. Gone when the host's socket is, and rebuilt
// from its next snapshot. RegistrySnapshot keeps a copy in the store; a restarted relay rehydrates
// it as stale rows, shown at once and gone within a minute unless the host puts again (#6420).
public sealed class SessionRegistry(TimeProvider time)
{
    sealed record Held(string Epoch, long Seq, DateTimeOffset At, DateTimeOffset ReceivedAt, string[] Pages, bool Truncated, bool Announced = false, bool Erased = false, bool Stale = false, RosterShardFence? Fence = null);
    // A page set still arriving: never read, and abandoned for any newer revision. Pages are kept as they arrive and
    // charged by bytes, never allocated by the advertised (untrusted) count.
    sealed record Staged(string Epoch, long Seq, DateTimeOffset At, DateTimeOffset ReceivedAt, int Count, SortedDictionary<int, string> Pages, bool Truncated, bool Erased = false, RosterShardFence? Fence = null, long Bytes = 0);
    static string ExpiredJson(Held h) => h.Truncated ? """{"truncated":true}""" : """{"truncated":false}""";
    readonly ConcurrentDictionary<(string Account, string Machine), Held> held = new();
    readonly Dictionary<(string Account, string Machine), Staged> staged = new();
    long version;

    // Bumped by every change a snapshot would show.
    public long Version => Interlocked.Read(ref version);

    void EraseExpiredStaging((string Account, string Machine) key, DateTimeOffset now)
    {
        if (staged.TryGetValue(key, out var s) && !s.Erased && now - s.ReceivedAt > RosterFields.HeartbeatWindow)
        {
            staged[key] = s with { Pages = new(), Bytes = 0, Erased = true };
        }
    }

    void EraseExpiredStaging(DateTimeOffset now, string? account = null)
    {
        lock (staged)
        {
            foreach (var key in staged.Keys.Where(k => account is null || k.Account == account).ToArray()) { EraseExpiredStaging(key, now); }
        }
    }

    // Within an epoch a record must rise; a new epoch (a restarted host) must be later.
    static bool Newer(string epoch, long seq, DateTimeOffset at, string oldEpoch, long oldSeq, DateTimeOffset oldAt) =>
        epoch == oldEpoch ? seq > oldSeq : at > oldAt;

    static bool Replays(RosterShardFence? next, RosterShardFence? old, bool equal = true) => old is not null
        && (next is null || next.Scope == old.Scope && next.Generation == old.Generation
            && (next.Revision < old.Revision || equal && next.Revision == old.Revision));

    public string? Put(string account, string machine, JsonElement record) => Put(account, machine, record, out _);

    // Null when kept, else why not: too-large, bad-record, stale (not newer than what is held or arriving),
    // conflict (a page that disagrees with its revision's set) or backpressure (the arriving set would pass the
    // machine's byte cap). Committed is how many pages this put made
    // visible: 0 while a set is still arriving, so a reader never sees part of a set or two revisions mixed.
    public string? Put(string account, string machine, JsonElement record, out int committed)
    {
        committed = 0;
        var json = record.GetRawText();
        if (Encoding.UTF8.GetByteCount(json) > RosterFields.MaxRecordBytes) { return "too-large"; }
        if (RosterFields.Check(record, machine, out var epoch, out var seq, out var at) is { } why) { return why; }
        var (page, pages) = RosterFields.PageOf(record);
        var truncated = record.GetProperty("truncated").GetBoolean();
        var fence = RosterShardEnvelope.Fence(record);
        var key = (account, machine);
        // Staging and commit share one short lock, so a page cannot join a set that a newer revision replaced.
        lock (staged)
        {
            var now = time.GetUtcNow();
            EraseExpiredStaging(key, now);
            if (held.TryGetValue(key, out var old) && !old.Stale && !Newer(epoch, seq, at, old.Epoch, old.Seq, old.At)) { return "stale"; }
            if (old is not null && Replays(fence, old.Fence, equal: !old.Stale)) { return "stale"; }
            string[] set = [json];
            // A whole record cannot share a revision with a set still arriving.
            if (staged.TryGetValue(key, out var arriving))
            {
                if (pages == 1 && arriving.Epoch == epoch && arriving.Seq == seq) { return "conflict"; }
                if (!Newer(epoch, seq, at, arriving.Epoch, arriving.Seq, arriving.At)
                    && (arriving.Erased || arriving.Epoch != epoch || arriving.Seq != seq)) { return "stale"; }
                if ((arriving.Epoch != epoch || arriving.Seq != seq) && Replays(fence, arriving.Fence)) { return "stale"; }
            }
            if (pages > 1)
            {
                var s = arriving is null || Newer(epoch, seq, at, arriving.Epoch, arriving.Seq, arriving.At)
                    ? new Staged(epoch, seq, at, now, pages, new(), false, Fence: fence) : arriving;
                if (s.At != at || s.Count != pages || s.Fence != fence || s.Pages.TryGetValue(page, out var prior) && prior != json) { return "conflict"; }
                var size = Encoding.UTF8.GetByteCount(json);
                // Backpressure, not drop-to-fit: the pages already arrived stay, nothing is trimmed, and the host
                // must publish a smaller revision. The committed set stays visible meanwhile.
                if (prior is null && s.Bytes + size > RosterFields.MaxMachineBytes) { return "backpressure"; }
                if (prior is null) { s.Pages[page] = json; s = s with { Bytes = s.Bytes + size }; }
                staged[key] = s = s with { Truncated = s.Truncated || truncated };
                if (s.Pages.Count < s.Count) { return null; }
                (set, truncated) = ([.. s.Pages.Values], s.Truncated);
            }
            // An arriving set at or below the committed revision can never become visible.
            if (staged.TryGetValue(key, out var pending) && !Newer(pending.Epoch, pending.Seq, pending.At, epoch, seq, at)) { staged.Remove(key); }
            // A newer put replaces a concurrently expired or announced entry and rearms it.
            held[key] = new Held(epoch, seq, at, time.GetUtcNow(), set, truncated, Fence: fence);
            Interlocked.Increment(ref version);
            committed = set.Length;
            return null;
        }
    }

    // Keep the last host-confirmed checkpoint even before this relay's host reconnects.
    // Its receipt time survives writes and restarts, so recovery cannot renew its quiet minute.
    public List<(string Account, string Machine, string Json, DateTimeOffset ReceivedAt)> Snapshot()
    {
        var now = time.GetUtcNow();
        return [.. held.Where(h => !h.Value.Erased && now - h.Value.ReceivedAt <= RosterFields.HeartbeatWindow)
            .SelectMany(h => h.Value.Pages.Select(json => (h.Key.Account, h.Key.Machine, json, h.Value.ReceivedAt)))];
    }

    // Adds stored rows as stale, never over one already put. Rows that fail the put checks are skipped.
    public int Rehydrate(IEnumerable<(string Account, string Machine, string Json)> rows)
        => Rehydrate(rows.Select(r => (r.Account, r.Machine, r.Json, (DateTimeOffset?)null)));

    public int Rehydrate(IEnumerable<(string Account, string Machine, string Json, DateTimeOffset? ReceivedAt)> rows)
    {
        var added = 0;
        var now = time.GetUtcNow();
        foreach (var group in rows.GroupBy(r => (r.Account, r.Machine)))
        {
            var seen = group.First().ReceivedAt ?? now;
            if (seen > now || now - seen > RosterFields.HeartbeatWindow || group.Any(r => (r.ReceivedAt ?? now) != seen)) { continue; }
            var recovered = new SessionRegistry(time);
            try
            {
                foreach (var row in group)
                {
                    using var doc = JsonDocument.Parse(row.Json);
                    if (recovered.Put(row.Account, row.Machine, doc.RootElement) is not null) { break; }
                }
                if (recovered.staged.Count == 0 && recovered.held.TryGetValue(group.Key, out var next)
                    && next.Pages.Length == group.Count() && held.TryAdd(group.Key, next with { Stale = true, ReceivedAt = seen })) { added++; }
            }
            catch (JsonException) { }
        }
        return added;
    }

    public bool IsStale(string account, string machine) => held.TryGetValue((account, machine), out var h) && h.Stale;

    // True when subscribers still think the machine is online: one already announced offline (a quiet
    // minute) is not announced again.
    public bool Drop(string account, string machine)
    {
        lock (staged) { staged.Remove((account, machine)); }
        if (!held.TryRemove((account, machine), out var old)) { return false; }
        Interlocked.Increment(ref version);
        return !old.Announced;
    }

    // Machines whose record has gone a minute without a new snapshot and was not yet announced.
    // The caller marks each under its own account's gate, where a newer put wins.
    public List<(string Account, string Machine)> Expired()
    {
        var now = time.GetUtcNow();
        EraseExpiredStaging(now);
        return [.. held.Where(h => !h.Value.Announced && (h.Value.Erased || now - h.Value.ReceivedAt > RosterFields.HeartbeatWindow)).Select(h => h.Key)];
    }

    // True once, when the entry is still the quiet one and is now marked announced. A later put replaces it and rearms.
    public bool MarkExpired(string account, string machine)
    {
        var key = (account, machine);
        lock (staged) { EraseExpiredStaging(key, time.GetUtcNow()); }
        if (!(held.TryGetValue(key, out var h) && !h.Announced && (h.Erased || time.GetUtcNow() - h.ReceivedAt > RosterFields.HeartbeatWindow)
            && held.TryUpdate(key, h with { Announced = true, Erased = true, Pages = [ExpiredJson(h)] }, h))) { return false; }
        Interlocked.Increment(ref version);
        return true;
    }
    // The account's held machines. Fresh is false once a host has gone a minute without a new
    // snapshot: its sessions are then withheld and it reads as offline, whatever its socket says.
    public List<(string Machine, string Json, DateTimeOffset LastSeen, bool Fresh)> Read(string account)
    {
        var now = time.GetUtcNow();
        EraseExpiredStaging(now, account);
        return [.. held.Where(h => h.Key.Account == account)
            .SelectMany(h =>
            {
                var fresh = !h.Value.Erased && now - h.Value.ReceivedAt <= RosterFields.HeartbeatWindow;
                // Keep only completeness and ordering metadata after expiry, never session payloads.
                var pages = fresh ? h.Value.Pages : [ExpiredJson(h.Value)];
                if (!fresh && !h.Value.Erased) { held.TryUpdate(h.Key, h.Value with { Pages = pages, Erased = true }, h.Value); }
                // A committed set reads as one entry per page, all of one revision.
                return pages.Select(json => (h.Key.Machine, json, h.Value.ReceivedAt, fresh));
            })];
    }
}

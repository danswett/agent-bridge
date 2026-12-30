using System.Collections.Concurrent;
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
    // Cut 4 (#6128): a reader that also takes shard-carrier pages is sent them, one frame per page, instead of update-needed.
    public static bool ReaderHandlesShards(JsonElement hello) => ReaderFlag(hello, "pages") && ReaderFlag(hello, "shards");
    // #8996: the metadata groups a reader takes whole, from hello.registry.metadata. Anything malformed means none; unknown names are ignored.
    public const int MaxReaderMetadataGroups = 16;
    public static IReadOnlySet<string> ReaderMetadataGroups(JsonElement hello)
    {
        var none = new HashSet<string>(StringComparer.Ordinal);
        if (hello.ValueKind != JsonValueKind.Object || hello.EnumerateObject().Count(p => p.NameEquals("registry")) != 1
            || !hello.TryGetProperty("registry", out var caps) || caps.ValueKind != JsonValueKind.Object
            || caps.EnumerateObject().Count(p => p.NameEquals("metadata")) != 1
            || !caps.TryGetProperty("metadata", out var list) || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() > MaxReaderMetadataGroups) { return none; }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in list.EnumerateArray())
        {
            if (name.ValueKind != JsonValueKind.String || !names.Add(name.GetString()!)) { return none; }
        }
        names.IntersectWith(RosterMetadataSignature.Groups);
        return names;
    }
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
    public const int MaxNameLength = RosterFieldCatalog.MaxNameLength;
    // A host that has not published for this long is shown offline, whatever its socket says:
    // a half-open socket is the case this covers.
    public static readonly TimeSpan HeartbeatWindow = TimeSpan.FromSeconds(60);

    static readonly HashSet<string> RecordMembers = ["v", "machine", "epoch", "seq", "at", "truncated", "total", "sessions", "sig", "launch", "health", "page", "pages", "view", "groups", "manifest", "shards", RosterMachineMetadata.Member, RosterMetadataSignature.Member];
    // Every session member is a field catalog entry (RosterFieldCatalog); a new field is one entry there.
    internal static readonly HashSet<string> SessionMembers = [.. RosterFieldCatalog.Fields.Select(f => f.Name)];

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
            // The machine metadata budget reserves the canonical key width, not an escaped spelling.
            if (p.NameEquals(RosterMachineMetadata.Member) && (!RosterMachineMetadata.Advertised || !p.ToString().StartsWith($"\"{RosterMachineMetadata.Member}\"", StringComparison.Ordinal))) { return "bad-record"; }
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
        if (seen.Contains(RosterMachineMetadata.Member) && !MachineMetadataOk(record.GetProperty(RosterMachineMetadata.Member))) { return "bad-record"; }
        var truncated = record.GetProperty("truncated");
        if (truncated.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { return "bad-record"; }
        if (seen.Contains("sig") && !SignatureOk(record.GetProperty("sig"))) { return "bad-record"; }
        // #8996: signed metadata carries `msig` over the whole record and `sig` over its base; unsigned metadata carries neither.
        if (seen.Contains("sig") && (seen.Contains(RosterMetadataSignature.Member) != RosterMetadataSignature.Carries(record))
            || seen.Contains(RosterMetadataSignature.Member) && (!seen.Contains("sig") || !SignatureOk(record.GetProperty(RosterMetadataSignature.Member)))) { return "bad-record"; }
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

    static bool SignatureOk(JsonElement sig) =>
        Is(sig, JsonValueKind.String) && sig.GetString() is { Length: > 0 and <= 256 } s && s.All(IsBase64Url);

    static bool MachineMetadataOk(JsonElement m)
    {
        try { RosterMachineMetadata.Read(m); return true; }
        catch (InvalidDataException) { return false; }
        catch (InvalidOperationException) { return false; }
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
        var checks = RosterFieldCatalog.Checks;
        for (var i = 0; i < checks.Count; i++) { if (!checks[i](s)) { return false; } }
        return true;
    }

    // A record without page members is a whole one-page set, as every record was before page sets.
    public static (int Page, int Pages) PageOf(JsonElement record) =>
        record.TryGetProperty("pages", out var pages) ? (record.GetProperty("page").GetInt32(), pages.GetInt32()) : (0, 1);

    static bool Int(JsonElement e, out int n) { n = 0; return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out n); }
    static bool Is(JsonElement e, JsonValueKind kind) => e.ValueKind == kind;
    static bool IsHex16(string s) => RosterFieldCatalog.Hex16(s);
    static bool IsBase64Url(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    static bool TryTime(JsonElement e, out DateTimeOffset t) => RosterFieldCatalog.Time(e, out t);
}

// The newest accepted record per machine, in memory. Gone when the host's socket is, and rebuilt
// from its next snapshot. RegistrySnapshot keeps a copy in the store; a restarted relay rehydrates
// it as stale rows, shown at once and gone within a minute unless the host puts again (#6420).
public sealed class SessionRegistry(TimeProvider time)
{
    sealed record Held(string Epoch, long Seq, DateTimeOffset At, DateTimeOffset ReceivedAt, string[] Pages, bool Truncated, bool Announced = false, bool Erased = false, bool Stale = false, RosterShardFence? Fence = null, string? Legacy = null);
    // A page set still arriving: never read, and abandoned for any newer revision. Pages are kept as they arrive and
    // charged by bytes, never allocated by the advertised (untrusted) count.
    sealed record Staged(string Epoch, long Seq, DateTimeOffset At, DateTimeOffset ReceivedAt, int Count, SortedDictionary<int, string> Pages, bool Truncated, bool Erased = false, RosterShardFence? Fence = null, long Bytes = 0, string? Legacy = null);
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
            staged[key] = s with { Pages = new(), Bytes = 0, Erased = true, Legacy = null };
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
            held.TryGetValue(key, out var old);
            staged.TryGetValue(key, out var arriving);
            // Shard companion (registryShardsV1): the host puts a shard revision's signed legacy companion first. Where no shard
            // view is held it committed as an ordinary record, and its shard set at the same revision replaces it and keeps it.
            var pairsHeld = fence is not null && old is { Fence: null, Stale: false, Erased: false, Pages: [var whole] } && old.Epoch == epoch && old.Seq == seq
                && old.At == at && old.Truncated && now - old.ReceivedAt <= RosterFields.HeartbeatWindow && Companion(whole);
            var legacy = pairsHeld ? old!.Pages[0] : null;
            if (old is not null && !old.Stale && !Newer(epoch, seq, at, old.Epoch, old.Seq, old.At) && !pairsHeld) { return "stale"; }
            // Where a shard view is held or arriving, a companion is staged for its set and never shown alone, so a legacy
            // record still cannot replace a shard view. It keeps the watermark of any set it displaces, so a lower view
            // revision cannot commit through it.
            if ((old?.Fence ?? arriving?.Fence) is not null && fence is null && pages == 1 && truncated && Companion(json))
            {
                if (arriving is not null && !Newer(epoch, seq, at, arriving.Epoch, arriving.Seq, arriving.At)) { return "stale"; }
                staged[key] = new Staged(epoch, seq, at, now, 0, new(), true, Fence: arriving?.Fence, Legacy: json);
                return null;
            }
            if (old is not null && Replays(fence, old.Fence, equal: !old.Stale)) { return "stale"; }
            // A staged companion of this revision pairs with its shard set.
            var companionOnly = arriving is { Count: 0, Erased: false } && arriving.Epoch == epoch && arriving.Seq == seq && arriving.At == at;
            if (fence is not null && companionOnly)
            {
                if (Replays(fence, arriving!.Fence)) { return "stale"; }
                (legacy, arriving) = (arriving.Legacy, null);
            }
            string[] set = [json];
            // A whole record cannot share a revision with a set still arriving, except as its one legacy companion.
            if (arriving is not null)
            {
                if (pages == 1 && fence is null && arriving.Epoch == epoch && arriving.Seq == seq)
                {
                    // Dual view (#6394): the host-signed legacy record of the arriving set's revision, kept beside the set and
                    // committed with it. It must be truncated and fit the legacy record cap; shard views never pair.
                    if (arriving.Erased) { return "stale"; }
                    if (arriving.At != at || !truncated || arriving.Fence is not null || record.TryGetProperty("view", out _)
                        || Encoding.UTF8.GetByteCount(json) > RegistryStreamProtocol.LegacyMaxRecordBytes
                        || arriving.Legacy is { } paired && paired != json) { return "conflict"; }
                    staged[key] = arriving with { Legacy = json };
                    return null;
                }
                if (!Newer(epoch, seq, at, arriving.Epoch, arriving.Seq, arriving.At)
                    && (arriving.Erased || arriving.Epoch != epoch || arriving.Seq != seq)) { return "stale"; }
                if ((arriving.Epoch != epoch || arriving.Seq != seq) && Replays(fence, arriving.Fence)) { return "stale"; }
            }
            if (pages > 1)
            {
                var s = arriving is null || Newer(epoch, seq, at, arriving.Epoch, arriving.Seq, arriving.At)
                    ? new Staged(epoch, seq, at, now, pages, new(), false, Fence: fence, Legacy: legacy) : arriving;
                if (s.At != at || s.Count != pages || s.Fence != fence || s.Pages.TryGetValue(page, out var prior) && prior != json) { return "conflict"; }
                var size = Encoding.UTF8.GetByteCount(json);
                // Backpressure, not drop-to-fit: the pages already arrived stay, nothing is trimmed, and the host
                // must publish a smaller revision. The committed set stays visible meanwhile.
                if (prior is null && s.Bytes + size > RosterFields.MaxMachineBytes) { return "backpressure"; }
                if (prior is null) { s.Pages[page] = json; s = s with { Bytes = s.Bytes + size }; }
                staged[key] = s = s with { Truncated = s.Truncated || truncated };
                if (s.Pages.Count < s.Count) { return null; }
                (set, truncated, legacy) = ([.. s.Pages.Values], s.Truncated, s.Legacy);
            }
            // A shard set commits only whole: full part and group coverage, or nothing and the host republishes (cut 4).
            if (fence is not null && RosterShardEnvelope.Coverage([.. set.Select(p => JsonDocument.Parse(p).RootElement)]) is { } incomplete)
            {
                staged.Remove(key);
                return incomplete;
            }
            // An arriving set at or below the committed revision can never become visible.
            if (staged.TryGetValue(key, out var pending) && !Newer(pending.Epoch, pending.Seq, pending.At, epoch, seq, at)) { staged.Remove(key); }
            // A newer put replaces a concurrently expired or announced entry and rearms it.
            held[key] = new Held(epoch, seq, at, time.GetUtcNow(), set, truncated, Fence: fence, Legacy: legacy);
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

    // Whether the machine's fresh, host-confirmed record carries the session (roleSeatsV1: a host acts only for its own
    // sessions). A legacy row names it as sessionId; a shard view as the group session-<SHA-256 of the session ID>. A session a
    // truncated legacy record leaves out reads as not hosted, so a claim for it is refused rather than guessed.
    public bool HostsSession(string account, string machine, string sessionId)
    {
        if (!held.TryGetValue((account, machine), out var h) || h.Erased || h.Stale || time.GetUtcNow() - h.ReceivedAt > RosterFields.HeartbeatWindow) { return false; }
        var group = "session-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)));
        foreach (var page in h.Pages)
        {
            using var doc = JsonDocument.Parse(page);
            var r = doc.RootElement;
            if (r.TryGetProperty("sessions", out var rows) && rows.ValueKind == JsonValueKind.Array && rows.EnumerateArray().Any(s =>
                s.ValueKind == JsonValueKind.Object && s.TryGetProperty("sessionId", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == sessionId)) { return true; }
            if (r.TryGetProperty("manifest", out var manifest) && manifest.ValueKind == JsonValueKind.Array && manifest.EnumerateArray().Any(d =>
                d.ValueKind == JsonValueKind.Object && d.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.String && g.GetString() == group)) { return true; }
        }
        return false;
    }

    // Whether the machine's held record is a shard view, which only a shard-aware reader can take.
    public bool IsShardView(string account, string machine) => held.TryGetValue((account, machine), out var h) && h.Fence is not null;

    // A legacy companion: a whole, signed, truncated record within the legacy record cap, never itself a view or a page.
    static bool Companion(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > RegistryStreamProtocol.LegacyMaxRecordBytes) { return false; }
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        // An expiry placeholder ({"truncated":...}) is never a companion: a companion is a signed record with its rows.
        return !r.TryGetProperty("view", out _) && !r.TryGetProperty("pages", out _) && r.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True
            && r.TryGetProperty("sig", out _) && r.TryGetProperty("sessions", out _);
    }

    // The host-signed legacy companion of a machine's committed page set, while that set is fresh (#6394).
    public string? Legacy(string account, string machine) => held.TryGetValue((account, machine), out var h) && !h.Erased && !h.Stale
        && time.GetUtcNow() - h.ReceivedAt <= RosterFields.HeartbeatWindow ? h.Legacy : null;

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
            && held.TryUpdate(key, h with { Announced = true, Erased = true, Pages = [ExpiredJson(h)], Legacy = null }, h))) { return false; }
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
                if (!fresh && !h.Value.Erased) { held.TryUpdate(h.Key, h.Value with { Pages = pages, Erased = true, Legacy = null }, h.Value); }
                // A committed set reads as one entry per page, all of one revision.
                return pages.Select(json => (h.Key.Machine, json, h.Value.ReceivedAt, fresh));
            })];
    }
}

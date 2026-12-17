using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Reaping;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Stop evidence that outlives retention (Eng audit-cost slice C, conditions 3 and 4). Retention and `audit archive` retire whole
// agents days, and with them the session.stop rows the reaper needs so it never ends a session a person is stopping. Before a
// day is retired its stop rows are carried into stops.index, keyed by request id, or the index is marked unusable when the day
// held a row the reaper cannot trust. The index is MACed with the device key and bound to the root, root hash and gate floor that
// the retirement commits, so it vouches for exactly the history no longer in the live files. It is written before the head
// moves: after a crash in between it is bound to the next root, and the retirement that follows carries it forward (it only
// ever holds more sessions, never fewer).
public sealed partial class AgentAuditLog
{
    internal const string StopIndexName = "stops.index";
    internal sealed record StopEntry(string Request, string Target);
    internal sealed record StopIndex(int V, string From, string FromSha256, long FromRetainedThrough, string Root, string RootSha256,
        long RetainedThrough, bool Unusable, StopEntry[] Stops, string Mac);

    static string StopIndexFile(string folder) => Path.Combine(folder, StopIndexName);

    static string StopIndexMac(P256KeyPair key, StopIndex index) => Convert.ToHexString(DeviceMacFile.Mac(
        JsonSerializer.SerializeToUtf8Bytes(index with { Mac = "" }, Json), key, "agent-bridge audit stop index v1"u8));

    static StopIndex? ReadStopIndex(string folder, P256KeyPair key)
    {
        try
        {
            return JsonSerializer.Deserialize<StopIndex>(ReadAllText(StopIndexFile(folder)), Json) is
                { V: 1, From: not null, FromSha256: not null, Root: not null, RootSha256: not null, Stops: not null, Mac.Length: 64 } index
                && index.Stops.All(s => s is { Request: not null, Target: not null })
                && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(StopIndexMac(key, index)), Encoding.ASCII.GetBytes(index.Mac))
                ? index : null;
        }
        catch (Exception e) when (e is FileNotFoundException or JsonException) { return null; }
    }

    // The retired stop evidence that vouches for the agents stream's current root and gate floor; null when none does. A reader
    // calls this within its snapshot, so the index and the head are one state.
    internal static StopIndex? RetiredStops(string folder, P256KeyPair key) =>
        ReadHead(folder, false) is { } head && ReadStopIndex(folder, key) is { Unusable: false } index && Bound(index, head) ? index : null;

    // Eng's C3: whether retention retired stop request `id`. Membership needs only an authentic index, not its binding: a listed
    // request was a stop row in a retired day whatever later retirements did. An index that cannot be read or verified answers
    // false, so a person's or HA's stop still proceeds, as it does when its audit cannot be read (owner decisions A and b).
    internal bool StopRetired(Guid id)
    {
        if (DeviceKey is not { } key) { return false; }
        var folder = Path.Combine(profile, FolderName);
        try
        {
            if (ReadStopIndex(folder, key) is { } index) { return index.Stops.Any(s => Guid.TryParse(s.Request, out var r) && r == id); }
            // Eng's C3 condition: an index that is present but does not verify may be tampering, so it is said, never silent.
            if (File.Exists(StopIndexFile(folder))) { log("agent audit stops.index failed verification; the stop proceeds without its expired-replay check"); }
            return false;
        }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            log($"agent audit stops.index could not be read: {e.GetType().Name}; the stop proceeds without its expired-replay check");
            return false;
        }
    }

    static bool Bound(StopIndex index, Head head) =>
        index.Root == head.Root && index.RootSha256 == head.RootSha256 && index.RetainedThrough == head.RetainedThrough;

    void WriteStopIndex(string folder, P256KeyPair key, StopIndex index) => Durable(StopIndexFile(folder),
        stream => stream.Write(JsonSerializer.SerializeToUtf8Bytes(index with { Mac = StopIndexMac(key, index) }, Json)));

    // Under the writer's lock, before the head retires `retired`. A failure throws, and false means not now: either way the day stays live.
    bool CarryStops(string folder, Head from, string retired, string root, string rootSha256, long retainedThrough, DateTimeOffset now)
    {
        // A profile with no key has no index: the reaper needs the key to verify the audit at all, so it keeps every session. A
        // keyless writer in a profile that has one (a CLI command) leaves the day for the host instead of orphaning the index.
        if (DeviceKey is not { } key) { return !File.Exists(Path.Combine(profile, "key.json")) && !DeviceKeys.Exists(profile); }
        var prior = ReadStopIndex(folder, key);
        // What was retired before this day: nothing while the root still starts at genesis, else the index bound to the head, or
        // the one this same retirement wrote before a crash (bound to exactly this source and this target). Anything else is
        // unknown, so the index stays unusable.
        var carried = prior is not null && (Bound(prior, from) || prior.From == from.Root && prior.FromSha256 == from.RootSha256
                && prior.FromRetainedThrough == from.RetainedThrough && prior.Root == root && prior.RootSha256 == rootSha256
                && prior.RetainedThrough == retainedThrough) ? prior
            : from.RetainedThrough == 0 && AtGenesis(Path.Combine(folder, from.Root)) ? new StopIndex(1, "", "", 0, "", "", 0, false, [], "") : null;
        var stops = new List<StopEntry>(carried?.Stops ?? []);
        var unusable = carried is null || carried.Unusable;
        try
        {
            foreach (var row in AuditCommands.RowsOf(retired))
            {
                unusable |= SessionReaperStopIntents.Untrusted(row, now);
                if (row is { Action: "session.stop", Request: { } request, Target: { } target }) { stops.Add(new(request, target)); }
            }
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException) { unusable = true; }
        // Per-stream chains cannot show one stream and its head rolled back together, and once the floor passes such a gap the
        // reaper's own sequence check no longer sees it: every gate sequence above the old floor must still be live, once.
        if (!unusable)
        {
            // Chain-only checks skip the keyed coverage proofs, which vouch for compacted and adopted history.
            var (rows, complete) = VerifyProfile(profile, false, log, key: key, memo: true) is (true, false)
                && VerifyProfile(profile, true, log, key: key, memo: true) is (true, false)
                ? GateAuditProjection.Load(profile, alreadyLocked: true) : ([], false);
            var sequences = rows.Where(r => r.Gate is not null).Select(r => r.Gate!.Sequence).Where(s => s > from.RetainedThrough).Order().ToArray();
            unusable = !complete || sequences.Where((s, p) => s != from.RetainedThrough + p + 1L).Any();
        }
        WriteStopIndex(folder, key, new StopIndex(1, from.Root, from.RootSha256, from.RetainedThrough, root, rootSha256, retainedThrough,
            unusable, [.. stops.Distinct().OrderBy(s => s.Request, StringComparer.Ordinal).ThenBy(s => s.Target, StringComparer.Ordinal)], ""));
        return true;
    }

    // Compaction moves the root without retiring a stop row, so an index bound to the old head follows it; any other stays stale.
    void RebindStops(string folder, Head from, Head to)
    {
        if (DeviceKey is not { } key || ReadStopIndex(folder, key) is not { } prior || Bound(prior, to) || !Bound(prior, from)) { return; }
        WriteStopIndex(folder, key, prior with { From = from.Root, FromSha256 = from.RootSha256, FromRetainedThrough = from.RetainedThrough,
            Root = to.Root, RootSha256 = to.RootSha256, RetainedThrough = to.RetainedThrough });
    }

    static bool AtGenesis(string file)
    {
        try
        {
            using var header = JsonDocument.Parse(FirstLine(file) ?? "");
            return header.RootElement.TryGetProperty("previousSha256", out var previous) && previous.ValueKind == JsonValueKind.String
                && previous.GetString() == Genesis;
        }
        catch (Exception e) when (e is JsonException or FileNotFoundException) { return false; }
    }
}

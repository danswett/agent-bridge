using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetPublisher
{
    // Cut 5 (#6129): the lossless publication on the shard carrier (docs/protocol/roster-views.md). Every row, and the launch
    // offers and machine health, is one field group of its exact bytes, split into parts of at most 8 KiB and packed into
    // signed pages of at most 16 KiB. There is no row or page cap, so nothing is dropped to fit and no idle row is evicted;
    // a session that ended is simply absent from the next revision. The relay's arriving-set budget is the one bound: past
    // it the host publishes one empty, incomplete page rather than any trimmed view.
    const string ShardScope = RelayFleetRoster.ShardScope;
    const int ShardPartBytes = 8192;
    const int MaxShardsPerPage = 4;
    const long MaxShardSetBytes = 32L * RegistryStreamProtocol.MaxRecordBytes;
    bool overShardBudgetReported;
    // Whether this connection has put a shard page; each connection starts clear (ConnectionStarted).
    bool shardsPut;

    internal void ConnectionStarted() => shardsPut = false;
    sealed record ShardPart(string Group, int Part, int Parts, byte[] Data);

    // Null when the carrier cannot be used: it is always signed, so a host without signing custody keeps the legacy publication.
    // A row's group is named by a hash of its full session ID: the 16-digit row id is not unique across sessions.
    IReadOnlyList<JsonElement>? ShardPages(IReadOnlyList<(string SessionId, object Row)> sessions, JsonElement? launch, MachineHealth? health, long seq, DateTimeOffset at, bool held)
    {
        if (sign is null) { return null; }
        var groups = new List<(string Id, byte[] Bytes)>();
        foreach (var (sessionId, row) in sessions)
        {
            var name = "session-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)));
            groups.Add((name, JsonSerializer.SerializeToUtf8Bytes(row, ProtocolJson.Options)));
        }
        if (launch is { } offers) { groups.Add(("launch", Encoding.UTF8.GetBytes(offers.GetRawText()))); }
        if (health is not null) { groups.Add(("health", JsonSerializer.SerializeToUtf8Bytes(health, ProtocolJson.Options))); }
        var parts = new List<ShardPart>();
        foreach (var (id, bytes) in groups)
        {
            var count = (bytes.Length + ShardPartBytes - 1) / ShardPartBytes;
            for (var p = 0; p < count; p++) { parts.Add(new(id, p, count, bytes[(p * ShardPartBytes)..Math.Min(bytes.Length, (p + 1) * ShardPartBytes)])); }
        }

        var snapshot = $"s{seq}";
        object View(bool complete, int index, bool last) => new
        {
            scope = ShardScope, generation = epoch, revision = seq, complete,
            page = new { snapshot, index, next = last ? null : $"p{index + 1}", complete = true },
        };
        JsonElement Page(IReadOnlyList<ShardPart> items, bool complete, int index, int pages, int groupCount) =>
            JsonSerializer.SerializeToElement(new
            {
                v = 1, machine, epoch, seq, at, truncated = !complete, page = index, pages,
                view = View(complete, index, index + 1 == pages), groups = groupCount,
                manifest = items.Select(s => new { group = s.Group, part = s.Part, parts = s.Parts, bytes = s.Data.Length,
                    sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(s.Data)) }),
                shards = items.Select(s => new { view = View(complete, index, index + 1 == pages), group = s.Group, part = s.Part, data = Convert.ToBase64String(s.Data) }),
            }, ProtocolJson.Options);
        static int Bytes(JsonElement record) => Encoding.UTF8.GetByteCount(record.GetRawText());
        const int signatureReserve = 105;

        // Pack by measuring each page at the widest index it could carry, so the final, narrower page never exceeds it.
        var pagesOf = new List<List<ShardPart>> { new() };
        foreach (var part in parts)
        {
            var current = pagesOf[^1];
            if (current.Count == MaxShardsPerPage
                || current.Count > 0 && Bytes(Page([.. current, part], true, int.MaxValue - 1, int.MaxValue, int.MaxValue)) + signatureReserve > RosterShardEnvelope.MaxRecordBytes)
            { pagesOf.Add(current = []); }
            current.Add(part);
        }
        var complete = !held;
        var records = pagesOf.Select((items, index) => Page(items, complete, index, pagesOf.Count, groups.Count)).ToList();
        var wasOver = overShardBudgetReported;
        overShardBudgetReported = records.Sum(r => (long)Bytes(r) + signatureReserve) > MaxShardSetBytes;
        if (overShardBudgetReported)
        {
            if (!wasOver) { log?.Invoke("fleet publication: over the shard set budget, heartbeat only"); }
            records = [Page([], false, 0, 1, 0)];
        }
        for (var i = 0; i < records.Count; i++)
        {
            records[i] = sign(records[i]);
            if (Bytes(records[i]) > RosterShardEnvelope.MaxRecordBytes) { throw new InvalidDataException("signed shard page exceeds the record limit"); }
            // A signer without enrolled custody returns the record unsigned; send nothing on the carrier then.
            if (RosterShardEnvelope.Check(records[i]) is not null) { return null; }
        }
        return records;
    }
}

// Ends the relay connection so the relay drops its held shard revision; Program's connection loop reconnects.
public sealed class ShardFallbackReconnectException() : Exception("the shard carrier became unusable after shard pages were put; reconnecting");

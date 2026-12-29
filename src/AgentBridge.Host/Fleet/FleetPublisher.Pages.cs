using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetPublisher
{
    // Legacy page sets have 32 slots; together with the negotiated 96 KiB record cap this
    // stays within the relay's 3 MiB arriving-set budget. Above it the host sends a heartbeat-only record rather than trim any fields.
    const int MaxPublicationPages = 32;
    bool overPagesReported;

    IReadOnlyList<JsonElement> PublicationPages(object[] sessions, JsonElement? launch, MachineHealth? health,
        long seq, DateTimeOffset at, bool truncated, int budget, bool relaySupportsPages, bool companion = false)
    {
        var held = truncated;
        // A shard set's companion is always a partial view, so it is always truncated (the relay pairs only those).
        truncated |= companion;
        var wasOver = overPagesReported;
        overPagesReported = false;
        int? total = null;
        JsonElement Record(IEnumerable<object> rows, int? page = null, int? pages = null) =>
            JsonSerializer.SerializeToElement(new
            {
                v = 1, machine, epoch, seq, at, truncated, total, sessions = rows, launch, health, page, pages,
            }, ProtocolJson.Options);
        static int Bytes(JsonElement record) => Encoding.UTF8.GetByteCount(record.GetRawText());
        // Worst-case `sig` takes 105 bytes; a row carrying metadata adds `msig` (106) (#8996 N1).
        var signatureReserve = sign is null ? 0 : RosterMetadataSignature.Carries(Record(sessions)) ? 211 : 105;
        // The newest rows that fit, at most 64, with truncated/total: the legacy partial snapshot.
        JsonElement Fitting(int cap, bool report)
        {
            var published = sessions.Take(64).ToList();
            truncated |= sessions.Length > 64;
            total = sessions.Length > 64 && !held ? sessions.Length : null;
            while (true)
            {
                var record = Record(published);
                if (Bytes(record) + signatureReserve <= cap) { return record; }
                if (launch is not null) { if (report) { log?.Invoke("fleet launch offers: record-limit"); } launch = null; continue; }
                if (published.Count == 0) { throw new InvalidDataException($"registry publication exceeds the {cap / 1024} KiB record limit"); }
                published.RemoveAt(published.Count - 1);
                truncated = true;
                total = held ? null : sessions.Length;
            }
        }
        if (!relaySupportsPages)
        {
            // A relay without page sets and dual view keeps the legacy partial snapshot.
            var record = Fitting(budget, report: !companion);
            record = sign?.Invoke(record) ?? record;
            if (Bytes(record) > budget) { throw new InvalidDataException("signed registry publication exceeds the record limit"); }
            return [record];
        }
        var sizes = sessions.Select(s => JsonSerializer.SerializeToUtf8Bytes(s, ProtocolJson.Options).Length).ToArray();
        var rows = signatureReserve + sizes.Sum(s => (long)s) + Math.Max(0, sessions.Length - 1);
        var wholeBytes = Bytes(Record([])) + rows;
        List<JsonElement> records;
        // Over the legacy record cap a revision is always a set, even when it fits one record, so it carries the legacy
        // companion that readers unable to take it are served instead (dual view, #6394).
        if (wholeBytes <= RegistryStreamProtocol.LegacyMaxRecordBytes || wholeBytes <= budget && sessions.Length < 2) { records = [Record(sessions)]; }
        else
        {
            // Reserve maximum-width page counters before packing; signatures cover the final counters.
            var room = budget - Bytes(Record([], MaxPublicationPages - 1, MaxPublicationPages)) - signatureReserve;
            if (room < 0) { throw new InvalidDataException("registry publication header exceeds the record limit"); }
            List<List<object>> pages = [[]];
            var used = 0;
            for (var i = 0; i < sessions.Length; i++)
            {
                var size = sizes[i];
                if (size > room) { throw new InvalidDataException("registry publication session exceeds the record limit"); }
                var current = pages[^1];
                if (used + size + (current.Count == 0 ? 0 : 1) > room)
                {
                    if (pages.Count == MaxPublicationPages) { pages = []; break; }
                    pages.Add(current = []);
                    used = 0;
                }
                used += size + (current.Count == 0 ? 0 : 1);
                current.Add(sessions[i]);
            }
            if (pages is [{ Count: > 1 } only]) { pages = [only.GetRange(0, only.Count / 2), only.GetRange(only.Count / 2, only.Count - only.Count / 2)]; }
            if (pages.Count == 0)
            {
                // Above 32 pages the host still heartbeats (#6394): one whole record with no rows, truncated with the
                // usable count, so readers keep the machine online and report its registry incomplete. Never trimmed.
                if (!wasOver) { log?.Invoke("fleet publication: over 32 pages, heartbeat only"); }
                overPagesReported = true;
                truncated = true;
                total = held ? null : sessions.Length;
                if (launch is not null && Bytes(Record([])) + signatureReserve > budget) { log?.Invoke("fleet launch offers: record-limit"); launch = null; }
                records = [Record([])];
            }
            else
            {
                records = pages.Select((rows, page) => Record(rows, page, pages.Count)).ToList();
                // Dual view (#6394): a set's signed legacy companion, sent after page 0 while the set is arriving. The relay
                // serves it in place of the set to a reader whose read budget the set would pass; it never re-signs.
                // A companion is always a partial view (it can omit launch offers alone), so it is always truncated.
                if (records.Count > 1)
                {
                    truncated = true;
                    records.Insert(1, Fitting(RegistryStreamProtocol.LegacyMaxRecordBytes, report: false));
                }
            }
        }
        // Validate every final signed page before any I/O. Failed puts never advance the caller's success cache.
        for (var i = 0; i < records.Count; i++)
        {
            records[i] = sign?.Invoke(records[i]) ?? records[i];
            if (Bytes(records[i]) > budget) { throw new InvalidDataException("signed registry publication exceeds the record limit"); }
        }
        return records;
    }
}

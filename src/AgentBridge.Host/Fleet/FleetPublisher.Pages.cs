using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetPublisher
{
    // Legacy page sets have 32 slots; together with the negotiated 96 KiB record cap this
    // stays within the relay's 3 MiB arriving-set budget. Refuse rather than trim any fields.
    const int MaxPublicationPages = 32;

    IReadOnlyList<JsonElement> PublicationPages(object[] sessions, JsonElement? launch, MachineHealth? health,
        long seq, DateTimeOffset at, bool truncated, int budget, bool relaySupportsPages)
    {
        JsonElement Record(IEnumerable<object> rows, int? page = null, int? pages = null) =>
            JsonSerializer.SerializeToElement(new
            {
                v = 1, machine, epoch, seq, at, truncated, sessions = rows, launch, health, page, pages,
            }, ProtocolJson.Options);
        static int Bytes(JsonElement record) => Encoding.UTF8.GetByteCount(record.GetRawText());
        var signatureReserve = sign is null ? 0 : 105;
        var sizes = sessions.Select(s => JsonSerializer.SerializeToUtf8Bytes(s, ProtocolJson.Options).Length).ToArray();
        var rows = signatureReserve + sizes.Sum(s => (long)s) + Math.Max(0, sessions.Length - 1);
        var wholeBytes = Bytes(Record([])) + rows;
        if (!relaySupportsPages && launch is not null && sessions.Length <= 64 && wholeBytes > budget)
        {   // Optional launch offers yield before routing rows on the single-record path.
            launch = null; wholeBytes = Bytes(Record([])) + rows;
            if (wholeBytes <= budget) { log?.Invoke("fleet launch offers: record-limit"); }
        }
        if (!relaySupportsPages && (sessions.Length > 64 || wholeBytes > budget))
        { throw new RegistryPublicationRefusedException("too-large"); }
        List<JsonElement> records;
        if (wholeBytes <= budget) { records = [Record(sessions)]; }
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
                    if (pages.Count == MaxPublicationPages) { throw new RegistryPublicationRefusedException("backpressure"); }
                    pages.Add(current = []);
                    used = 0;
                }
                used += size + (current.Count == 0 ? 0 : 1);
                current.Add(sessions[i]);
            }
            records = pages.Select((rows, page) => Record(rows, page, pages.Count)).ToList();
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

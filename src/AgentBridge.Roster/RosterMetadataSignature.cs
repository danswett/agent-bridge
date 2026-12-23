using System.Text.Json;

namespace AgentBridge.Roster;

// #8996: a record carrying R2 metadata (any session `metadata` or record `machineMetadata`) signs `sig` over its base, the
// record without that metadata or `msig`, and `msig` over the whole record. A relay can then serve the base to a reader that
// did not advertise every group the record carries, and an old reader verifies `sig` over exactly what it receives.
public static class RosterMetadataSignature
{
    public const string Member = "msig";
    public const string SessionMember = "metadata";
    // The names a reader lists in hello.registry.metadata: every session group plus the record-level machine metadata.
    public const string MachineGroup = "machine";
    public static IReadOnlySet<string> Groups { get; } = RosterRoleMetadata.Groups.Append(MachineGroup).ToHashSet(StringComparer.Ordinal);

    public static bool Carries(JsonElement record) => record.ValueKind == JsonValueKind.Object && record.EnumerateObject().Any(p =>
        p.NameEquals(RosterMachineMetadata.Member) || p.NameEquals("sessions") && p.Value.ValueKind == JsonValueKind.Array
        && p.Value.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object && s.EnumerateObject().Any(m => m.NameEquals(SessionMember))));

    // What a reader that advertised `groups` is served: the record whole when it took every group the record carries, else the
    // base, which `sig` covers. Parsed, never text-matched, so an escaped member name cannot slip past.
    public static string Project(string json, IReadOnlySet<string> groups)
    {
        using var doc = JsonDocument.Parse(json);
        var record = doc.RootElement;
        return !Carries(record) || Covered(record, groups) ? json : Base(record).GetRawText();
    }

    static bool Covered(JsonElement record, IReadOnlySet<string> groups) => record.EnumerateObject().All(p =>
        p.NameEquals(RosterMachineMetadata.Member) ? groups.Contains(MachineGroup)
        : !p.NameEquals("sessions") || p.Value.ValueKind != JsonValueKind.Array || p.Value.EnumerateArray().All(s => s.ValueKind != JsonValueKind.Object
            // A metadata member that is not an object holds no group a reader could have taken.
            || s.EnumerateObject().Where(m => m.NameEquals(SessionMember)).All(m => m.Value.ValueKind == JsonValueKind.Object
                && m.Value.EnumerateObject().All(g => g.NameEquals("o") || groups.Contains(g.Name)))));

    // Skips members rather than rebuilding objects, so a duplicate name survives for canonicalization to refuse.
    public static JsonElement Base(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object) { throw new InvalidDataException("bad-record"); }
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var p in record.EnumerateObject())
            {
                if (p.NameEquals(RosterMachineMetadata.Member) || p.NameEquals(Member)) { continue; }
                writer.WritePropertyName(p.Name);
                if (p.NameEquals("sessions") && p.Value.ValueKind == JsonValueKind.Array)
                {
                    writer.WriteStartArray();
                    foreach (var s in p.Value.EnumerateArray())
                    {
                        if (s.ValueKind != JsonValueKind.Object) { s.WriteTo(writer); continue; }
                        writer.WriteStartObject();
                        foreach (var m in s.EnumerateObject().Where(m => !m.NameEquals(SessionMember))) { m.WriteTo(writer); }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                else { p.Value.WriteTo(writer); }
            }
            writer.WriteEndObject();
        }
        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Roster;

// R1's role-only envelope. A valid host claim is still descriptive and untrusted.
public static class RosterRoleMetadata
{
    public static JsonElement Read(JsonElement value)
    {
        var raw = value.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) + 12 > 1024) { throw new InvalidDataException("role metadata exceeds its byte budget"); }
        try
        {
            using var doc = StrictJson.Parse(Encoding.UTF8.GetBytes(raw), "metadata");
            var m = StrictJson.Object(doc.RootElement, "metadata");
            StrictJson.Members(m, ["o", "displayRole"], ["o", "displayRole"], "metadata");
            var observations = m.GetProperty("o");
            var group = m.GetProperty("displayRole");
            if (observations.ValueKind != JsonValueKind.Array || observations.GetArrayLength() != 1
                || group.ValueKind != JsonValueKind.Array || group.GetArrayLength() != 2 || group[0].GetRawText() != "0")
            { throw new InvalidDataException("invalid role metadata tuples"); }
            var o = observations[0];
            if (o.ValueKind != JsonValueKind.Array || o.GetArrayLength() != 5)
            { throw new InvalidDataException("invalid role observation"); }
            var revision = o[0].GetRawText();
            if (o[0].ValueKind != JsonValueKind.Number || revision.Any(c => c is < '0' or > '9')
                || !o[0].TryGetInt64(out var number) || number is < 0 or > 9007199254740991
                || o[1].ValueKind != JsonValueKind.String || o[1].GetString() is not { Length: 20 } at
                || !DateTimeOffset.TryParseExact(at, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _)
                || o[2].ValueKind != JsonValueKind.String || o[2].GetString() is not ("launcher-claim" or "person-claim")
                || o[3].ValueKind != JsonValueKind.String || o[3].GetString() != "untrusted"
                || o[4].ValueKind != JsonValueKind.String || o[4].GetString() is not ("known" or "unknown"))
            { throw new InvalidDataException("invalid role observation"); }
            var payload = group[1];
            if (o[4].GetString() == "unknown")
            {
                if (payload.ValueKind != JsonValueKind.Null) { throw new InvalidDataException("unknown role has a value"); }
            }
            else
            {
                StrictJson.Object(payload, "displayRole");
                StrictJson.Members(payload, ["role", "roleId"], ["role"], "displayRole");
                if (StrictJson.String(payload.GetProperty("role"), "role") is not ("lead" or "builder" or "reviewer" or "helper" or "manual"))
                { throw new InvalidDataException("unknown display role"); }
                if (payload.TryGetProperty("roleId", out var id)) { RoleId.Parse(StrictJson.String(id, "roleId"), "roleId"); }
            }
            return value.Clone();
        }
        catch (RosterFormatException e) { throw new InvalidDataException("invalid role metadata", e); }
    }
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Protocol;

public sealed record RosterFieldObservedAt(DateTimeOffset State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? SessionRole = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DisplayRole = null)
{
    public const string RelayCapability = "rosterFieldObservedAt";

    public RosterFieldObservedAt Visible(bool name, bool sessionRole, bool displayRole) =>
        this with { Name = name ? Name : null, SessionRole = sessionRole ? SessionRole : null, DisplayRole = displayRole ? DisplayRole : null };

    public static RosterFieldObservedAt? Read(JsonElement row)
    {
        if (!row.TryGetProperty("fieldObservedAt", out var fields)) { return null; }
        if (row.EnumerateObject().Count(p => p.NameEquals("fieldObservedAt")) > 1) { throw new InvalidDataException("duplicate field observations"); }
        if (fields.ValueKind != JsonValueKind.Object) { throw new InvalidDataException("invalid field observations"); }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var times = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var field in fields.EnumerateObject())
        {
            if (field.Name is not ("state" or "name" or "sessionRole" or "displayRole") || !seen.Add(field.Name)
                || !row.TryGetProperty(field.Name, out var value) || value.ValueKind != JsonValueKind.String
                || field.Value.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParseExact(field.Value.GetString(), "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            { throw new InvalidDataException("invalid field observations"); }
            times.Add(field.Name, at);
        }
        if (!times.TryGetValue("state", out var state)) { throw new InvalidDataException("missing state observation"); }
        DateTimeOffset? Optional(string key) => times.TryGetValue(key, out var at) ? at : null;
        return new(state, Optional("name"), Optional("sessionRole"), Optional("displayRole"));
    }
}

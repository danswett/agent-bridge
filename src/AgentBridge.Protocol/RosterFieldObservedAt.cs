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
    // Widened stamps (Decision 1, #6397): any catalog member the row carries, not only the four fixed names.
    public const string WidenedCapability = "rosterFieldObservedAtV2";
    public const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    static readonly HashSet<string> Legacy = new(["state", "name", "sessionRole", "displayRole"], StringComparer.Ordinal);
    // laneHold, lastTool, turn, replaces, the activity times and doorbell are never stamped: readers before them throw on a stamp name outside their catalog, failing their whole fleet read.
    static readonly HashSet<string> Widened = new(RosterFieldCatalog.Fields.Select(f => f.Name)
        .Where(n => n is not ("id" or "node" or "fieldObservedAt" or RosterLaneHold.Member or RosterLastTool.Member or RosterTurn.Member or RosterTurnHold.Member or RosterReplaces.Member or RosterReplaces.ChainMember or RosterActivityTimes.Activity or RosterActivityTimes.Progress or RosterDoorbell.Member)), StringComparer.Ordinal);

    // The widened stamps beyond the four fixed names; consumers synthesize observations from them in a later slice.
    [JsonIgnore] public IReadOnlyDictionary<string, DateTimeOffset>? Others { get; init; }

    public static bool Stampable(string member) => Widened.Contains(member);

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
            var legacy = Legacy.Contains(field.Name);
            if (!legacy && !Widened.Contains(field.Name) || !seen.Add(field.Name)
                || !row.TryGetProperty(field.Name, out var value) || legacy && value.ValueKind != JsonValueKind.String
                || field.Value.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParseExact(field.Value.GetString(), Format, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            { throw new InvalidDataException("invalid field observations"); }
            times.Add(field.Name, at);
        }
        if (!times.TryGetValue("state", out var state)) { throw new InvalidDataException("missing state observation"); }
        DateTimeOffset? Optional(string key) => times.TryGetValue(key, out var at) ? at : null;
        var others = times.Where(t => !Legacy.Contains(t.Key)).ToDictionary(StringComparer.Ordinal);
        return new(state, Optional("name"), Optional("sessionRole"), Optional("displayRole")) { Others = others.Count == 0 ? null : others };
    }
}

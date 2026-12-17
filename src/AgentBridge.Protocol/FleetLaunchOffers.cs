using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Protocol;

// SeatRoles: the host opens the catalog role seat a fleet launch names (seatRole); present only as true (rosterLaunchSeatRolesV1).
public sealed record FleetLaunchOffer(int V, bool LaunchRequest, IReadOnlyList<FleetLaunchAgent> Agents, IReadOnlyList<FleetLaunchWorkspace> Workspaces,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SeatRoles = null);
public sealed record FleetLaunchAgent(string Id, IReadOnlyList<string> Models, IReadOnlyList<string> Efforts, IReadOnlyList<string> Contexts);
public sealed record FleetLaunchWorkspace(string Label, bool Isolate = true);

// Metadata only, carried inside the existing account-scoped registry record, never a launch grant.
public static class FleetLaunchOffers
{
    public const string RelayCapability = "rosterLaunchOffersV1";
    // A relay that accepts the optional seatRoles member; an older one refuses the whole record as unknown.
    public const string SeatRolesCapability = "rosterLaunchSeatRolesV1";
    public const int MaxBytes = 4 * 1024;

    public static bool IsLabel(string? label) => label is { Length: > 0 and <= LaunchProtocol.MaxLabel }
        && !label.EnumerateRunes().Any(c => Rune.IsControl(c) || c.Value is '/' or '\\' or ':' || Rune.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

    public static bool Valid(JsonElement value)
    {
        try { return Check(value); }
        catch (InvalidOperationException) { return false; } // Includes unpaired JSON surrogate escapes.
    }

    // Whether a valid offer says the host opens the seat a fleet launch names.
    public static bool SeatRoles(JsonElement value) => Valid(value) && value.TryGetProperty("seatRoles", out _);

    static bool Check(JsonElement value)
    {
        var seat = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("seatRoles", out var seatRoles) ? seatRoles : (JsonElement?)null;
        if (Encoding.UTF8.GetByteCount(value.GetRawText()) > MaxBytes
            || !(seat is null ? Fields(value, "v", "launchRequest", "agents", "workspaces") : Fields(value, "v", "launchRequest", "agents", "workspaces", "seatRoles"))
            || seat is { ValueKind: not JsonValueKind.True }
            || value.GetProperty("v") is not { ValueKind: JsonValueKind.Number } v || !v.TryGetInt32(out var version) || version != 1
            || value.GetProperty("launchRequest").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { return false; }
        var agents = value.GetProperty("agents");
        var workspaces = value.GetProperty("workspaces");
        if (agents.ValueKind != JsonValueKind.Array || agents.GetArrayLength() > LaunchProtocol.Agents.Count
            || workspaces.ValueKind != JsonValueKind.Array || workspaces.GetArrayLength() > LaunchProtocol.MaxWorkspaces) { return false; }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in agents.EnumerateArray())
        {
            if (!Fields(a, "id", "models", "efforts", "contexts") || a.GetProperty("id").ValueKind != JsonValueKind.String
                || a.GetProperty("id").GetString() is not { } id || !LaunchProtocol.Agents.Contains(id) || !ids.Add(id)
                || !Choices(a.GetProperty("models")) || !Choices(a.GetProperty("efforts")) || !Choices(a.GetProperty("contexts"))) { return false; }
        }
        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in workspaces.EnumerateArray())
        {
            if (!Fields(w, "label", "isolate") || w.GetProperty("isolate").ValueKind != JsonValueKind.True
                || w.GetProperty("label").ValueKind != JsonValueKind.String || w.GetProperty("label").GetString() is not { } label
                || !IsLabel(label) || !labels.Add(label)) { return false; }
        }
        return true;
    }

    static bool Choices(JsonElement value) => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= LaunchProtocol.MaxChoices
        && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String && LaunchProtocol.IsTuning(v.GetString()))
        && value.EnumerateArray().Select(v => v.GetString()).Distinct(StringComparer.Ordinal).Count() == value.GetArrayLength();

    static bool Fields(JsonElement value, params string[] fields) => value.ValueKind == JsonValueKind.Object
        && value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(fields.Order(StringComparer.Ordinal));
}

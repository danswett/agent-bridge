namespace AgentBridge.Protocol;

public static class FleetSessionId
{
    public static bool IsCanonical(string? value) =>
        Guid.TryParseExact(value, "D", out var id) && id.ToString("D") == value;

    public static string? ForNode(string? value, string? node) =>
        value is not null && IsCanonical(value) && node == "agent_bridge_" + value.Replace("-", "")[..16] ? value : null;

    // The 16-hex short id the doorbell line and fleet tools print: a canonical id's first 16 hex digits.
    public static string? Short(string? value) =>
        IsCanonical(value) ? value!.Replace("-", "")[..16] : IsShort(value) ? value : null;

    public static bool IsShort(string? value) =>
        value is { Length: 16 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    // Whether a typed id names this session: its full id, or its short id.
    public static bool Names(string? typed, string? session) =>
        typed is not null && (typed == session || IsShort(typed) && IsCanonical(session) && Short(session) == typed);

    // Advertised in the relay's ready when its roster allow-list takes sessionId; an older relay
    // refuses a whole record that carries it.
    public const string RelayCapability = "rosterSessionId";
}

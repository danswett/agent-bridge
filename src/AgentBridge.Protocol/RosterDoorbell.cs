using System.Text.Json;

namespace AgentBridge.Protocol;

// #8544: why a session's mail rings no doorbell, as doorbell: "<code>", published under rosterDoorbellV1. A closed set, the same
// codes a delivery receipt carries (#8562): absent while the session rings, its reader is proven or the setting does not cover it.
public static class RosterDoorbell
{
    public const string RelayCapability = "rosterDoorbellV1";
    public const string Member = "doorbell";
    // Its live incarnation has no proven reader (it never read its inbox, or its reader disconnected), so its mail goes typed or is
    // held for a probe. The receipt's own code (#8562 review: readerUnproven, not never-read).
    public const string ReaderUnproven = "doorbellOff:readerUnproven";

    public static bool IsCode(string? code) => code == ReaderUnproven;

    // Absent, or a known code.
    public static bool ValidRow(JsonElement row) => !row.TryGetProperty(Member, out var code)
        || code.ValueKind == JsonValueKind.String && IsCode(code.GetString());

    // The known code, else null.
    public static string? Read(JsonElement row) => row.TryGetProperty(Member, out var code) && ValidRow(row) ? code.GetString() : null;
}

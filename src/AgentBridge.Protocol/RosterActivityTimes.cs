using System.Text.Json;

namespace AgentBridge.Protocol;

// Roster cut 14 (#5728), third slice: when the session last did its own work and when its agent last made progress, as
// lastActivityAt and lastProgressAt, published under rosterActivityTimesV1 (docs/design/roster-contract.md). Both are the
// transcript's own event times, never the host's read time or a file's mtime: lastActivityAt is the newest record of the
// session's own work (a prompt, a reply, a tool result); lastProgressAt is the newest the agent itself answered (its own text
// or a tool it asked for). Either may be absent, which readers treat as unknown. Evidence only: it grants nothing.
public static class RosterActivityTimes
{
    public const string RelayCapability = "rosterActivityTimesV1";
    public const string Activity = "lastActivityAt";
    public const string Progress = "lastProgressAt";
    public static readonly IReadOnlyList<string> Members = [Activity, Progress];

    // Each absent, or a time.
    public static bool ValidRow(JsonElement row) => Members.All(m => !row.TryGetProperty(m, out var at) || RosterFieldCatalog.Time(at, out _));

    // The valid times, each null when absent; null altogether when either is malformed.
    public static (DateTimeOffset? Activity, DateTimeOffset? Progress)? Read(JsonElement row)
    {
        if (!ValidRow(row)) { return null; }
        DateTimeOffset? At(string member) => row.TryGetProperty(member, out var e) && RosterFieldCatalog.Time(e, out var at) ? at : null;
        return (At(Activity), At(Progress));
    }
}

using System.Globalization;
using System.Text.Json;
using AgentBridge.Roster;

namespace AgentBridge.Protocol;

// One field per entry, named by its wire member: its type check, its producer group, its freshness profile
// (docs/design/roster-contract.md: E/S/L/V/U/T) and where its value is observed. A type contract, not an access
// list: sharing consent stays where the anchor puts it. Decision 1 of the roster enrichment decisions (#6397).
public readonly record struct RosterField(string Name, RosterFieldGroup Group, char Freshness, string Source, Func<JsonElement, bool> Valid);

// A producer group and the relay capability that admits it; null is the base row every relay takes.
public readonly record struct RosterFieldGroup(string Name, string? Capability);

public static class RosterFieldCatalog
{
    // Bumped only when an entry changes.
    public const int Version = 1;
    public const int MaxNameLength = 64;
    const string Host = "host-observed";

    public static readonly RosterFieldGroup Session = new("session", null);
    public static readonly RosterFieldGroup SessionId = new("sessionId", FleetSessionId.RelayCapability);
    public static readonly RosterFieldGroup SessionRole = new("sessionRole", SessionRoles.RelayCapability);
    public static readonly RosterFieldGroup DisplayRole = new("displayRole", DisplayRoles.RelayCapability);
    public static readonly RosterFieldGroup Claim = new("claim", LaunchClaims.RelayCapability);
    public static readonly RosterFieldGroup Metadata = new("metadata", RegistryStreamProtocol.MetadataCapability);
    public static readonly RosterFieldGroup ObservedAt = new("fieldObservedAt", RosterFieldObservedAt.RelayCapability);
    public static readonly RosterFieldGroup ModelContext = new("modelContext", RosterModelContext.RelayCapability);
    public static readonly RosterFieldGroup Evidence = new("evidence", SessionEvidence.RelayCapability);
    public static readonly RosterFieldGroup Errors = new("laneErrors", LaneErrors.RelayCapability);
    public static readonly RosterFieldGroup ScreenProof = new("screenProof", RosterScreenProof.RelayCapability);
    public static readonly RosterFieldGroup Health = new("sessionHealth", RosterSessionHealth.RelayCapability);
    public static readonly RosterFieldGroup DurableError = new("durableError", RosterDurableError.RelayCapability);
    public static readonly RosterFieldGroup Wait = new("wait", RosterWait.RelayCapability);
    public static readonly RosterFieldGroup ExecutionIdentity = new("executionIdentity", RosterExecutionIdentity.RelayCapability);
    public static readonly RosterFieldGroup LaneHold = new("laneHold", RosterLaneHold.RelayCapability);
    public static readonly RosterFieldGroup LastTool = new("lastTool", RosterLastTool.RelayCapability);
    public static readonly RosterFieldGroup Turn = new("turn", RosterTurn.RelayCapability);
    public static readonly RosterFieldGroup TurnHold = new("turnHold", RosterTurnHold.RelayCapability);
    public static readonly RosterFieldGroup Replaces = new("replaces", RosterReplaces.RelayCapability);
    public static readonly RosterFieldGroup ReplacesChain = new("replacesChain", RosterReplaces.ChainCapability);
    public static readonly RosterFieldGroup StopIntent = new("stopIntent", RosterStopIntent.RelayCapability);
    public static readonly RosterFieldGroup ActivityTimes = new("activityTimes", RosterActivityTimes.RelayCapability);
    public static readonly RosterFieldGroup Doorbell = new("doorbell", RosterDoorbell.RelayCapability);

    // Whole-row readers check cross-member rules, so every member of a group shares one instance and runs it once.
    // They refuse rather than throw; the base checks below throw as the relay always has, so their order is kept.
    static readonly Func<JsonElement, bool> ModelContextValid = Guard(RosterModelContext.Valid);
    static readonly Func<JsonElement, bool> HealthValid = Guard(row => RosterSessionHealth.Read(row) is var _);
    static readonly Func<JsonElement, bool> EvidenceValid = Guard(row => SessionEvidence.Read(row) is var _);
    static readonly Func<JsonElement, bool> ObservedAtValid = Guard(row => RosterFieldObservedAt.Read(row) is var _);
    static readonly Func<JsonElement, bool> ScreenProofValid = Guard(row => RosterScreenProof.Read(row) is var _);
    static readonly Func<JsonElement, bool> DurableErrorValid = Guard(RosterDurableError.ValidRow);
    static readonly Func<JsonElement, bool> ExecutionIdentityValid = Guard(RosterExecutionIdentity.ValidRow);
    static readonly Func<JsonElement, bool> StopIntentValid = Guard(RosterStopIntent.ValidRow);
    static readonly Func<JsonElement, bool> ActivityTimesValid = Guard(RosterActivityTimes.ValidRow);

    // In check order.
    public static IReadOnlyList<RosterField> Fields { get; } =
    [
        new("id", Session, 'E', Host, row => Text(row, "id", Hex16)),
        new("node", Session, 'E', Host, row => Text(row, "node", n => n.StartsWith("agent_bridge_", StringComparison.Ordinal) && Hex16(n["agent_bridge_".Length..]))),
        new("sessionId", SessionId, 'E', Host, row => Text(row, "sessionId", FleetSessionId.IsCanonical)),
        new("sessionRole", SessionRole, 'V', Host, row => Text(row, "sessionRole", r => SessionRoles.Known(r) is not null)),
        new("displayRole", DisplayRole, 'V', Host, row => Text(row, "displayRole", r => DisplayRoles.Known(r) is not null)),
        new("state", Session, 'E', Host, row => Text(row, "state", RegistrySessionStates.IsKnown)),
        new("since", Session, 'E', Host, row => !row.TryGetProperty("since", out var since) || Time(since, out _)),
        new(RosterWait.Member, Wait, 'E', Host, Guard(RosterWait.ValidRow)),
        new(RosterLaneHold.Member, LaneHold, 'E', Host, Guard(RosterLaneHold.ValidRow)),
        new(RosterLastTool.Member, LastTool, 'S', Host, Guard(RosterLastTool.ValidRow)),
        new(RosterTurn.Member, Turn, 'S', Host, Guard(RosterTurn.ValidRow)),
        new(RosterTurnHold.Member, TurnHold, 'S', Host, Guard(RosterTurnHold.ValidRow)),
        new(RosterReplaces.Member, Replaces, 'V', Host, Guard(RosterReplaces.ValidRow)),
        new(RosterReplaces.ChainMember, ReplacesChain, 'V', Host, Guard(RosterReplaces.ValidChainRow)),
        .. RosterActivityTimes.Members.Select(m => new RosterField(m, ActivityTimes, 'E', Host, ActivityTimesValid)),
        new(RosterDoorbell.Member, Doorbell, 'S', Host, Guard(RosterDoorbell.ValidRow)),
        new("model", ModelContext, 'E', Host, ModelContextValid),
        new("contextUse", ModelContext, 'E', Host, ModelContextValid),
        // Before the evidence check, so a refused durable group is trimmed first and a durable error then fails as a lane error.
        .. RosterDurableError.Members.Select(m => new RosterField(m, DurableError, 'E', Host, DurableErrorValid)),
        .. RosterSessionHealth.Members.Select(m => new RosterField(m, Health, 'E', Host, HealthValid)),
        .. new[] { "stale", "attention", "openAsks", "observedAt", "lastReplyAt", "owner", "pr", "finished", "startedAt" }
            .Select(m => new RosterField(m, Evidence, 'E', Host, EvidenceValid)),
        .. new[] { "unsentLength", "unsentHash", "provenance", "senderVerified" }.Select(m => new RosterField(m, Evidence, 'S', Host, EvidenceValid)),
        new("error", Errors, 'E', Host, EvidenceValid),
        new("fieldObservedAt", ObservedAt, 'E', Host, ObservedAtValid),
        .. RosterScreenProof.Members.Select(m => new RosterField(m, ScreenProof, 'S', Host, ScreenProofValid)),
        .. RosterExecutionIdentity.Members.Select(m => new RosterField(m, ExecutionIdentity, 'E', Host, ExecutionIdentityValid)),
        .. RosterStopIntent.Members.Select(m => new RosterField(m, StopIntent, 'E', Host, StopIntentValid)),
        new("metadata", Metadata, 'V', Host, Guard(row => !row.TryGetProperty("metadata", out var m) || RosterRoleMetadata.Read(m, row.TryGetProperty("name", out _)) is var _)),
        // GetString throws on a lone surrogate, which must refuse the record, not drop the socket.
        new("claim", Claim, 'V', Host, Guard(row => !row.TryGetProperty("claim", out var c) || c.ValueKind == JsonValueKind.String && LaunchClaims.Valid(c.GetString()))),
        // Printable ASCII only: a name is display text from an untrusted source.
        new("name", Session, 'V', Host, row => !row.TryGetProperty("name", out var name) || name.ValueKind == JsonValueKind.String
            && name.GetString() is { Length: > 0 and <= MaxNameLength } n && n.All(c => c is >= ' ' and <= '~')),
    ];

    // Each distinct check once, in catalog order.
    public static IReadOnlyList<Func<JsonElement, bool>> Checks { get; } = [.. Fields.Select(f => f.Valid).Distinct()];

    public static bool Hex16(string s) => s.Length == 16 && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static bool Time(JsonElement e, out DateTimeOffset t)
    {
        t = default;
        return e.ValueKind == JsonValueKind.String && e.GetString() is { Length: <= 40 } s
            && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t);
    }

    static bool Text(JsonElement row, string member, Func<string, bool> valid) =>
        !row.TryGetProperty(member, out var v) || v.ValueKind == JsonValueKind.String && valid(v.GetString()!);

    static Func<JsonElement, bool> Guard(Func<JsonElement, bool> check) => row =>
    {
        try { return check(row); }
        catch (InvalidDataException) { return false; }
        catch (InvalidOperationException) { return false; }
    };
}

using System.Text.Json;

namespace AgentBridge.Protocol;

// Roster cut 16b (#5743; roster-contract.md "View, identity and lifecycle": lifecycle; Eng ruling Dec 14): each session row's lifecycle
// from its launch record, published under rosterLifecycleV1. Only a session the host launched with a record carries it. class labels
// the launch (a self-declared display role only labels: no reaper or stop decision reads it from this row); endWhenIdle is the
// record's; keepAlive is known only as false, when the session ends when idle; protected is known only from the reaper's own read
// list. An absent keepAlive or protected is unknown, never false: absent never means unprotected.
public static class RosterLifecycle
{
    public const string RelayCapability = "rosterLifecycleV1";
    public const string Member = "lifecycle";
    public const int MaxPolicyRef = 64;
    public static IReadOnlyList<string> Members { get; } = [Member];
    static readonly HashSet<string> Classes = ["persistent", "reviewer-once", "builder-assignment", "manual"];
    static readonly HashSet<string> Names = ["class", "policyRef", "endWhenIdle", "keepAlive", "protected"];

    // The launch's class from its record: a lead persists, a reviewer that ends when idle reads once, a builder works an assignment;
    // anything else (no role, a helper, a reviewer kept running) is manual.
    public static string ClassOf(string? displayRole, bool endWhenIdle) => displayRole switch
    {
        "lead" => "persistent",
        "reviewer" when endWhenIdle => "reviewer-once",
        "builder" => "builder-assignment",
        _ => "manual",
    };

    public static bool PolicyRef(string? value) =>
        value is { Length: > 0 and <= MaxPolicyRef } v && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public static bool ValidRow(JsonElement row) => !row.TryGetProperty(Member, out var v) || Valid(v);

    static bool Valid(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object) { return false; }
        var names = v.EnumerateObject().Select(p => p.Name).ToList();
        if (names.Count != names.Distinct(StringComparer.Ordinal).Count() || names.Any(n => !Names.Contains(n))) { return false; }
        static bool Bool(JsonElement e) => e.ValueKind is JsonValueKind.True or JsonValueKind.False;
        return v.TryGetProperty("class", out var c) && c.ValueKind == JsonValueKind.String && Classes.Contains(c.GetString()!)
            && v.TryGetProperty("policyRef", out var p) && p.ValueKind == JsonValueKind.String && PolicyRef(p.GetString())
            && v.TryGetProperty("endWhenIdle", out var e) && Bool(e)
            && (!v.TryGetProperty("keepAlive", out var k) || k.ValueKind == JsonValueKind.False && e.GetBoolean())
            && (!v.TryGetProperty("protected", out var pr) || Bool(pr));
    }
}

public sealed record RosterLifecycleValue(string Class, string PolicyRef, bool EndWhenIdle, bool? KeepAlive = null, bool? Protected = null);

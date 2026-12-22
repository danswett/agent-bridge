using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// config.json's review section (docs/host-config.md "Review-head consumer"; review-records.md S4a, Eng ruling Dec 14):
//
//   consumer  true: this host asks the relay for review-head hints and, for a current head, claims each needed family as this
//             host's chief seat holder (a coordinator claim, handed later to the reader it launches). Off by default.
//   families  which families a head needs: "gpt" and "claude" (the default), each at most once.
//   models    the model named in each family's claim, by family: required for every family while consumer is on.
//   workspace the approved launch workspace (a launch.workspaces label) this host starts each claimed family's reader in (S4b-3).
//             Absent, it starts none, and its coordinator claims lapse unhanded.
//
// Anything this host cannot read with confidence turns the consumer off and is said so.
public sealed record ReviewSettings
{
    // Before Default, whose Families it is (static fields initialize in order).
    static readonly string[] Known = ["gpt", "claude"];
    public static readonly ReviewSettings Default = new();

    public bool Consumer { get; init; }
    public IReadOnlyList<string> Families { get; init; } = Known;
    public IReadOnlyDictionary<string, string> Models { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public string? Workspace { get; init; }

    public static (ReviewSettings Settings, IReadOnlyList<string> Problems) Read(JsonElement? section)
    {
        var problems = new List<string>();
        if (section is not { } s || s.ValueKind == JsonValueKind.Null) { return (Default, problems); }
        if (s.ValueKind != JsonValueKind.Object) { return (Default, ["review is not an object, so review.consumer is off"]); }
        problems.AddRange(s.EnumerateObject().Where(p => p.Name is not ("consumer" or "families" or "models" or "workspace"))
            .Select(p => $"review.{Limits.KeepStart(p.Name, 40)} is not a setting, so review.consumer is off"));
        if (s.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)) { problems.Add("review names a setting twice, so review.consumer is off"); }
        var read = Default;
        if (s.TryGetProperty("consumer", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            if (c.ValueKind is JsonValueKind.True or JsonValueKind.False) { read = read with { Consumer = c.GetBoolean() }; }
            else { problems.Add("review.consumer is not true or false, so it is off"); }
        }
        if (s.TryGetProperty("families", out var f) && f.ValueKind != JsonValueKind.Null)
        {
            var families = f.ValueKind == JsonValueKind.Array ? f.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).ToList() : null;
            if (families is not { Count: > 0 } || families.Any(n => !Known.Contains(n)) || families.Distinct().Count() != families.Count)
            { problems.Add("review.families is not a list of \"gpt\" and \"claude\", each at most once, so review.consumer is off"); }
            else { read = read with { Families = families! }; }
        }
        if (s.TryGetProperty("models", out var m) && m.ValueKind != JsonValueKind.Null)
        {
            if (m.ValueKind != JsonValueKind.Object || m.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)
                || m.EnumerateObject().Any(p => !Known.Contains(p.Name) || p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not { Length: > 0 and <= 128 }))
            { problems.Add("review.models is not an object of family to model name, so review.consumer is off"); }
            else { read = read with { Models = m.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal) }; }
        }
        if (s.TryGetProperty("workspace", out var w) && w.ValueKind != JsonValueKind.Null)
        {
            if (w.ValueKind != JsonValueKind.String || w.GetString() is not { Length: > 0 and <= 128 } label || label != label.Trim() || label.Any(char.IsControl))
            { problems.Add("review.workspace is not a launch workspace label, so review.consumer is off"); }
            else { read = read with { Workspace = label }; }
        }
        if (read.Consumer && read.Families.FirstOrDefault(n => !read.Models.ContainsKey(n)) is { } missing)
        { problems.Add($"review.models has no model for {missing}, so review.consumer is off"); }
        return (problems.Count == 0 ? read : Default, problems);
    }
}

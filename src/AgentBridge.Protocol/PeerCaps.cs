using System.Text.Json;

namespace AgentBridge.Protocol;

// What a host says in hello that it answers (docs/protocol/roster.md, #9133). The relay keeps only these names, for hosts only,
// and repeats them in presence; a reader keeps only these names too. Absent means none: an older host or relay says nothing.
public static class PeerCaps
{
    // Answers a lite receipt probe (agent-lite.md "Receipt lookup") instead of dropping the link on an unknown frame.
    public const string Receipt = "receipt";
    public const int MaxListed = 8;
    public static readonly IReadOnlyList<string> Host = [Receipt];
    static readonly string[] Known = [Receipt];

    // Only the first MaxListed entries are looked at; unknown names and non-strings are dropped. Null when none is left.
    public static IReadOnlyList<string>? Clean(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Array) { return null; }
        var kept = new List<string>();
        foreach (var item in e.EnumerateArray().Take(MaxListed))
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name && Known.Contains(name, StringComparer.Ordinal)
                && !kept.Contains(name, StringComparer.Ordinal)) { kept.Add(name); }
        }
        return kept.Count == 0 ? null : kept;
    }

    public static bool Has(IReadOnlyList<string>? caps, string cap) => caps is not null && caps.Contains(cap, StringComparer.Ordinal);
}

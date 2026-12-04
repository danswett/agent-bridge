using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class DispatchHoldPlanCommand
{
    internal const string Usage = """
          dispatch-hold-plan --snapshot FILE
              Offline, hypothetical/non-authoritative policy query only; no assignment or launch.
              JSON: {"candidates":[],"inFlight":[],"reviewerFreeSlots":{"Claude":1,"OpenAI":1}}
              Both arrays must be complete. Every member needs labels (strings or {"name":"..."}
              objects) and a normalized boolean sensitive, even when labelled sensitive.
              Labels, group keys, member fields and reviewer-family keys are case-insensitive.
              Unknown snapshots exit 2/HOLD (Fleet issue 1462); explicit empty arrays are known.
              Missing/invalid slots refuse sensitive items only; a valid query exits 0 even
              when hypothetical decisions refuse items. Output never grants dispatch authority.

        """;

    sealed record Item(JsonElement Issue, string[] Labels, bool Sensitive);

    [QualityCommand("dispatch-hold-plan", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args.ToArray(), output);

    public static int Run(string[] args, TextWriter output)
    {
        try
        {
            if (args is ["--help"] or ["-h"])
            {
                output.WriteLine(Usage);
                return 0;
            }
            if (args is not ["--snapshot", var path] || string.IsNullOrWhiteSpace(path) ||
                path.StartsWith("--", StringComparison.Ordinal))
                throw new FormatException("Expected dispatch-hold-plan --snapshot FILE.");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException("Expected a complete snapshot object.");
            // Validate BOTH collections before producing any allows; unlike legacy missing-label
            // behavior, unknown evidence is HOLD: https://github.com/danswett/slipgates-fleet/issues/1462.
            var candidates = ReadItems(root, "candidates");
            var inFlight = ReadItems(root, "inFlight");
            var slotFields = Fields(root, "reviewerFreeSlots");
            var slots = slotFields.Length == 1 ? slotFields[0].Value : default;
            var groups = new HashSet<string>(inFlight.SelectMany(i => i.Labels).Where(IsGroup), StringComparer.OrdinalIgnoreCase);
            long reserved = 0;
            var decisions = new List<object>();
            foreach (var item in candidates)
            {
                var itemGroups = item.Labels.Where(IsGroup).ToArray();
                var sensitive = item.Sensitive || item.Labels.Contains("sensitive", StringComparer.OrdinalIgnoreCase);
                string? reason = null;
                if (item.Labels.Contains("hold", StringComparer.OrdinalIgnoreCase))
                    reason = "hold label: never dispatch";
                else
                {
                    var busy = itemGroups.Where(groups.Contains).ToArray();
                    if (busy.Length > 0)
                        reason = "group already in flight: " + string.Join(", ", busy);
                    else if (sensitive)
                    {
                        foreach (var family in new[] { "Claude", "OpenAI" })
                        {
                            if (!TrySlots(slots, family, out var free))
                                reason = $"reviewer slots unknown or invalid for {family}";
                            else if (free <= reserved)
                                reason = $"no free reviewer slot for {family}";
                            if (reason is not null) break;
                        }
                    }
                }
                if (reason is null)
                {
                    groups.UnionWith(itemGroups);
                    if (sensitive) reserved++;
                }
                decisions.Add(new { issue = item.Issue, allowed = reason is null, reason, sensitive });
            }
            output.WriteLine(JsonSerializer.Serialize(new { hypothetical = true, authoritative = false, decisions }));
            return 0;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException or IOException or
            UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            var reason = e is FormatException ? e.Message : "Invalid arguments or unreadable snapshot JSON.";
            output.WriteLine(JsonSerializer.Serialize(new { hypothetical = true, authoritative = false, status = "HOLD", reason }));
            return 2;
        }
    }

    static bool IsGroup(string label) => Regex.IsMatch(label, "^group:.+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static Item[] ReadItems(JsonElement root, string name)
    {
        var collection = Field(root, name);
        if (collection.ValueKind != JsonValueKind.Array)
            throw new FormatException("Both candidates and inFlight must be explicit complete arrays (Fleet 1462).");
        var items = new List<Item>();
        foreach (var issue in collection.EnumerateArray())
        {
            if (issue.ValueKind != JsonValueKind.Object)
                throw new FormatException("Every snapshot member must be an object with known labels and sensitivity.");
            var labels = Field(issue, "labels");
            var sensitive = Field(issue, "sensitive");
            if (labels.ValueKind != JsonValueKind.Array || sensitive.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new FormatException("Every member needs explicit labels and normalized boolean sensitivity (Fleet 1462).");
            var names = new List<string>();
            foreach (var label in labels.EnumerateArray())
            {
                var value = label.ValueKind == JsonValueKind.Object ? Field(label, "name") : label;
                if (value.ValueKind != JsonValueKind.String)
                    throw new FormatException("Every label must be a string or an object with a string name.");
                names.Add(value.GetString()!);
            }
            items.Add(new(issue, names.ToArray(), sensitive.GetBoolean()));
        }
        return items.ToArray();
    }

    static JsonElement Field(JsonElement obj, string name)
    {
        var matches = Fields(obj, name);
        if (matches.Length > 1)
            throw new FormatException("Snapshot fields must not be duplicated, including case variants.");
        return matches.Length == 1 ? matches[0].Value : default;
    }

    static JsonProperty[] Fields(JsonElement obj, string name) =>
        obj.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();

    static bool TrySlots(JsonElement slots, string family, out long free)
    {
        free = 0;
        if (slots.ValueKind != JsonValueKind.Object) return false;
        var matches = Fields(slots, family);
        return matches.Length == 1 && matches[0].Value.ValueKind == JsonValueKind.Number &&
            matches[0].Value.TryGetInt64(out free) && free >= 0;
    }
}

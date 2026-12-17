using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality;

static class Arm64Waiver
{
    const string Usage = "  arm64-waiver --needs FILE --jobs FILE --out FILE [--summary FILE] [--setting VALUE] [--now ISO-8601]";
    internal static readonly string[] Waivable = ["app (win-arm64)", "app-installer (win-arm64)", "product (windows-11-arm)"];
    static JsonElement Property(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object
        ? item.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value : default;
    static bool Null(JsonElement item) => item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
    static string? Text(JsonElement item) => Null(item) ? null : item.GetString();
    static string? Name(JsonElement job) => Text(Property(job, "name"));
    static string? Conclusion(JsonElement job) => Text(Property(job, "conclusion"));
    static bool Waived(JsonElement job) => Conclusion(job) == "failure" && Waivable.Contains(Name(job), StringComparer.Ordinal);
    static string Describe(IEnumerable<JsonElement> jobs) => string.Join(", ", jobs.Select(j => $"{Name(j)} ({Conclusion(j)})"));

    [QualityCommand("arm64-waiver", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not ("--needs" or "--jobs" or "--out" or "--summary" or "--setting" or "--now") ||
                i + 1 == args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException("arm64-waiver: invalid options.");
        }
        string Need(string key) => options.GetValueOrDefault(key) ?? throw new ArgumentException($"arm64-waiver needs {key} FILE.");
        var needsFile = Need("--needs"); var jobsFile = Need("--jobs"); var outFile = Need("--out");
        if (options.TryGetValue("--now", out var now)) { _ = DateTimeOffset.Parse(now, CultureInfo.InvariantCulture); }
        var ids = new List<string>();
        var lines = new List<string>();
        try
        {
            using var needs = JsonDocument.Parse(File.ReadAllText(needsFile));
            using var pages = JsonDocument.Parse(File.ReadAllText(jobsFile));
            var list = pages.RootElement.ValueKind == JsonValueKind.Array ? pages.RootElement.EnumerateArray().ToArray() : [pages.RootElement];
            var jobs = new List<JsonElement>();
            foreach (var page in list)
            {
                var items = Property(page, "jobs");
                if (items.ValueKind != JsonValueKind.Array || Null(Property(page, "total_count")))
                    throw new FormatException("unexpected shape from the jobs API");
                jobs.AddRange(items.EnumerateArray());
            }
            var total = list.Length == 0 ? default : Property(list[0], "total_count");
            if (list.Length == 0 || Convert.ToInt32(total.ValueKind == JsonValueKind.Number ? (object)total.GetDouble() : total.ToString(), CultureInfo.InvariantCulture) != jobs.Count)
                throw new FormatException("the jobs API list is incomplete");
            foreach (var job in jobs)
                if (Property(job, "name").ValueKind != JsonValueKind.String ||
                    (!Null(Property(job, "conclusion")) && Property(job, "conclusion").ValueKind != JsonValueKind.String))
                    throw new FormatException("unexpected shape from the jobs API");
            var stray = jobs.Where(j => Conclusion(j) is not (null or "success" or "skipped" or "neutral") && !Waived(j)).ToArray();
            if (stray.Length > 0) { lines.Add("Nothing waived, other jobs did not succeed: " + Describe(stray)); }
            else
            {
                foreach (var need in needs.RootElement.ValueKind == JsonValueKind.Object ? needs.RootElement.EnumerateObject().ToArray() : [])
                {
                    var result = Property(need.Value, "result");
                    if (result.ValueKind != JsonValueKind.String || result.GetString() != "failure") { continue; }
                    var siblings = jobs.Where(j => Name(j)!.StartsWith(need.Name + " (", StringComparison.Ordinal)).ToArray();
                    var hits = siblings.Where(Waived).ToArray();
                    if (hits.Length == 0) { continue; }
                    var unpassed = siblings.Where(j => Conclusion(j) != "success" && !Waived(j)).ToArray();
                    if (unpassed.Length > 0)
                    {
                        lines.Add($"Not waived, {need.Name} has legs that did not succeed: " + Describe(unpassed));
                        continue;
                    }
                    ids.Add(need.Name);
                    foreach (var hit in hits) { lines.Add($"Waived: {Name(hit)} {Text(Property(hit, "html_url"))}"); }
                }
                if (ids.Count == 0) { lines.Add("No failed Arm64 leg to waive."); }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException or OverflowException)
        {
            ids.Clear();
            lines.Add("Nothing waived, failing closed: " + e.Message);
        }
        File.WriteAllText(outFile, JsonSerializer.Serialize(ids) + Environment.NewLine);
        if (ids.Count > 0)
        {
            lines.Add("The waiver is permanent (owner, #2454); the Arm64 jobs still run and stay red.");
            foreach (var line in lines.Where(l => l.StartsWith("Waived:", StringComparison.Ordinal)))
                output.WriteLine("::warning title=quality-gate win-arm64 waiver::" + line);
        }
        foreach (var line in lines) { output.WriteLine(line); }
        if (options.TryGetValue("--summary", out var summary) && summary.Length > 0)
            File.AppendAllLines(summary, new[] { "### quality-gate: win-arm64 waiver (#2564)" }.Concat(lines.Select(l => "- " + l)));
        return 0;
    }
}

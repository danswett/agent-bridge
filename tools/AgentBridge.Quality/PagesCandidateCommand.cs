using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal static class PagesCandidateCommand
{
    const string Usage = """
          pages-candidate --input FILE --manifest FILE
              Offline Pages candidate from {runs:[...],full:{SHA:run-or-null}} and pages-jobs.json.
              JSON: sha, jobs, reason, lookup. A non-null lookup requests that SHA's FULL jobs;
              add the run (or null if absent) to full and evaluate again. Exit 2 refuses input.
        """;
    static readonly StringComparer Comparer = StringComparer.InvariantCultureIgnoreCase;
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    sealed record Decision(string Sha, JsonElement[] Jobs, string Reason, string? Lookup = null);

    [QualityCommand("pages-candidate", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
                if (args[i] is not ("--input" or "--manifest") || i + 1 == args.Count ||
                    args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[i], args[++i]))
                    throw new ArgumentException();
            if (options.Count != 2) throw new ArgumentException();
            using var input = Read(options["--input"]);
            using var manifest = Read(options["--manifest"]);
            output.WriteLine(JsonSerializer.Serialize(Evaluate(input.RootElement, manifest.RootElement), Json));
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or JsonException or IOException or
            UnauthorizedAccessException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            output.WriteLine("pages-candidate: invalid arguments, snapshot or manifest; selection undetermined.");
            return 2;
        }
    }

    static JsonDocument Read(string path) =>
        JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { AllowDuplicateProperties = false });

    static Decision Evaluate(JsonElement snapshot, JsonElement manifest)
    {
        var entries = manifest.EnumerateArray().ToArray();
        if (entries.Length == 0) throw new FormatException();
        string[] Names(JsonElement array) => array.EnumerateArray()
            .Select(n => n.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(n.GetString())
                ? n.GetString()! : throw new FormatException()).ToArray();
        var families = entries[0].ValueKind == JsonValueKind.String
            ? new List<string[]> { Names(manifest) } : entries.Select(Names).ToList();
        if (families.Any(f => f.Length == 0)) throw new FormatException();
        families.Add([.. families[0].Where(n => !n.StartsWith("product (ubuntu-latest,", StringComparison.InvariantCultureIgnoreCase)),
            "product (ubuntu-latest)"]);
        var required = families.SelectMany(f => f).ToHashSet(Comparer);
        JsonElement[] Named(JsonElement run) => run.GetProperty("jobs").EnumerateArray().Where(job =>
            required.Contains(Text(job, "name")) ||
            Text(job, "name").StartsWith("pwa-ui", StringComparison.InvariantCultureIgnoreCase) ||
            Text(job, "name").StartsWith("product (ubuntu-latest", StringComparison.InvariantCultureIgnoreCase)).ToArray();
        bool Complete(JsonElement[] jobs) => families.Count(f => f.Length == jobs.Length &&
            f.Order(Comparer).SequenceEqual(jobs.Select(j => Text(j, "name")).Order(Comparer), Comparer)) == 1;
        var full = snapshot.TryGetProperty("full", out var value)
            ? value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, Comparer) : new(Comparer);
        var latest = snapshot.GetProperty("runs").EnumerateArray().OrderByDescending(Number)
            .GroupBy(run => Text(run, "head_sha"), Comparer).Select(group => group.First()).OrderByDescending(Number);
        foreach (var run in latest)
        {
            var sha = Text(run, "head_sha");
            if (!Comparer.Equals(Text(run, "event"), "push") || !Comparer.Equals(Text(run, "head_branch"), "main") ||
                !Regex.IsMatch(sha, "^[0-9a-f]{40}$", RegexOptions.IgnoreCase))
                continue;
            bool Passed(JsonElement job) => Comparer.Equals(Text(job, "head_sha"), sha) &&
                Comparer.Equals(Text(job, "status"), "completed") && Comparer.Equals(Text(job, "conclusion"), "success");
            var jobs = Named(run);
            JsonElement[] laneJobs = [];
            if (!Complete(jobs) && jobs.All(Passed))
            {
                if (!full.TryGetValue(sha, out var lane))
                    return new("", [], "full-lookup-required", sha);
                if (lane.ValueKind != JsonValueKind.Null) laneJobs = Named(lane);
            }
            // release-full-run found the FULL run by the commit its title names; its jobs carry its head_sha, main's tip when it started.
            var laneSha = laneJobs.Select(j => Text(j, "head_sha")).FirstOrDefault() ?? "";
            if (Complete([.. jobs, .. laneJobs]) && jobs.All(Passed) && (laneJobs.Length == 0 || Regex.IsMatch(laneSha, "^[0-9a-f]{40}$", RegexOptions.IgnoreCase)) &&
                laneJobs.All(j => Comparer.Equals(Text(j, "head_sha"), laneSha) &&
                    Comparer.Equals(Text(j, "status"), "completed") && Comparer.Equals(Text(j, "conclusion"), "success")))
                return new(sha, [.. jobs, .. laneJobs], "named-jobs-success");
        }
        return new("", [], "named-jobs-not-success");
    }

    static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    static long Number(JsonElement run) => run.GetProperty("run_number").GetInt64();
}

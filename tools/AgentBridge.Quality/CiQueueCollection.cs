using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static AgentBridge.Quality.CiSpeedCommand;

namespace AgentBridge.Quality;

static class CiQueueCollection
{
    internal static string Read(IReadOnlyList<string> args, Func<IReadOnlyList<string>, string>? read)
    {
        const string expected = "Expected ci-queue --snapshot FILE or --repository OWNER/REPO --from TIME --until TIME [--capacity FILE].";
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--repository" or "--from" or "--until" or "--capacity")
                || i + 1 == args.Count || string.IsNullOrWhiteSpace(args[i + 1])
                || args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException(expected);
        if (!options.TryGetValue("--repository", out var repo)
            || !Regex.IsMatch(repo, @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]*/[A-Za-z0-9_-][A-Za-z0-9_.-]*\z")
            || !options.ContainsKey("--from") || !options.ContainsKey("--until"))
            throw new ArgumentException(expected);
        var clocks = JsonSerializer.SerializeToElement(new { from = options["--from"], until = options["--until"] });
        DateTimeOffset from, until;
        try { from = Clock(clocks, "from", true)!.Value; until = Clock(clocks, "until", true)!.Value; }
        catch (FormatException e) { throw new ArgumentException(expected, e); }
        if (until <= from) throw new ArgumentException("The run window must have from < until.");
        var capacity = options.TryGetValue("--capacity", out var file)
            ? Parse(ReadSnapshot(file, "hosted capacity")) as JsonArray
                ?? throw new FormatException("Hosted capacity must be an array.")
            : new JsonArray();
        read ??= Execute;

        JsonArray Pages(string path, string key)
        {
            var pages = Parse(read(["api", "--method", "GET", "--paginate", "--slurp", path])) as JsonArray;
            if (pages is null || pages.Count == 0) throw new FormatException("Missing paginated queue evidence.");
            var items = new JsonArray();
            var ids = new HashSet<long>();
            int? total = null;
            foreach (var page in pages)
            {
                var count = page?["total_count"]?.GetValue<int>();
                if (count is null or < 0 || total is not null && count != total
                    || page?[key] is not JsonArray entries)
                    throw new FormatException("Incomplete or changing queue page counts.");
                total = count;
                foreach (var entry in entries)
                {
                    if (entry is not JsonObject || !ids.Add(Positive(entry, "id")))
                        throw new FormatException("Queue evidence IDs must be unique.");
                    items.Add(entry.DeepClone());
                }
            }
            if (items.Count != total) throw new FormatException("Truncated queue evidence; narrow the run window.");
            return items;
        }

        var window = Uri.EscapeDataString($"{from.UtcDateTime:O}..{until.UtcDateTime:O}");
        var runs = Pages($"repos/{repo}/actions/workflows/ci.yml/runs?created={window}&per_page=100", "workflow_runs");
        var selected = new JsonArray();
        var jobIds = new HashSet<long>();
        foreach (var run in runs)
        {
            var fields = JsonSerializer.SerializeToElement(run);
            var created = Clock(fields, "created_at", true)!.Value;
            var kind = Text(fields, "event", true);
            if (created < from || created >= until || Text(fields, "path", true) is not ("ci.yml" or ".github/workflows/ci.yml")
                || !(kind == "pull_request" || kind == "push" && Text(fields, "head_branch", true) == "main")) continue;
            if (Text(fields, "status", true) != "completed")
                throw new FormatException("Selected runs must be completed before measuring their queues.");
            var id = Positive(run!, "id");
            var attempts = Positive(run!, "run_attempt");
            if (attempts > 100) throw new FormatException("Queue collection supports at most 100 attempts per run.");
            var jobs = new JsonArray();
            for (var attempt = 1; attempt <= attempts; attempt++)
                foreach (var job in Pages($"repos/{repo}/actions/runs/{id}/attempts/{attempt}/jobs?per_page=100", "jobs"))
                {
                    if (job?["status"]?.GetValue<string>() != "completed"
                        || Positive(job!, "run_id") != id || Positive(job!, "run_attempt") != attempt
                        || !jobIds.Add(Positive(job!, "id")))
                        throw new FormatException("Job status or run/attempt provenance is incomplete or inconsistent.");
                    jobs.Add(job!.DeepClone());
                }
            var copy = run!.DeepClone();
            copy["jobs"] = jobs;
            copy["jobs_total_count"] = jobs.Count;
            selected.Add(copy);
        }
        return new JsonObject
        {
            ["from"] = options["--from"],
            ["until"] = options["--until"],
            ["total_count"] = selected.Count,
            ["workflow_runs"] = selected,
            ["hosted_capacity"] = capacity
        }.ToJsonString();
    }

    static JsonNode? Parse(string text) => JsonNode.Parse(text,
        documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });

    static long Positive(JsonNode node, string key) => node[key] is JsonValue value
        && value.TryGetValue<long>(out var number) && number > 0 ? number
        : throw new FormatException($"{key} must be a positive integer.");

    static string Execute(IReadOnlyList<string> args)
    {
        var result = GhCli.RunProcess(args, null);
        if (result.Exit != 0) throw new IOException($"CI queue GitHub read failed ({result.Exit}); no report produced.");
        return result.Out;
    }
}

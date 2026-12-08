using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class CiWasteCommand
{
    internal const string Usage = "  ci-waste --runs-file FILE [--limit N]\n      Report offline workflow_runs waste (1-60 runs, default 60); optional jobs must be complete.";
    static readonly Regex LongJob = new(@"^(pwa-ui \(chromium(?: [1-9]\d*/[1-9]\d*)?\)|app(?:-installer)?(?: \([^)]+\))?)$", RegexOptions.IgnoreCase);
    sealed record Run(JsonObject Data, DateTimeOffset Created, DateTimeOffset Finish, int[] Prs);
    static string Text(JsonNode? node) => node?.ToString() ?? "";
    static bool Is(JsonNode? node, string value) => Text(node).Equals(value, StringComparison.OrdinalIgnoreCase);
    static DateTimeOffset Stamp(JsonNode? node) => DateTimeOffset.Parse(Text(node), CultureInfo.InvariantCulture);

    [QualityCommand("ci-waste", Usage)]
    internal static int RunCommand(IReadOnlyList<string> args, TextWriter output)
    {
        string? file = null;
        var limit = 60;
        for (var i = 0; i < args.Count; i++)
        {
            var option = args[i];
            if (i + 1 >= args.Count) throw new ArgumentException($"Missing value for '{option}'.\n{Usage}");
            var value = args[++i];
            if (option.Equals("--runs-file", StringComparison.OrdinalIgnoreCase) || option.Equals("-RunsFile", StringComparison.OrdinalIgnoreCase)) file = value;
            else if (option.Equals("--limit", StringComparison.OrdinalIgnoreCase) || option.Equals("-Limit", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(value, out limit) || limit is < 1 or > 60) throw new ArgumentException("Limit must be between 1 and 60.");
            }
            else throw new ArgumentException($"Unexpected argument '{option}'.\n{Usage}");
        }
        if (string.IsNullOrWhiteSpace(file)) throw new ArgumentException($"--runs-file is required.\n{Usage}");
        try { output.WriteLine(Report(JsonNode.Parse(File.ReadAllText(file)), limit).ToJsonString(new JsonSerializerOptions { WriteIndented = true })); }
        catch (JsonException e) { throw new FormatException("Invalid CI-waste snapshot JSON.", e); }
        return 0;
    }

    internal static JsonObject Report(JsonNode? snapshot, int limit)
    {
        if (snapshot is not JsonObject root || root["workflow_runs"] is not JsonArray source)
            throw new FormatException("Expected an object with a workflow_runs array.");
        var runs = source.Select(n => n as JsonObject ?? throw new FormatException("Run must be an object."))
            .Where(r => Is(r["event"], "pull_request")).OrderByDescending(r => Stamp(r["created_at"])).Take(limit).Select(r =>
            {
                foreach (var field in new[] { "id", "run_attempt", "head_sha", "created_at", "status" })
                    if (string.IsNullOrWhiteSpace(Text(r[field]))) throw new FormatException($"Run is missing {field}.");
                var prs = r["pull_requests"] is null ? [] : (r["pull_requests"] as JsonArray
                    ?? throw new FormatException("pull_requests must be an array.")).Select(p =>
                    {
                        if (!int.TryParse(Text(p is JsonObject pr ? pr["number"] : p), out var number) || number < 1)
                            throw new FormatException("PR numbers must be positive.");
                        return number;
                    }).ToArray();
                return new Run(r, Stamp(r["created_at"]), Is(r["status"], "completed") ? Stamp(r["updated_at"]) : DateTimeOffset.MaxValue, prs);
            }).ToArray();
        var rows = new JsonArray();
        var burns = new JsonArray();
        foreach (var run in runs)
        {
            var r = run.Data;
            var later = runs.Where(n => n.Created > run.Created && !Is(n.Data["head_sha"], Text(r["head_sha"])) && n.Prs.Intersect(run.Prs).Any()).ToArray();
            var superseded = later.Any(n => n.Created < run.Finish);
            var cancelled = Is(r["conclusion"], "cancelled");
            if (r["jobs"] is not null and not JsonArray) throw new FormatException("jobs must be a complete array or null.");
            var longJobs = new JsonArray();
            foreach (var item in r["jobs"] as JsonArray ?? [])
            {
                if (item is not JsonObject job) throw new FormatException("Job evidence must be an object.");
                foreach (var field in new[] { "name", "status", "conclusion", "started_at" })
                    if (!job.ContainsKey(field)) throw new FormatException($"Job evidence is missing {field}.");
                if (LongJob.IsMatch(Text(job["name"])) && (Is(job["status"], "in_progress") || Is(job["status"], "completed"))
                    && !Is(job["conclusion"], "skipped") && !string.IsNullOrWhiteSpace(Text(job["started_at"])))
                {
                    _ = Stamp(job["started_at"]);
                    longJobs.Add(job["name"]!.DeepClone());
                    if (cancelled || superseded) burns.Add(new JsonObject { ["runId"] = r["id"]!.DeepClone(), ["attempt"] = r["run_attempt"]!.DeepClone(), ["name"] = job["name"]!.DeepClone() });
                }
            }
            if (r["plan"] is not null and not JsonObject) throw new FormatException("plan must be an object or null.");
            var plan = r["plan"] as JsonObject;
            var planKnown = plan?["changed_files"] is not null && plan["long_jobs"] is not null;
            if (planKnown && (plan!["changed_files"] is not JsonArray || plan["long_jobs"] is not JsonArray))
                throw new FormatException("plan.changed_files and plan.long_jobs must be arrays or absent.");
            rows.Add(new JsonObject
            {
                ["id"] = r["id"]!.DeepClone(), ["attempt"] = r["run_attempt"]!.DeepClone(), ["headSha"] = r["head_sha"]!.DeepClone(),
                ["prs"] = JsonSerializer.SerializeToNode(run.Prs), ["cancelled"] = cancelled, ["supersededObserved"] = superseded,
                ["failedThenReplacedObserved"] = Is(r["conclusion"], "failure") && later.Any(n => n.Created >= run.Finish),
                ["wastedObserved"] = cancelled || superseded, ["jobsKnown"] = r["jobs"] is not null, ["longJobs"] = longJobs,
                ["planKnown"] = planKnown, ["noLongJob"] = planKnown && ((JsonArray)plan!["long_jobs"]!).Count == 0,
                ["changedFiles"] = planKnown ? plan!["changed_files"]!.DeepClone() : null,
                ["pushKey"] = $"{string.Join(',', run.Prs.Order())}/{Text(r["head_sha"])}"
            });
        }
        int Count(string key, bool value = true) => rows.Count(r => r![key]!.GetValue<bool>() == value);
        var unknownPr = runs.Count(r => r.Prs.Length == 0);
        var unknownJobs = Count("jobsKnown", false);
        var unknownPlan = Count("planKnown", false);
        var pushes = new JsonArray(rows.Where(r => r!["noLongJob"]!.GetValue<bool>())
            .GroupBy(r => Text(r!["pushKey"]), StringComparer.CurrentCultureIgnoreCase).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => (JsonNode)new JsonObject { ["headSha"] = g.First()!["headSha"]!.DeepClone(),
                ["prs"] = g.First()!["prs"]!.DeepClone(), ["changedFiles"] = g.First()!["changedFiles"]!.DeepClone() }).ToArray());
        return new JsonObject
        {
            ["sampledRuns"] = runs.Length, ["requestedRuns"] = limit,
            ["limitations"] = new JsonArray("Supersession is a within-snapshot proxy using updated_at, not job-finish proof.",
                "Counts with missing PR associations are observed signals, not complete waste totals.",
                "head_sha is compared as supplied; retained snapshots may contain prefixes.",
                "Only supplied run attempts are measured; earlier attempts are not reconstructed.",
                "Job burn covers observed wasted runs only; UNKNOWN evidence is never an observed zero."),
            ["waste"] = new JsonObject { ["status"] = unknownPr > 0 ? "PARTIAL" : "PROXY", ["cancelled"] = Count("cancelled"),
                ["supersededObserved"] = Count("supersededObserved"), ["failedThenReplacedObserved"] = Count("failedThenReplacedObserved"),
                ["observedWastedRuns"] = Count("wastedObserved"), ["unknownPrRuns"] = unknownPr },
            ["longJobs"] = new JsonObject { ["status"] = unknownJobs > 0 ? "UNKNOWN" : "KNOWN", ["unknownRuns"] = unknownJobs, ["burnedInObservedWaste"] = burns },
            ["noLongJobPushes"] = new JsonObject { ["status"] = unknownPlan > 0 ? "UNKNOWN" : "KNOWN", ["unknownRuns"] = unknownPlan, ["observed"] = pushes },
            ["runs"] = rows
        };
    }
}

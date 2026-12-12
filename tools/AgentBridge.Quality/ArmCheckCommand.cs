using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ArmCheckCommand
{
    internal const string Usage = """
          arm-check --pr-json FILE --repo DIR
              Offline decision only: may this pull request be armed for squash auto-merge? Reads a
              GraphQL PR snapshot and DIR's quality/merge-rule.yml and ruleset-main.json. Prints
              "arm: yes head=<oid>" (exit 0) or one "arm: no reason=<code>" line per refusal
              (exit 1); 2 = usage or unreadable input. Never arms, merges or calls GitHub.
        """;

    [QualityCommand("arm-check", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    public static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--pr-json" or "--repo"; i += 2)
            options.TryAdd(args[i], args[i + 1]);
        if (args.Count != 4 || options.Count != 2)
        {
            output.WriteLine("arm-check: usage: arm-check --pr-json FILE --repo DIR");
            return 2;
        }
        MergeRuleConfig config;
        (string Context, long App)[] required;
        JsonDocument snapshot;
        try
        {
            config = MergeRuleConfig.Load(Path.Combine(options["--repo"], "quality", "merge-rule.yml"));
            using (var ruleset = JsonDocument.Parse(File.ReadAllText(Path.Combine(options["--repo"], "quality", "ruleset-main.json"))))
                required = ruleset.RootElement.GetProperty("rules").EnumerateArray()
                    .Where(r => r.GetProperty("type").GetString() == "required_status_checks")
                    .SelectMany(r => r.GetProperty("parameters").GetProperty("required_status_checks").EnumerateArray())
                    .Select(c => (c.GetProperty("context").GetString() ?? "", c.GetProperty("integration_id").GetInt64()))
                    .Append((MergeRule.StatusContext, 0L)).DistinctBy(c => c.Item1).ToArray();
            snapshot = JsonDocument.Parse(File.ReadAllText(options["--pr-json"]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException
            or FormatException or KeyNotFoundException or InvalidOperationException or YamlDotNet.Core.YamlException)
        {
            output.WriteLine($"arm-check: cannot read the snapshot, merge-rule.yml or ruleset-main.json ({e.GetType().Name}).");
            return 2;
        }
        using (snapshot)
        {
            var root = snapshot.RootElement;
            if (root.TryGetProperty("data", out var data))
                root = data.GetProperty("repository").GetProperty("pullRequest");
            List<string> no;
            var head = "";
            try { no = Judge(config, required, root, out head); }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or JsonException)
            {
                no = [$"incomplete the snapshot lacks a field the decision needs ({e.GetType().Name})"];
            }
            // Part 1 of 2: guards 1, 2, 4 and 7 (closing references, receipts, size, the model pair)
            // are not enforced yet, so no verdict can authorize arming until part 2 removes this.
            no.Add($"incomplete-guards head={head}: guards 1, 2, 4 and 7 are not yet enforced");
            if (no.Count == 0)
            {
                output.WriteLine($"arm: yes head={head}");
                return 0;
            }
            foreach (var reason in no)
                output.WriteLine($"arm: no reason={MergeRule.Printable(reason)}");
            return 1;
        }
    }

    static List<string> Judge(MergeRuleConfig config, (string Context, long App)[] required, JsonElement json, out string head)
    {
        var pr = MergeRuleCommand.ParseFacts(json, config);
        head = pr.HeadSha;
        var no = new List<string>();
        var commit = json.GetProperty("commits").GetProperty("nodes")[0].GetProperty("commit");
        var suites = commit.GetProperty("checkSuites");
        var threads = json.GetProperty("reviewThreads");
        var files = json.GetProperty("files");
        var closing = json.GetProperty("closingIssuesReferences");

        // Completeness: every collection the decision reads says it is whole (totalCount equals what
        // was returned), every thread carries its first comment, and merge-rule's parser read it all.
        if (!Regex.IsMatch(head, @"\A[0-9a-f]{40}\z") || commit.GetProperty("oid").GetString() != head
            || commit.GetProperty("status").GetProperty("contexts").ValueKind != JsonValueKind.Array
            || !pr.FullyRead || !pr.LabelsComplete || pr.Checks.Any(c => c.Detail?.Contains("than the rule reads", StringComparison.Ordinal) == true)
            || new[] { json.GetProperty("labels"), threads, files, closing, suites }
                .Concat(suites.GetProperty("nodes").EnumerateArray().Select(s => s.GetProperty("checkRuns"))).Any(c => !Complete(c))
            || threads.GetProperty("nodes").EnumerateArray().Any(t => t.GetProperty("comments").GetProperty("nodes").GetArrayLength() == 0))
            no.Add($"incomplete the snapshot of {head} is not provably whole");

        // Guard 0: an open, ready, same-repository pull request into main whose required checks are
        // green on the head from their ruleset integration: merge-rule as its App's status (the
        // configured status_poster), every other check as a check run of that integration's suite.
        if (pr.State != "OPEN") no.Add($"not-open state={pr.State}");
        if (pr.IsDraft) no.Add("draft");
        if (json.GetProperty("isCrossRepository").GetBoolean()) no.Add("fork");
        if (pr.BaseRef != config.Base) no.Add($"base {pr.BaseRef} is not {config.Base}");
        foreach (var (context, app) in required)
        {
            var green = context == MergeRule.StatusContext
                ? pr.Statuses.Where(s => s.Context == context && s.Creator == config.StatusPoster)
                    .OrderByDescending(s => s.CreatedAt).FirstOrDefault()?.State == "success"
                : suites.GetProperty("nodes").EnumerateArray()
                    .Where(s => s.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.Object
                        && a.TryGetProperty("databaseId", out var id) && id.GetInt64() == app)
                    .SelectMany(s => s.GetProperty("checkRuns").GetProperty("nodes").EnumerateArray())
                    .Where(r => r.GetProperty("name").GetString() == context)
                    .OrderByDescending(r => r.GetProperty("databaseId").GetInt64()).FirstOrDefault() is { ValueKind: JsonValueKind.Object } run
                    && run.GetProperty("status").GetString() == "COMPLETED" && run.GetProperty("conclusion").GetString() == "SUCCESS";
            if (!green)
                no.Add($"{(context == MergeRule.StatusContext ? context : "required-check")} {context} is not success on {head}");
        }

        // Guard 5: merge-rule's hold labels.
        foreach (var label in pr.Labels.Where(l => config.HoldLabels.Contains(l, StringComparer.OrdinalIgnoreCase)))
            no.Add($"hold label '{label}'");

        // Guard 3: no new PowerShell: an added or copied script, a rename into .ps1, or added .ps1
        // lines. A rename or copy that doesn't name its previous path refuses.
        var changed = files.GetProperty("nodes").EnumerateArray().Select(f => (Path: f.GetProperty("path").GetString() ?? "",
            Added: f.GetProperty("additions").GetInt64(), Deleted: f.GetProperty("deletions").GetInt64(),
            Change: f.GetProperty("changeType").GetString() ?? "",
            Previous: f.TryGetProperty("previousPath", out var old) && old.ValueKind == JsonValueKind.String ? old.GetString() : null)).ToList();
        if (changed.Count == 0 || changed.Any(f => f.Change is "RENAMED" or "COPIED" && string.IsNullOrEmpty(f.Previous)))
            no.Add("incomplete the file list is empty or a rename lacks its previous path");
        static bool Ps1(string? path) => path?.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) == true;
        foreach (var f in changed.Where(f => Ps1(f.Path) && (f.Added > 0 || f.Change is "ADDED" or "COPIED"
            || (f.Change == "RENAMED" && !Ps1(f.Previous)))))
            no.Add($"ps1 {MergeRule.Printable(f.Path)} {f.Change.ToLowerInvariant()} +{f.Added}");
        return no;
    }

    static bool Complete(JsonElement connection) => connection.TryGetProperty("totalCount", out var total)
        && total.ValueKind == JsonValueKind.Number && total.GetInt32() == connection.GetProperty("nodes").GetArrayLength();
}

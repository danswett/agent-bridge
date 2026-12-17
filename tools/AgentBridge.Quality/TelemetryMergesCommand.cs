using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class TelemetryMergesCommand
{
    const string Usage = """
          telemetry-merges --repo OWNER/REPO [--days N] [--now ISO8601] [--snapshot FILE]
                           [--pr-kpis] [--lifecycle-kpis]
              Read-only hourly UTC merged-PR telemetry; no Actions reads or PowerShell.
              Snapshots require repository, collection clock, window and completeness provenance.
              --pr-kpis adds merge rates, creation latency and PR-size percentiles; incomplete is null.
              --lifecycle-kpis adds creation-to-ready, ready-to-merge and final-commit latency.
        """;
    const int Limit = 1000;
    const string LifecycleFields = """
        createdAt
        ready: timelineItems(last:1, itemTypes:[READY_FOR_REVIEW_EVENT]) {
          nodes { ... on ReadyForReviewEvent { createdAt } } pageInfo { hasNextPage }
        }
        commits(last:1) { nodes { commit { committedDate } } pageInfo { hasNextPage } }
        """;
    static string Query(bool includeKpis, bool includeLifecycle) => $$"""
        query($search:String!, $cursor:String) {
          search(query:$search, type:ISSUE, first:100, after:$cursor) {
            issueCount pageInfo { hasNextPage endCursor }
            nodes { ... on PullRequest { id mergedAt {{(includeKpis ? "createdAt additions deletions" : "")}}
              {{(includeLifecycle ? LifecycleFields : "")}}
              repository { nameWithOwner } } }
          }
        }
        """;

    [QualityCommand("telemetry-merges", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, IGitHub? github = null,
        DateTimeOffset? observationClock = null)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var includeKpis = false;
        var includeLifecycle = false;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--lifecycle-kpis")
            {
                if (includeLifecycle) throw new ArgumentException("--lifecycle-kpis must be unique.");
                includeLifecycle = true;
                continue;
            }
            if (args[i] == "--pr-kpis")
            {
                if (includeKpis) throw new ArgumentException("--pr-kpis must be unique.");
                includeKpis = true;
                continue;
            }
            if (args[i] is not ("--repo" or "--days" or "--now" or "--snapshot")
                || i + 1 == args.Count || string.IsNullOrWhiteSpace(args[i + 1])
                || args[i + 1].StartsWith("--", StringComparison.Ordinal)
                || !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException("Expected unique telemetry-merges options with values.");
        }
        var repo = options.GetValueOrDefault("--repo") ?? throw new ArgumentException("--repo is required.");
        if (!Regex.IsMatch(repo, @"\A[A-Za-z0-9][A-Za-z0-9-]*/(?!\.{1,2}\z)[A-Za-z0-9_.-]+\z",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            throw new ArgumentException("--repo must be OWNER/REPO.");
        if (!double.TryParse(options.GetValueOrDefault("--days") ?? "2", NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var days) || !double.IsFinite(days) || days <= 0 || days > 366)
            throw new ArgumentException("--days must be positive and no greater than 366.");
        if (options.ContainsKey("--now") && !options.ContainsKey("--snapshot"))
            throw new ArgumentException("--now requires --snapshot; live telemetry uses the collection clock.");
        var now = options.TryGetValue("--now", out var clock)
            ? CiSpeedCommand.Clock(JsonSerializer.SerializeToElement(new { clock }), "clock", true)!.Value.ToUniversalTime()
            : observationClock ?? DateTimeOffset.UtcNow;
        if (days > (now - DateTimeOffset.MinValue).TotalDays)
            throw new ArgumentException("--days exceeds the clock range.");
        try
        {
            using var snapshot = options.TryGetValue("--snapshot", out var file)
                ? JsonDocument.Parse(CiSpeedCommand.ReadSnapshot(file, "merge telemetry"),
                    new JsonDocumentOptions { AllowDuplicateProperties = false })
                : Capture(github ?? GhCli.Instance, repo, days, now, includeKpis, includeLifecycle);
            var root = snapshot.RootElement;
            if (!string.Equals(CiSpeedCommand.Text(root, "repo", true), repo, StringComparison.OrdinalIgnoreCase))
                throw new FormatException("Merge telemetry snapshot names another repository.");
            var stamp = CiSpeedCommand.Clock(root, "generated_at_utc", true)!.Value.ToUniversalTime();
            if (stamp > now || now - stamp > TimeSpan.FromMinutes(5))
                throw new FormatException("Merge telemetry snapshot is stale or future-dated.");
            var window = Field(root, "window_days", JsonValueKind.Number);
            if (!window.TryGetDouble(out var sampledDays) || sampledDays != days
                || days > (stamp - DateTimeOffset.MinValue).TotalDays)
                throw new FormatException("Merge telemetry snapshot does not cover the requested window.");
            var truncated = Boolean(root, "truncated");
            var rows = Field(root, "pull_requests", JsonValueKind.Array);
            if (rows.GetArrayLength() > Limit)
                throw new FormatException("Merge telemetry snapshot exceeds its 1000-PR bound.");
            truncated |= rows.GetArrayLength() == Limit;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var times = new List<DateTimeOffset>();
            var latencies = new List<double>();
            var sizes = new List<double>();
            var lifecycle = new Lifecycle();
            var since = stamp.AddDays(-days);
            foreach (var row in rows.EnumerateArray())
            {
                if (!ids.Add(CiSpeedCommand.Text(row, "id", true)!))
                    throw new FormatException("Merge telemetry snapshot contains duplicate PRs.");
                var merged = CiSpeedCommand.Clock(row, "mergedAt", true)!.Value.ToUniversalTime();
                if (includeLifecycle) lifecycle.Add(row, merged, since, stamp);
                if (includeKpis)
                {
                    var created = CiSpeedCommand.Clock(row, "createdAt", true)!.Value;
                    if (created > merged) throw new FormatException("PR creation must not follow its merge.");
                    var size = (long)LineCount(row, "additions") + LineCount(row, "deletions");
                    if (merged >= since && merged <= stamp)
                    {
                        latencies.Add((merged - created).TotalMinutes);
                        sizes.Add(size);
                    }
                }
                times.Add(merged);
            }
            var inWindow = times.Where(at => at >= since && at <= stamp).ToArray();
            var hourly = inWindow.GroupBy(at => at.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture))
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new { hour_utc = group.Key, merges = group.Count() }).ToArray();
            var report = new Dictionary<string, object?>
            {
                ["generated_at_utc"] = stamp.ToString("o", CultureInfo.InvariantCulture),
                ["window_days"] = days,
                ["repo"] = repo,
                ["truncated"] = truncated,
                ["merges_by_hour"] = hourly
            };
            if (includeKpis)
                report["pr_kpis"] = truncated ? null : new
                {
                    merges = inWindow.Length,
                    merges_per_hour = Math.Round(inWindow.Length / (days * 24), 2),
                    merges_last_24h = days < 1 ? (int?)null : inWindow.Count(at => at >= stamp.AddDays(-1)),
                    best_hour_merges = hourly.Select(hour => hour.merges).DefaultIfEmpty(0).Max(),
                    created_to_merged_min = Percentiles(latencies),
                    pr_size_lines = Percentiles(sizes)
                };
            if (includeLifecycle) report["lifecycle_kpis"] = lifecycle.Report(truncated);
            output.WriteLine(JsonSerializer.Serialize(report));
            return 0;
        }
        catch (JsonException e) { throw new FormatException("Invalid merge telemetry snapshot JSON.", e); }
    }

    static int LineCount(JsonElement row, string name)
    {
        if (!Field(row, name, JsonValueKind.Number).TryGetInt32(out var count) || count < 0)
            throw new FormatException($"{name} must be a nonnegative integer.");
        return count;
    }

    static object Percentiles(List<double> values)
    {
        values.Sort();
        double? At(double p) => values.Count == 0 ? null
            : Math.Round(values[(int)Math.Floor(p * (values.Count - 1))], 1);
        return new { p50 = At(0.5), p90 = At(0.9) };
    }

    sealed class Lifecycle
    {
        readonly List<double> createdToReady = [];
        readonly List<double> readyToMerged = [];
        readonly List<double> headToMerged = [];
        bool complete = true;

        internal void Add(JsonElement row, DateTimeOffset merged, DateTimeOffset since, DateTimeOffset stamp)
        {
            var created = CiSpeedCommand.Clock(row, "createdAt", true)!.Value;
            var events = Latest(row, "ready", out var readyComplete);
            var commits = Latest(row, "commits", out var headComplete);
            var ready = events.GetArrayLength() == 0 ? created
                : CiSpeedCommand.Clock(events[0], "createdAt", true)!.Value;
            var head = commits.GetArrayLength() == 0 ? (DateTimeOffset?)null
                : CiSpeedCommand.Clock(Field(commits[0], "commit", JsonValueKind.Object), "committedDate", true);
            if (created > merged || ready < created || ready > merged)
                throw new FormatException("PR lifecycle clocks are out of order.");
            if (merged < since || merged > stamp) return;
            complete &= readyComplete && headComplete && head.HasValue && head <= merged;
            createdToReady.Add((ready - created).TotalMinutes);
            readyToMerged.Add((merged - ready).TotalMinutes);
            if (head.HasValue) headToMerged.Add((merged - head.Value).TotalMinutes);
        }

        static JsonElement Latest(JsonElement row, string name, out bool complete)
        {
            var connection = Field(row, name, JsonValueKind.Object);
            complete = !Boolean(Field(connection, "pageInfo", JsonValueKind.Object), "hasNextPage");
            var nodes = Field(connection, "nodes", JsonValueKind.Array);
            if (nodes.GetArrayLength() > 1)
                throw new FormatException($"PR lifecycle {name} must contain at most the latest record.");
            return nodes;
        }

        internal object? Report(bool truncated) => truncated || !complete ? null : new
        {
            created_to_ready_min = Percentiles(createdToReady),
            ready_to_merged_min = Percentiles(readyToMerged),
            final_head_to_merged_min = Percentiles(headToMerged)
        };
    }

    static JsonDocument Capture(IGitHub github, string repo, double days, DateTimeOffset now,
        bool includeKpis, bool includeLifecycle)
    {
        var rows = new List<JsonElement>();
        var variables = new Dictionary<string, object>
        {
            ["search"] = $"repo:{repo} is:pr is:merged merged:>={now.AddDays(-days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
        };
        var query = Query(includeKpis, includeLifecycle);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;
        int? total = null;
        for (var index = 0; ; index++)
        {
            using var response = github.GraphQL(query, variables);
            var search = Field(Field(response.RootElement, "data", JsonValueKind.Object), "search", JsonValueKind.Object);
            var count = Field(search, "issueCount", JsonValueKind.Number);
            if (!count.TryGetInt32(out var found) || found < 0)
                throw new FormatException("Merge telemetry search count is invalid.");
            truncated |= total is not null && total != found;
            total = found;
            var nodes = Field(search, "nodes", JsonValueKind.Array);
            if (nodes.GetArrayLength() > 100)
                throw new FormatException("Merge telemetry search page exceeds its bound.");
            foreach (var node in nodes.EnumerateArray())
            {
                if (!string.Equals(CiSpeedCommand.Text(Field(node, "repository", JsonValueKind.Object), "nameWithOwner", true),
                    repo, StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("Merge telemetry search returned another repository.");
                rows.Add(node.Clone());
            }
            var page = Field(search, "pageInfo", JsonValueKind.Object);
            var more = Boolean(page, "hasNextPage");
            if (!more || rows.Count >= Limit || index == 9)
            {
                truncated |= more || rows.Count != found || rows.Count == Limit;
                break;
            }
            var cursor = CiSpeedCommand.Text(page, "endCursor", true)!;
            if (nodes.GetArrayLength() == 0 || !cursors.Add(cursor))
                throw new FormatException("Merge telemetry search pagination made no progress.");
            variables["cursor"] = cursor;
        }
        return JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            repo,
            generated_at_utc = now,
            window_days = days,
            truncated,
            pull_requests = rows
        }));
    }

    static JsonElement Field(JsonElement item, string name, JsonValueKind kind)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value) || value.ValueKind != kind)
            throw new FormatException($"Merge telemetry requires {name} with kind {kind}.");
        return value;
    }

    static bool Boolean(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new FormatException($"Merge telemetry requires a boolean {name}.");
        return value.GetBoolean();
    }
}

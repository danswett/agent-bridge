using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality;

// Merge queue §3.7 (docs/design/merge-queue.md): one line per Chief tick, offline over saved gh api output.
static class MergeQueueReportCommand
{
    internal const string Usage = """
          merge-queue-report --pulls FILE --runs FILE --since TIMESTAMP
              Offline, one line (merge queue §3.7). FILE --pulls: array of merged PRs
              {number, mergedAt, mergeCommit, receiptAt, greenAt, enqueuedAt}; --runs: REST
              workflow runs (array or {workflow_runs}), each with a "jobs" count. Prints
              slots/PR, receipts->green, enqueue->merged, merge->validated and batches since
              TIMESTAMP; n/a where no sample. Exit 0, or 2 for usage or unreadable input.
        """;

    internal sealed record Pull(int Number, DateTimeOffset MergedAt, string Commit, DateTimeOffset? ReceiptAt, DateTimeOffset? GreenAt, DateTimeOffset? EnqueuedAt);
    internal sealed record Run(string Event, string Branch, string Sha, string Path, string? Conclusion, DateTimeOffset Created, DateTimeOffset Updated, int Jobs);

    [QualityCommand("merge-queue-report", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--pulls" or "--runs" or "--since" && options.TryAdd(args[i], args[i + 1]); i += 2) { }
        if (options.Count != 3 || args.Count != 6)
        {
            output.WriteLine("merge-queue-report: usage:" + Environment.NewLine + Usage);
            return 2;
        }
        try
        {
            var since = DateTimeOffset.Parse(options["--since"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            using var pulls = JsonDocument.Parse(File.ReadAllText(options["--pulls"]));
            using var runs = JsonDocument.Parse(File.ReadAllText(options["--runs"]));
            output.WriteLine(Line(since, ReadPulls(pulls.RootElement), ReadRuns(runs.RootElement)));
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException
            or InvalidOperationException or KeyNotFoundException)
        {
            output.WriteLine($"merge-queue-report: unreadable input: {e.Message}");
            return 2;
        }
    }

    internal static IReadOnlyList<Pull> ReadPulls(JsonElement root) => root.EnumerateArray().Select(p => new Pull(
        p.GetProperty("number").GetInt32(), p.GetProperty("mergedAt").GetDateTimeOffset(),
        p.GetProperty("mergeCommit") is { ValueKind: JsonValueKind.Object } c ? c.GetProperty("oid").GetString()! : p.GetProperty("mergeCommit").GetString()!,
        Time(p, "receiptAt"), Time(p, "greenAt"), Time(p, "enqueuedAt"))).ToList();

    internal static IReadOnlyList<Run> ReadRuns(JsonElement root) =>
        (root.ValueKind == JsonValueKind.Object ? root.GetProperty("workflow_runs") : root).EnumerateArray().Select(r => new Run(
            r.GetProperty("event").GetString()!, r.GetProperty("head_branch").GetString() ?? "", r.GetProperty("head_sha").GetString()!,
            r.GetProperty("path").GetString()!, r.GetProperty("conclusion").GetString(), r.GetProperty("created_at").GetDateTimeOffset(),
            r.GetProperty("updated_at").GetDateTimeOffset(), r.TryGetProperty("jobs", out var j) ? j.GetInt32() : 0)).ToList();

    static DateTimeOffset? Time(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetDateTimeOffset() : null;

    static bool MainCi(Run r) => r.Path.EndsWith("/ci.yml", StringComparison.Ordinal)
        && (r.Event == "push" && r.Branch == "main" || r.Event == "merge_group" && r.Branch.StartsWith("gh-readonly-queue/main/", StringComparison.Ordinal));

    // A batch is the merged PRs up to one whose squash commit is a main push run's head: GitHub pushes once per group.
    internal static string Line(DateTimeOffset since, IReadOnlyList<Pull> allPulls, IReadOnlyList<Run> allRuns)
    {
        var pulls = allPulls.Where(p => p.MergedAt >= since).OrderBy(p => p.MergedAt).ToList();
        var runs = allRuns.Where(r => r.Created >= since && MainCi(r)).ToList();
        var pushes = runs.Where(r => r.Event == "push").ToList();
        var batches = new List<List<Pull>>();
        var open = new List<Pull>();
        foreach (var pull in pulls)
        {
            open.Add(pull);
            if (pushes.Any(r => r.Sha == pull.Commit)) { batches.Add(open); open = []; }
        }
        var validated = batches.Select(b => pushes.Where(r => r.Sha == b[^1].Commit && r.Conclusion == "success")
                .Select(r => (double?)Minutes(b.Max(p => p.MergedAt), r.Updated)).Min())
            .OfType<double>().ToList();
        var slots = pulls.Count == 0 ? "n/a" : (runs.Sum(r => r.Jobs) / (double)pulls.Count).ToString("0.#", CultureInfo.InvariantCulture);
        var receipts = Spans(pulls.Select(p => (p.ReceiptAt, p.GreenAt)));
        var merged = Spans(pulls.Select(p => (p.EnqueuedAt, (DateTimeOffset?)p.MergedAt)));
        var average = batches.Count == 0 ? "n/a" : batches.Average(b => b.Count).ToString("0.#", CultureInfo.InvariantCulture);
        return $"MQ {since.UtcDateTime:yyyy-MM-ddTHH:mmZ}: slots/PR h={slots}; receipts->green p50 {P(receipts, 50)}; " +
            $"enqueue->merged p50 {P(merged, 50)} p90 {P(merged, 90)}; merge->validated p50 {P(validated, 50)}; " +
            $"batches {batches.Count} (avg {average}); prs {pulls.Count}";
    }

    static double Minutes(DateTimeOffset from, DateTimeOffset to) => (to - from).TotalMinutes;

    static List<double> Spans(IEnumerable<(DateTimeOffset? From, DateTimeOffset? To)> pairs) =>
        pairs.Where(p => p.From is not null && p.To >= p.From).Select(p => Minutes(p.From!.Value, p.To!.Value)).ToList();

    // Nearest rank, so a p50 is always an observed wait.
    static string P(List<double> values, int percentile)
    {
        if (values.Count == 0) return "n/a";
        var sorted = values.Order().ToList();
        var value = sorted[Math.Max(0, (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1)];
        return value.ToString("0.#", CultureInfo.InvariantCulture) + "m";
    }
}

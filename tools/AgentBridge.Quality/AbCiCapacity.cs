using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality;

/// <summary>
/// The capacity check before <c>AB_CI_SELF_HOSTED</c> is set to <c>true</c>, and while it is (quality/README.md, "CI:
/// speed, runners and what gates main", capacity first; #2454): the ab-ci pool has enough runners online and its queue
/// moves, no more than <c>--max-queued</c> ab-ci jobs waiting and none waiting longer than <c>--max-wait</c>. It reads
/// snapshots or, with --live, the repository's runners (GET /repos/{repo}/actions/runners, which needs
/// administration read) and the jobs of its queued and in-progress runs. Input it can't read throws: unread is never a pass.
/// </summary>
static class AbCiCapacity
{
    public const string Label = "ab-ci";

    public const string Usage = """
          ab-ci-capacity --runners FILE --jobs DIR [--max-queued N] [--max-wait SECONDS] [--min-online N] [--now ISO-8601]
          ab-ci-capacity --live [--repository OWNER/REPO] [--runs N] [--max-queued N] [--max-wait SECONDS] [--min-online N]
              The ab-ci pool's capacity check: --live reads GitHub through gh (administration read required);
              repository defaults to danswett/agent-bridge, runs to 30 per status (1..100). Otherwise FILE is the repository's
              runners (GET actions/runners), DIR holds one jobs JSON per queued or in-progress run. Exits 1 when fewer
              than --min-online (1) ab-ci runners are online, more than --max-queued (0) ab-ci jobs are queued, or one
              has waited longer than --max-wait (60) seconds; set AB_CI_SELF_HOSTED to true only while it exits 0.
              Exit 2 means unreadable input; --live refuses more than 100 runners or jobs in a run. It changes no settings.
        """;

    public sealed record Result(bool Ok, int Online, int Busy, int Idle, int Queued, TimeSpan OldestWait, IReadOnlyList<string> Lines);

    public static Result Evaluate(string runnersJson, IEnumerable<string> jobsJson, DateTimeOffset now, int maxQueued, TimeSpan maxWait, int minOnline)
    {
        using var runnersDoc = JsonDocument.Parse(runnersJson);
        var (pool, online, busy) = RunnerCounts(runnersDoc.RootElement);
        var waits = new List<TimeSpan>();
        foreach (var text in jobsJson)
        {
            using var doc = JsonDocument.Parse(text);
            waits.AddRange(QueuedWaits(doc.RootElement, now));
        }
        var oldest = waits.Count == 0 ? TimeSpan.Zero : waits.Max();
        var lines = new List<string> { $"ab-ci pool: {online} online ({busy} busy, {online - busy} idle), {pool - online} offline; {waits.Count} ab-ci job(s) queued, oldest {(int)oldest.TotalSeconds} s" };
        if (online < minOnline) { lines.Add($"FAIL: {online} ab-ci runner(s) online, fewer than {minOnline}"); }
        if (waits.Count > maxQueued) { lines.Add($"FAIL: {waits.Count} ab-ci job(s) queued, more than {maxQueued}: add runners or set AB_CI_SELF_HOSTED back"); }
        if (oldest > maxWait) { lines.Add($"FAIL: an ab-ci job has waited {(int)oldest.TotalSeconds} s, longer than {(int)maxWait.TotalSeconds} s"); }
        var ok = lines.Count == 1;
        lines.Add(ok ? "OK: the pool keeps up" : "Not OK: leave AB_CI_SELF_HOSTED unset, or set it back");
        return new Result(ok, online, busy, online - busy, waits.Count, oldest, lines);
    }

    static (int Pool, int Online, int Busy) RunnerCounts(JsonElement root)
    {
        if (!root.TryGetProperty("runners", out var runners) || runners.ValueKind != JsonValueKind.Array)
            throw new FormatException("the runners file has no runners array (GET /repos/{repo}/actions/runners)");
        var pool = runners.EnumerateArray().Where(r => Labels(r, "labels", l => l.GetProperty("name").GetString())).ToList();
        var online = pool.Where(r => r.GetProperty("status").GetString() == "online").ToList();
        return (pool.Count, online.Count, online.Count(r => r.GetProperty("busy").GetBoolean()));
    }

    static IEnumerable<TimeSpan> QueuedWaits(JsonElement root, DateTimeOffset now)
    {
        if (!root.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
            throw new FormatException("a jobs file has no jobs array");
        foreach (var job in jobs.EnumerateArray().Where(j => j.GetProperty("status").GetString() == "queued" && Labels(j, "labels", l => l.GetString())))
            yield return now - DateTimeOffset.Parse(job.GetProperty("created_at").GetString()!, CultureInfo.InvariantCulture);
    }

    static bool Labels(JsonElement item, string property, Func<JsonElement, string?> name)
        => item.TryGetProperty(property, out var labels) && labels.ValueKind == JsonValueKind.Array
            && labels.EnumerateArray().Any(l => string.Equals(name(l), Label, StringComparison.OrdinalIgnoreCase));

    [QualityCommand("ab-ci-capacity", Usage, 9)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name == "--live") { options["live"] = "true"; continue; }
            if (name is not ("--repository" or "--runs" or "--runners" or "--jobs" or "--now" or "--max-queued" or "--max-wait" or "--min-online"))
                throw new ArgumentException($"Unexpected argument '{name}'.");
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"{name} needs a value.");
            options[name[2..]] = args[++i];
        }
        return Run(options, output);
    }

    public static int Run(Dictionary<string, string> options, TextWriter output, Func<string, JsonDocument>? read = null)
    {
        if (options.ContainsKey("live"))
        {
            try
            {
                if (options.ContainsKey("runners") || options.ContainsKey("jobs"))
                    throw new ArgumentException("--live cannot be combined with --runners or --jobs.");
                var repository = options.GetValueOrDefault("repository") ?? "danswett/agent-bridge";
                if (!System.Text.RegularExpressions.Regex.IsMatch(repository, @"\A[a-zA-Z0-9_-][a-zA-Z0-9_.-]*/[a-zA-Z0-9_.-]+\z"))
                    throw new ArgumentException("--repository needs OWNER/REPO.");
                var runs = Number(options, "runs", 30);
                if (runs is < 1 or > 100) throw new ArgumentException("--runs must be 1..100.");
                var maxQueued = Number(options, "max-queued", 0);
                var maxWait = TimeSpan.FromSeconds(Number(options, "max-wait", 60));
                var minOnline = Number(options, "min-online", 1);
                DateTimeOffset? now = options.ContainsKey("now") ? Now(options) : null;
                read ??= GhCli.Instance.Rest;
                var runnersJson = Read($"repos/{repository}/actions/runners?per_page=100", "list the runners: the token needs administration read", root =>
                {
                    if (root.GetProperty("total_count").GetInt32() > 100)
                        throw new InvalidOperationException("more than 100 runners: page through them before trusting this check");
                    _ = RunnerCounts(root);
                    return root.GetRawText();
                });
                var collectedJobs = new Dictionary<long, string>();
                foreach (var status in new[] { "queued", "in_progress" })
                {
                    var ids = Read($"repos/{repository}/actions/runs?status={status}&per_page={runs}", $"list {status} runs",
                        root => root.GetProperty("workflow_runs").EnumerateArray().Select(run => run.GetProperty("id").GetInt64()).ToArray());
                    foreach (var id in ids)
                    {
                        collectedJobs[id] = Read($"repos/{repository}/actions/runs/{id}/jobs?filter=latest&per_page=100", $"read run {id}'s jobs", root =>
                        {
                            if (root.GetProperty("total_count").GetInt32() > 100)
                                throw new InvalidOperationException($"more than 100 jobs in run {id}: page through them before trusting this check");
                            _ = QueuedWaits(root, now ?? DateTimeOffset.UtcNow).ToArray();
                            return root.GetRawText();
                        });
                    }
                }
                return Write(Evaluate(runnersJson, collectedJobs.OrderBy(j => j.Key).Select(j => j.Value),
                    now ?? DateTimeOffset.UtcNow, maxQueued, maxWait, minOnline), output);

                T Read<T>(string path, string action, Func<JsonElement, T> parse)
                {
                    try
                    {
                        using var doc = read(path);
                        return parse(doc.RootElement);
                    }
                    catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or FormatException or OverflowException or System.ComponentModel.Win32Exception)
                    { throw new InvalidOperationException($"couldn't {action} ({e.Message})", e); }
                }
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or FormatException or OverflowException)
            {
                output.WriteLine($"ab-ci-capacity: {e.Message}");
                return 2;
            }
        }
        if (options.ContainsKey("repository") || options.ContainsKey("runs"))
            throw new ArgumentException("--repository and --runs require --live.");
        var runners = options.GetValueOrDefault("runners") ?? throw new ArgumentException("ab-ci-capacity needs --runners FILE.");
        var jobs = options.GetValueOrDefault("jobs") ?? throw new ArgumentException("ab-ci-capacity needs --jobs DIR.");
        var result = Evaluate(File.ReadAllText(runners), Directory.EnumerateFiles(jobs, "*.json").Order(StringComparer.Ordinal).Select(File.ReadAllText),
            Now(options), Number(options, "max-queued", 0), TimeSpan.FromSeconds(Number(options, "max-wait", 60)), Number(options, "min-online", 1));
        return Write(result, output);
    }

    static DateTimeOffset Now(Dictionary<string, string> options)
        => options.TryGetValue("now", out var n) ? DateTimeOffset.Parse(n, CultureInfo.InvariantCulture) : DateTimeOffset.UtcNow;
    static int Number(Dictionary<string, string> options, string key, int fallback)
        => options.TryGetValue(key, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;
    static int Write(Result result, TextWriter output)
    {
        foreach (var line in result.Lines) { output.WriteLine(line); }
        return result.Ok ? 0 : 1;
    }
}

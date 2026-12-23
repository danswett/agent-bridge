using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class MergeRuleBackstopCommand
{
    const string Usage = """
          merge-rule-backstop --repository OWNER/REPO --run-id ID [--now TIME]
              Read-only cron queue backstop; prints proceed=true or proceed=false.
              Uncertain reads warn and proceed; warnings remain on standard output.
        """;
    static readonly string[] Active = ["queued", "pending", "waiting", "in_progress"];
    static readonly string[] Queued = ["queued", "pending", "waiting"];

    [QualityCommand("merge-rule-backstop", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, string?, (int Exit, string Out, string Err)>? execute = null, DateTimeOffset? now = null)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--repository" or "--run-id" or "--now") ||
                i + 1 == args.Count || !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException(Usage.Trim());
        if (!options.TryGetValue("--repository", out var repo) ||
            !Regex.IsMatch(repo, @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]*/[A-Za-z0-9_-][A-Za-z0-9_.-]*\z") ||
            !options.TryGetValue("--run-id", out var id) ||
            !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var runId) || runId <= 0)
            throw new ArgumentException(Usage.Trim());
        var at = options.TryGetValue("--now", out var timestamp)
            ? DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture) : now ?? DateTimeOffset.UtcNow;
        bool proceed;
        try { proceed = Evaluate(repo, runId, at, execute ?? GhCli.RunProcess, output); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or
            FormatException or OverflowException or ArgumentException or IOException or System.ComponentModel.Win32Exception)
        {
            Warn(output, $"Could not establish a fresh scoped queue: {e.Message} Cron will proceed.");
            proceed = true;
        }
        output.WriteLine($"proceed={proceed.ToString().ToLowerInvariant()}");
        return 0;
    }

    static bool Evaluate(string repo, long runId, DateTimeOffset now,
        Func<IReadOnlyList<string>, string?, (int Exit, string Out, string Err)> execute, TextWriter output)
    {
        JsonElement[] Read(string path, string key, bool firstPage = false)
        {
            var result = execute(firstPage ? ["api", path] : ["api", "--paginate", "--slurp", path], null);
            if (result.Exit != 0) throw new InvalidOperationException($"Queue API failed: {path} ({result.Exit})");
            if (string.IsNullOrWhiteSpace(result.Out)) throw new InvalidOperationException($"Empty queue API response: {path}");
            using var doc = JsonDocument.Parse(result.Out);
            var pages = firstPage ? [doc.RootElement] : doc.RootElement.EnumerateArray().ToArray();
            if (pages.Length == 0) throw new InvalidOperationException($"Empty queue API response: {path}");
            var items = new List<JsonElement>();
            foreach (var page in pages)
            {
                if (page.GetProperty("total_count").GetInt64() < 0) throw new InvalidOperationException("Incomplete queue API response.");
                items.AddRange(page.GetProperty(key).EnumerateArray().Select(item => item.Clone()));
            }
            var total = pages[0].GetProperty("total_count").GetInt64();
            if (items.Count != (firstPage ? Math.Min(10, total) : total))
                throw new InvalidOperationException($"Truncated queue API response: {path}");
            return items.ToArray();
        }
        string Runs(string query) => $"repos/{repo}/actions/workflows/merge-rule.yml/runs?{query}";
        JsonElement[] Jobs(long id) => Read($"repos/{repo}/actions/runs/{id}/jobs?filter=latest&per_page=100", "jobs");
        DateTimeOffset Time(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Missing backstop timestamp.");
            var time = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
            if (time > now) throw new InvalidOperationException("Future backstop timestamp.");
            return time;
        }
        var runs = Active.SelectMany(s => Read(Runs($"status={s}&per_page=100"), "workflow_runs"))
            .DistinctBy(r => Number(r, "id")).OrderBy(r => Number(r, "id")).ToArray();
        DateTimeOffset? oldest = null;
        foreach (var run in runs)
        {
            var id = Number(run, "id");
            var kind = Text(run, "event");
            var status = Text(run, "status");
            if (id == 0 || kind.Length == 0 || status.Length == 0) throw new InvalidOperationException("Incomplete queued run.");
            if (id == runId || Is(kind, "schedule", "workflow_dispatch") || !Is(status, Active)) continue;
            if (!Is(kind, "status", "pull_request_target", "check_suite", "workflow_run"))
                throw new InvalidOperationException("Unrecognised queued event; evaluation may still be needed.");
            foreach (var job in Jobs(id))
            {
                status = Text(job, "status");
                if (status.Length == 0) throw new InvalidOperationException("Incomplete queued job.");
                if (!Is(status, Queued)) continue;
                var name = Text(job, "name");
                // A queued merge or carry job (merge-rule.yml's merge, carry) is no evaluation waiting: its run's judgement is done.
                if (Is(name, "merge-rule-sweep-v1", "merge-step-v1", "merge-carry-v1")) continue;
                if (!Is(name, "merge-rule-scoped-v1"))
                    throw new InvalidOperationException("Unrecognised queued job; evaluation may still be needed.");
                var created = Text(job, "created_at");
                var time = Time(created.Length == 0 ? Text(run, "created_at") : created);
                if (oldest is null || time < oldest) oldest = time;
            }
        }
        if (oldest is null) return true;
        if (now - oldest >= TimeSpan.FromMinutes(30))
        {
            Warn(output, "Queued evaluation is at least 30 minutes old; the cron backstop will proceed.");
            return true;
        }
        foreach (var run in Read(Runs("event=schedule&status=completed&per_page=10"), "workflow_runs", true))
        {
            var id = Number(run, "id");
            if (id == 0 || !Is(Text(run, "event"), "schedule") || !Is(Text(run, "status"), "completed"))
                throw new InvalidOperationException("Incomplete cron history.");
            if (id == runId) continue;
            foreach (var job in Jobs(id))
            {
                if (!Is(Text(job, "name"), "merge-rule-sweep-v1") || !Is(Text(job, "status"), "completed") ||
                    !Is(Text(job, "conclusion"), "success", "failure")) continue;
                if (now - Time(Text(job, "completed_at")) < TimeSpan.FromMinutes(30))
                {
                    output.WriteLine("Fresh scoped evaluations are queued and a cron writer completed within 30 minutes; this cron sweep yields.");
                    return false;
                }
            }
        }
        Warn(output, "No completed cron writer within 30 minutes could be established; the cron backstop will proceed.");
        return true;
    }

    static bool Is(string value, params string[] choices) => choices.Contains(value, StringComparer.OrdinalIgnoreCase);
    static string Text(JsonElement item, string key) => item.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
    static long Number(JsonElement item, string key) => item.GetProperty(key).GetInt64();
    static void Warn(TextWriter output, string message)
    {
        output.WriteLine("::warning::" + message.Replace("%", "%25", StringComparison.Ordinal)
            .Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal));
    }
}

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Native port of quality/merge-rule-sweep.ps1 (#4956), slice 1 of 3: read-only planning and dry run. The same reads,
// limits and dry-run lines as the script; cancelling comes in slice 2, so anything but --dry-run refuses.
static class MergeRuleSweepCommand
{
    const string Usage = """
          merge-rule-sweep --dry-run [--repository OWNER/REPO] [--waiting-max-minutes 30] [--running-max-minutes 15]
              Lists the Merge rule runs quality/merge-rule-sweep.ps1 would cancel, and why; read-only.
              Cancelling is not ported yet: without --dry-run it refuses (exit 2). Also accepts
              -Repository/-WaitingMaxMinutes/-RunningMaxMinutes/-DryRun.
        """;
    internal const string Workflow = ".github/workflows/merge-rule.yml";
    internal static readonly Regex Judge = new(@"^merge-rule-(scoped|sweep)-v\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    const int NewestWaitingMax = 120, NewestRunningMax = 45, MaxActions = 15, MaxJobReads = 20, IgnoreOlderThanDays = 7, MinRate = 150;
    internal sealed record Result(int Failed, List<string> Lines);
    sealed class Entry
    {
        public long Id; public string Status = "", Key = "";
        public DateTimeOffset Since, Created; public bool Running, Unread; public int Limit;
    }

    [QualityCommand("merge-rule-sweep", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, a => GhCli.RunProcess(a, null), DateTimeOffset.UtcNow, Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"));

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh,
        DateTimeOffset now, string? summaryPath = null)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i].ToLowerInvariant() switch
                {
                    "-repository" => "--repository", "-waitingmaxminutes" => "--waiting-max-minutes",
                    "-runningmaxminutes" => "--running-max-minutes", "-dryrun" => "--dry-run", _ => args[i],
                };
                if (name is not ("--repository" or "--waiting-max-minutes" or "--running-max-minutes" or "--dry-run") ||
                    !options.TryAdd(name, name == "--dry-run" ? "" : ++i < args.Count ? args[i] : throw new ArgumentException("Missing option value.")))
                    throw new ArgumentException("Invalid or duplicate merge-rule-sweep option.");
            }
            int Minutes(string key, int fallback, int min) => options.TryGetValue(key, out var v)
                ? int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= 360 ? n : throw new ArgumentException($"{key} must be {min} to 360.")
                : fallback;
            var waiting = Minutes("--waiting-max-minutes", 30, 15);
            var running = Minutes("--running-max-minutes", 15, 11);
            if (!options.ContainsKey("--dry-run"))
                throw new ArgumentException("cancelling is not ported yet (slice 1 of 3 is read-only); give --dry-run. Nothing was read or cancelled.");
            var repository = options.GetValueOrDefault("--repository") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
            var result = Plan(repository, waiting, running, now, gh);
            var summary = new List<string> { $"### Merge rule sweep (waiting over {waiting} min, judging over {running} min)" };
            summary.AddRange(result.Lines.Count > 0 ? result.Lines.Select(l => "- " + l) : ["- nothing stuck"]);
            foreach (var line in summary) output.WriteLine(line);
            if (!string.IsNullOrEmpty(summaryPath)) File.AppendAllLines(summaryPath, summary);
            if (result.Failed == 0) return 0;
            output.WriteLine($"::error title=merge-rule sweep::{result.Failed} stuck Merge rule run(s) could not be stopped");
            return 1;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or FormatException
            or OverflowException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { output.WriteLine($"merge-rule-sweep: {e.Message}"); return 2; }
    }

    static JsonElement? Field(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    static string Text(JsonElement? e) => e switch
    {
        { ValueKind: JsonValueKind.String } s => s.GetString() ?? "", { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
        { ValueKind: JsonValueKind.True } => "True", _ => "",
    };
    static long Number(JsonElement? e) => e is { ValueKind: JsonValueKind.Number } n ? n.GetInt64() : Text(e) is { Length: > 0 } s ? long.Parse(s, CultureInfo.InvariantCulture) : 0;
    // PowerShell truthiness, as the script tests fields: absent, null, false, "" and 0 are false.
    static bool Truthy(JsonElement? e) => e is { ValueKind: not (JsonValueKind.False or JsonValueKind.Undefined) } v && (v.ValueKind is JsonValueKind.Object or JsonValueKind.Array || Text(v) is not ("" or "0"));

    // The script's -DryRun: every read it makes, and a "would cancel" line per run it would cancel. Never a write.
    internal static Result Plan(string repository, int waitingMax, int runningMax, DateTimeOffset now,
        Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh, int maxPages = 5)
    {
        if (!Regex.IsMatch(repository, @"^[\w.-]+/[\w.-]+$")) throw new ArgumentException("Give owner/repository.");
        int deferred = 0, jobReads = 0, old = 0;
        var lines = new List<string>();
        (bool Ok, string Out) Call(params string[] a) { var r = gh(a); return (r.Exit == 0, r.Out); }
        var listed = new HashSet<long>();
        var all = new List<Entry>();
        foreach (var status in new[] { "queued", "in_progress", "waiting", "pending", "requested" })
        {
            var seen = 0;
            for (var pageNo = 1; ; pageNo++)
            {
                var url = $"repos/{repository}/actions/workflows/merge-rule.yml/runs?status={status}&per_page=100&page={pageNo}";
                var first = status == "queued" && pageNo == 1;
                var read = first ? Call("api", "-i", url) : Call("api", url);
                if (!read.Ok) throw new InvalidOperationException($"could not list {status} Merge rule runs; nothing was cancelled");
                var body = read.Out;
                if (first)
                {
                    var outLines = read.Out.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
                    var blank = outLines.IndexOf("");
                    var headers = blank >= 0 ? outLines.Take(blank + 1).ToList() : [];
                    if (blank >= 0 && blank + 1 < outLines.Count) body = string.Join('\n', outLines.Skip(blank + 1));
                    var raw = headers.Where(h => Regex.IsMatch(h, "^x-ratelimit-remaining:", Ci))
                        .Select(h => Regex.Replace(h, "^x-ratelimit-remaining:", "", Ci).Trim()).ToList();
                    int? remaining = raw.Count == 1 && Regex.IsMatch(raw[0], "^[0-9]{1,9}$") ? int.Parse(raw[0], CultureInfo.InvariantCulture) : null;
                    if (remaining is null || remaining < MinRate)
                    {
                        // A real low count is a quiet skip (exit 0); an unreadable header fails, never a silent pass.
                        var said = remaining is null ? "no readable x-ratelimit-remaining header" : $"only {remaining} API calls left this hour";
                        return new(remaining is null ? 1 : 0,
                            [$"warning: {said} (rate limit; under {MinRate} or unknown): the sweep did nothing, so the merge-rule judge keeps them"]);
                    }
                }
                using var page = JsonDocument.Parse(body);
                var runs = Field(page.RootElement, "workflow_runs") is { ValueKind: JsonValueKind.Array } a
                    ? a.EnumerateArray().Where(r => r.ValueKind != JsonValueKind.Null).Select(r => r.Clone()).ToList() : [];
                var total = (int)Number(Field(page.RootElement, "total_count"));
                seen += runs.Count;
                foreach (var run in runs)
                {
                    if (!string.Equals(Text(Field(run, "path")), Workflow, StringComparison.Ordinal)) continue;
                    var id = Number(Field(run, "id"));
                    if (!listed.Add(id)) continue;
                    // A re-run keeps its first created_at; its attempt goes by updated_at (never earlier than its start).
                    var attempt = Truthy(Field(run, "run_attempt")) ? (int)Number(Field(run, "run_attempt")) : 1;
                    var since = run.GetProperty("created_at").GetDateTimeOffset();
                    if (attempt > 1)
                        foreach (var f in new[] { "run_started_at", "updated_at" })
                            if (Field(run, f) is { } t && t.GetDateTimeOffset() > since) since = t.GetDateTimeOffset();
                    if ((now - since).TotalDays > IgnoreOlderThanDays) { old++; continue; }
                    var pr = Field(run, "pull_requests") is { ValueKind: JsonValueKind.Array } prs && prs.EnumerateArray().FirstOrDefault(x => Truthy(x)) is { ValueKind: not JsonValueKind.Undefined } p
                        ? Number(Field(p, "number")) : 0;
                    all.Add(new()
                    {
                        Id = id, Status = status, Since = since, Created = since, Key = pr != 0 ? $"pr:{pr}" : $"head:{Text(Field(run, "head_sha"))}",
                        Limit = waitingMax, Unread = status == "in_progress",
                    });
                }
                if (runs.Count < 100 || seen >= total) break;
                if (pageNo >= maxPages) throw new InvalidOperationException($"more than {maxPages * 100} {status} Merge rule runs; the listing is truncated, so nothing was cancelled");
            }
        }
        // A running one is aged by when its judge started; at most MaxJobReads, oldest first; unread is never cancelled blind.
        foreach (var entry in all.Where(e => e.Unread).OrderBy(e => e.Since).ThenBy(e => e.Id).ToList())
        {
            if (jobReads >= MaxJobReads) { deferred++; continue; }
            jobReads++;
            var jobsRead = Call("api", $"repos/{repository}/actions/runs/{entry.Id}/jobs?filter=latest&per_page=20");
            if (!jobsRead.Ok) { lines.Add($"skipped run {entry.Id} (in_progress): its jobs could not be read; never cancelled blind"); continue; }
            JsonElement? parsed;
            try { using var d = JsonDocument.Parse(jobsRead.Out); parsed = d.RootElement.Clone(); } catch (JsonException) { parsed = null; }
            var jobs = Field(parsed, "jobs") is { ValueKind: JsonValueKind.Array } j ? j.EnumerateArray().ToList() : [];
            var judge = jobs.Where(x => Truthy(x)).FirstOrDefault(x => Judge.IsMatch(Text(Field(x, "name"))));
            entry.Unread = false;
            if (judge.ValueKind == JsonValueKind.Object && Text(Field(judge, "status")).Equals("in_progress", StringComparison.OrdinalIgnoreCase) && Field(judge, "started_at") is { } started)
            { entry.Since = started.GetDateTimeOffset(); entry.Running = true; entry.Limit = runningMax; }
        }
        var newest = all.GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.OrderBy(e => e.Created).ThenBy(e => e.Id).Last().Id);
        foreach (var entry in all.OrderBy(e => e.Since).ThenBy(e => e.Id))
        {
            if (entry.Unread) continue;
            var age = (now - entry.Since).TotalMinutes;
            if (age <= entry.Limit) continue;
            // The newest run per key is kept unless stuck itself: past 45 min running or 2 h waiting.
            var isNewest = newest[entry.Key] == entry.Id;
            var stuckLimit = entry.Running ? NewestRunningMax : NewestWaitingMax;
            if (isNewest && age <= stuckLimit) continue;
            var why = isNewest ? $"newest: yes, stuck over {stuckLimit} min" : $"newest: no, over {entry.Limit} min {(entry.Running ? "running" : "waiting")}";
            lines.Add($"would cancel run {entry.Id} ({entry.Status}, {(int)Math.Round(age, MidpointRounding.ToEven)} min, {why})");
        }
        if (old > 0) lines.Add($"skipped {old} run(s) older than {IgnoreOlderThanDays} days outright (ghosts GitHub still lists)");
        if (deferred > 0) lines.Add($"budget: {deferred} more run(s) left for the next sweep (at most {MaxActions} acted on and {MaxJobReads} jobs read per sweep)");
        return new(0, lines);
    }
}

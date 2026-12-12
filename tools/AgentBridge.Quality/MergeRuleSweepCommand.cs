using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Native port of quality/merge-rule-sweep.ps1 (#4956), slice 2: the same reads, limits, cancel and force-cancel, ghost
// file and output lines, with every run re-read just before its write. Not yet: the pull-request rule (slice 3).
static class MergeRuleSweepCommand
{
    const string Usage = """
          merge-rule-sweep [--repository OWNER/REPO] [--waiting-max-minutes 30] [--running-max-minutes 15]
                           [--ghost-file FILE] [--dry-run]
              Cancel Merge rule runs stuck past a limit, as quality/merge-rule-sweep.ps1 does, re-reading each
              run just before cancelling it; dry run makes no writes. Also accepts
              -Repository/-WaitingMaxMinutes/-RunningMaxMinutes/-GhostFile/-DryRun.
        """;
    internal const string Workflow = ".github/workflows/merge-rule.yml";
    internal static readonly Regex Judge = new(@"^merge-rule-(scoped|sweep)-v\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    const int NewestWaitingMax = 120, NewestRunningMax = 45, MaxReads = 20, IgnoreOlderThanDays = 7, MinRate = 150;
    static readonly string[] Unfinished = ["queued", "in_progress", "waiting", "pending", "requested"];
    internal sealed record Result(int Acted, int Failed, List<string> Lines);
    sealed class Entry
    {
        public long Id; public string Key = "";
        public DateTimeOffset Since; public int Attempt;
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
                    "-runningmaxminutes" => "--running-max-minutes", "-ghostfile" => "--ghost-file", "-dryrun" => "--dry-run", _ => args[i],
                };
                if (name is not ("--repository" or "--waiting-max-minutes" or "--running-max-minutes" or "--ghost-file" or "--dry-run") ||
                    !options.TryAdd(name, name == "--dry-run" ? "" : ++i < args.Count ? args[i] : throw new ArgumentException("Missing option value.")))
                    throw new ArgumentException("Invalid or duplicate merge-rule-sweep option.");
            }
            int Minutes(string key, int fallback, int min) => options.TryGetValue(key, out var v)
                ? int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= 360 ? n : throw new ArgumentException($"{key} must be {min} to 360.")
                : fallback;
            var waiting = Minutes("--waiting-max-minutes", 30, 15);
            var running = Minutes("--running-max-minutes", 15, 11);
            var repository = options.GetValueOrDefault("--repository") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
            var result = Sweep(repository, waiting, running, now, options.ContainsKey("--dry-run"), gh, options.GetValueOrDefault("--ghost-file") ?? "");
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
    static DateTimeOffset? Time(JsonElement? e) => e is { ValueKind: JsonValueKind.String } s && s.TryGetDateTimeOffset(out var t) ? t : null;
    static JsonElement? Json(string text) { try { using var d = JsonDocument.Parse(text); return d.RootElement.Clone(); } catch (JsonException) { return null; } }
    // A re-run keeps its first created_at; its attempt goes by run_started_at or updated_at (never earlier than its start).
    static DateTimeOffset? AttemptStart(JsonElement? run, int attempt) =>
        Time(Field(run, "created_at")) is not { } created ? null : attempt <= 1 ? created
            : new[] { created, Time(Field(run, "run_started_at")) ?? created, Time(Field(run, "updated_at")) ?? created }.Max();

    // A refusal that means there is nothing left to stop: a warning, not a failure.
    internal static string Moot(string text) =>
        !Regex.IsMatch(text, @"\bHTTP 409\b", Ci) ? "" :
        Regex.IsMatch(text, "has not been queued yet", Ci) ? "HTTP 409: GitHub says it was never queued" :
        Regex.IsMatch(text, "is completed|already completed", Ci) ? "HTTP 409: GitHub says it already completed" : "HTTP 409: run is not cancellable";

    internal static string Diagnostic(string text)
    {
        text = Regex.Replace(Regex.Replace(text, @"\s+", " "), @"\p{C}", "").Trim();
        return text.Length > 300 ? text[..300] + " [truncated]" : text;
    }

    // The script's sweep. The listing only nominates runs; each is re-read (run, then its attempt's jobs) and judged on
    // that fresh data alone, just before its write; a dry run makes the same reads and no write.
    internal static Result Sweep(string repository, int waitingMax, int runningMax, DateTimeOffset now, bool dryRun,
        Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh, string ghostFile = "", int maxPages = 5)
    {
        if (!Regex.IsMatch(repository, @"^[\w.-]+/[\w.-]+$")) throw new ArgumentException("Give owner/repository.");
        int acted = 0, failed = 0, deferred = 0, reads = 0, old = 0, known = 0;
        var lines = new List<string>();
        (bool Ok, string Out, string All) Call(params string[] a)
        { var r = gh(a); return (r.Exit == 0, r.Out, string.Join(' ', (r.Out + "\n" + r.Err).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')))); }
        // A ghost file that can't be written fails here, before any read or write, never after cancelling.
        if (ghostFile.Length > 0 && !dryRun) using (new FileStream(ghostFile, FileMode.OpenOrCreate, FileAccess.Write)) { }
        // Ghosts from earlier sweeps: run ids GitHub answered 'never queued'. Never called again.
        var ghosts = new HashSet<long>();
        if (ghostFile.Length > 0 && File.Exists(ghostFile))
            foreach (var l in File.ReadLines(ghostFile))
                if (Regex.Match(l, @"^\s*(\d{1,19})\s*$") is { Success: true } m) ghosts.Add(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        var newGhosts = new List<long>();
        var listed = new HashSet<long>();
        var all = new List<Entry>();
        foreach (var status in Unfinished)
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
                        return new(0, remaining is null ? 1 : 0,
                            [$"warning: {said} (rate limit; under {MinRate} or unknown): the sweep did nothing, so the merge-rule judge keeps them"]);
                    }
                }
                using var page = JsonDocument.Parse(body);
                // A missing field is not an empty listing, and a short page under total_count is a truncated one.
                if (Field(page.RootElement, "workflow_runs") is not { ValueKind: JsonValueKind.Array } list ||
                    Field(page.RootElement, "total_count") is not { ValueKind: JsonValueKind.Number } count || !count.TryGetInt32(out var total))
                    throw new InvalidOperationException($"the {status} Merge rule listing has no workflow_runs or total_count; nothing was cancelled");
                var runs = list.EnumerateArray().Where(r => r.ValueKind != JsonValueKind.Null).Select(r => r.Clone()).ToList();
                seen += runs.Count;
                foreach (var run in runs)
                {
                    if (!string.Equals(Text(Field(run, "path")), Workflow, StringComparison.Ordinal)) continue;
                    var id = Number(Field(run, "id"));
                    if (!listed.Add(id)) continue;
                    if (ghosts.Contains(id)) { known++; continue; }
                    var attempt = Truthy(Field(run, "run_attempt")) ? (int)Number(Field(run, "run_attempt")) : 1;
                    var since = AttemptStart(run, attempt) ?? throw new InvalidOperationException($"run {id} has no created_at; nothing was cancelled");
                    if ((now - since).TotalDays > IgnoreOlderThanDays) { old++; continue; }
                    var pr = Field(run, "pull_requests") is { ValueKind: JsonValueKind.Array } prs && prs.EnumerateArray().FirstOrDefault(x => Truthy(x)) is { ValueKind: not JsonValueKind.Undefined } p
                        ? Number(Field(p, "number")) : 0;
                    var head = Text(Field(run, "head_sha"));
                    if (pr <= 0 && string.IsNullOrWhiteSpace(head))
                    { lines.Add($"skipped run {id} ({status}): no pull request or head_sha to group it by; never cancelled"); continue; }
                    all.Add(new() { Id = id, Since = since, Attempt = attempt, Key = pr > 0 ? $"pr:{pr}" : $"head:{head}" });
                }
                if (runs.Count < 100 && seen < total)
                    throw new InvalidOperationException($"the {status} Merge rule listing stopped short of its total_count; nothing was cancelled");
                if (runs.Count < 100 || seen >= total) break;
                if (pageNo >= maxPages) throw new InvalidOperationException($"more than {maxPages * 100} {status} Merge rule runs; the listing is truncated, so nothing was cancelled");
            }
        }
        var newest = all.GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.OrderBy(e => e.Since).ThenBy(e => e.Id).Last().Id);
        // Oldest first: the stuck ones are the old ones, so the read budget goes to them.
        foreach (var entry in all.OrderBy(e => e.Since).ThenBy(e => e.Id))
        {
            if ((now - entry.Since).TotalMinutes <= Math.Min(waitingMax, runningMax)) continue;
            // Verify before writing: 2 reads a run, at most MaxReads a sweep; past that it waits for the next sweep.
            if (reads + 2 > MaxReads) { deferred++; continue; }
            reads += 2;
            var fresh = Call("api", $"repos/{repository}/actions/runs/{entry.Id}");
            var run = fresh.Ok ? Json(fresh.Out) : null;
            var status = Text(Field(run, "status"));
            var attempt = Field(run, "run_attempt") is { ValueKind: JsonValueKind.Number } a && a.TryGetInt32(out var n) ? n : 0;
            if (attempt < 1 || AttemptStart(run, attempt) is not { } since || !Unfinished.Contains(status))
            { lines.Add($"skipped run {entry.Id}: it could not be re-read, or has finished; never cancelled blind"); continue; }
            if (attempt != entry.Attempt) { lines.Add($"skipped run {entry.Id}: attempt {attempt} began after it was listed; never cancelled"); continue; }
            var jobsRead = Call("api", $"repos/{repository}/actions/runs/{entry.Id}/attempts/{attempt}/jobs?per_page=20");
            if (!jobsRead.Ok) { lines.Add($"skipped run {entry.Id} ({status}): its jobs could not be read; never cancelled blind"); continue; }
            // Narrower than the script: only complete jobs data (total_count matching the array) counts. The run waits if it
            // is queued, waiting or pending with no jobs yet, or its one judge is queued, waiting or pending; it runs only if
            // that judge is in progress with a start; anything else is skipped.
            var parsed = Json(jobsRead.Out);
            var jobs = Field(parsed, "jobs") is { ValueKind: JsonValueKind.Array } j ? j.EnumerateArray().ToList() : null;
            var judges = jobs?.Where(x => Judge.IsMatch(Text(Field(x, "name")))).ToList() ?? [];
            var state = judges.Count == 1 ? Text(Field(judges[0], "status")) : "";
            var started = state == "in_progress" ? Time(Field(judges[0], "started_at")) : null;
            var unstarted = jobs is { Count: 0 } && status is "queued" or "waiting" or "pending";
            if (jobs is null || Field(parsed, "total_count") is not { ValueKind: JsonValueKind.Number } c || !c.TryGetInt32(out var jobCount) ||
                jobCount != jobs.Count || !(unstarted || state is "queued" or "waiting" or "pending" || started is not null))
            { lines.Add($"skipped run {entry.Id} ({status}): its jobs gave no complete judge evidence; never cancelled blind"); continue; }
            var running = started is not null;
            var limit = running ? runningMax : waitingMax;
            var age = (now - (started ?? since)).TotalMinutes;
            if (age <= limit) continue;
            // The newest run per key is kept unless stuck itself: past 45 min running or 2 h waiting.
            var isNewest = newest[entry.Key] == entry.Id;
            var stuckLimit = running ? NewestRunningMax : NewestWaitingMax;
            if (isNewest && age <= stuckLimit) continue;
            var why = isNewest ? $"newest: yes, stuck over {stuckLimit} min" : $"newest: no, over {limit} min {(running ? "running" : "waiting")}";
            var what = $"run {entry.Id} ({status}, {(int)Math.Round(age, MidpointRounding.ToEven)} min, {why})";
            if (dryRun) { lines.Add($"would cancel {what}"); continue; }
            // One POST per run per sweep, and only age selects force-cancel: a 409 is moot (logged, skipped), never forced.
            var action = age > 2 * limit ? "force-cancel" : "cancel";
            var call = Call("api", "-X", "POST", $"repos/{repository}/actions/runs/{entry.Id}/{action}");
            if (call.Ok) { acted++; lines.Add($"{(action == "cancel" ? "cancelled" : "force-cancelled")} {what}"); continue; }
            var moot = Moot(call.All);
            if (moot.Contains("never queued", StringComparison.Ordinal)) newGhosts.Add(entry.Id);
            if (moot.Length > 0) lines.Add($"warning: {what}: {moot}; skipped; {Diagnostic(call.All)}");
            else { failed++; lines.Add($"FAILED to stop {what}: {Diagnostic(call.All)}"); }
        }
        // Remember the ghosts still listed; a save that fails still prints every action above, and fails the sweep.
        if (ghostFile.Length > 0 && !dryRun)
            try
            {
                File.WriteAllLines(ghostFile, ghosts.Where(listed.Contains).Concat(newGhosts).Distinct().Order()
                    .Select(g => g.ToString(CultureInfo.InvariantCulture)), new UTF8Encoding(false));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; lines.Add($"FAILED to save the ghost file: {Diagnostic(e.Message)}"); }
        if (known > 0) lines.Add($"skipped {known} run(s) GitHub said earlier were never queued (no call)");
        if (old > 0) lines.Add($"skipped {old} run(s) older than {IgnoreOlderThanDays} days outright (ghosts GitHub still lists)");
        if (deferred > 0) lines.Add($"budget: {deferred} more run(s) left for the next sweep (at most {MaxReads} run and jobs reads per sweep, 2 per run)");
        return new(acted, failed, lines);
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Native port of quality/merge-rule-sweep.ps1 (#4956; the script was retired Dec 15): the same reads, limits, cancel and force-cancel, dead-weight rule,
// ghost file and output lines, with every run re-read just before its write.
static class MergeRuleSweepCommand
{
    const string Usage = """
          merge-rule-sweep [--repository OWNER/REPO] [--waiting-max-minutes 30] [--running-max-minutes 15]
                           [--ghost-file FILE] [--holder-file FILE] [--holder-max-minutes 10] [--dry-run]
              Cancel Merge rule runs stuck past a limit, or whose pull request merged, closed or moved on, as
              the retired merge-rule-sweep.ps1 did, re-reading each run just before cancelling it; dry run makes
              no writes. With --holder-file (Dec 15): a judge holding the lock while it waits for a runner,
              seen so on sweeps at least --holder-max-minutes apart, is force-cancelled; queued runs are read
              first; and a run that hasn't started is force-cancelled, never plainly cancelled.
              Also accepts -Repository/-WaitingMaxMinutes/-RunningMaxMinutes/-GhostFile/-DryRun.
        """;
    internal const string Workflow = ".github/workflows/merge-rule.yml";
    internal static readonly Regex Judge = new(@"^merge-rule-(scoped|sweep)-v\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // The carry job after it waits in the global writer's own group, so one queued for a runner holds every sweep up.
    internal const string MergeJob = "merge-step-v1", CarryJob = "merge-carry-v1";
    const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    const int NewestWaitingMax = 120, NewestRunningMax = 45, MaxReads = 20, IgnoreOlderThanDays = 7, MinRate = 150;
    static readonly string[] Unfinished = ["queued", "in_progress", "waiting", "pending", "requested"];
    internal sealed record Result(int Acted, int Failed, List<string> Lines);
    sealed class Entry
    {
        public long Id; public string Key = "", Status = "", Head = "", Branch = "";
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
                if (name is not ("--repository" or "--waiting-max-minutes" or "--running-max-minutes" or "--ghost-file" or "--dry-run"
                        or "--holder-file" or "--holder-max-minutes") ||
                    !options.TryAdd(name, name == "--dry-run" ? "" : ++i < args.Count ? args[i] : throw new ArgumentException("Missing option value.")))
                    throw new ArgumentException("Invalid or duplicate merge-rule-sweep option.");
            }
            int Minutes(string key, int fallback, int min) => options.TryGetValue(key, out var v)
                ? int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= 360 ? n : throw new ArgumentException($"{key} must be {min} to 360.")
                : fallback;
            var waiting = Minutes("--waiting-max-minutes", 30, 15);
            var running = Minutes("--running-max-minutes", 15, 11);
            var repository = options.GetValueOrDefault("--repository") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
            var holderMax = Minutes("--holder-max-minutes", 10, 5);
            var result = Sweep(repository, waiting, running, now, options.ContainsKey("--dry-run"), gh, options.GetValueOrDefault("--ghost-file") ?? "",
                holderFile: options.GetValueOrDefault("--holder-file") ?? "", holderMax: holderMax);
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
        Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh, string ghostFile = "", int maxPages = 5,
        string holderFile = "", int holderMax = 10)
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
        // Lock holders (Dec 15: one judge held the global lock 2.7 h waiting for a hosted runner that never came). GitHub
        // records no time a job took the lock, so each sweep remembers when it first saw a judge queued for a runner:
        // "job id, first seen, run id" lines. Its runner wait never times out, so past holderMax between sightings it is forced.
        // A holder this sweep didn't see (its read failed or waited for the budget) keeps its first sighting while its run is
        // still listed; only a fresh sighting ever cancels.
        var holders = new Dictionary<long, (DateTimeOffset Seen, long Run)>();
        if (holderFile.Length > 0 && !dryRun) using (new FileStream(holderFile, FileMode.OpenOrCreate, FileAccess.Write)) { }
        if (holderFile.Length > 0 && File.Exists(holderFile))
            foreach (var l in File.ReadLines(holderFile))
                if (Regex.Match(l, @"^\s*(\d{1,19}) (\S+)(?: (\d{1,19}))?\s*$") is { Success: true } m && DateTimeOffset.TryParse(m.Groups[2].Value, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var seen) && seen <= now)
                    holders[long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] =
                        (seen, m.Groups[3].Success ? long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0);
        var stillHeld = new Dictionary<long, (DateTimeOffset Seen, long Run)>();
        var seenJudges = new HashSet<long>();
        // The Dec 15 rules (lock holders, queued runs read first, unstarted runs forced) come with the holder file; without it
        // the sweep is the script's.
        var locks = holderFile.Length > 0;
        var listed = new HashSet<long>();
        var partial = false;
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
                // A missing field is not an empty listing.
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
                    all.Add(new() { Id = id, Since = since, Attempt = attempt, Key = pr > 0 ? $"pr:{pr}" : $"head:{head}", Status = status, Head = head,
                        Branch = Text(Field(run, "head_branch")) });
                }
                // A partial listing is swept as listed: a run is "not newest" only beside a newer listed run, so a missing run
                // can only make one look newest (kept). It never prunes the ghost or holder files.
                if (runs.Count < 100 && seen < total)
                {
                    partial = true;
                    lines.Add($"warning: the {status} Merge rule listing stopped short of its total_count ({seen} of {total}); swept the runs it listed");
                }
                if (runs.Count < 100 || seen >= total) break;
                if (pageNo >= maxPages)
                {
                    partial = true;
                    lines.Add($"warning: more than {maxPages * 100} {status} Merge rule runs ({total}); swept the first {seen}");
                    break;
                }
            }
        }
        var newest = all.GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.OrderBy(e => e.Since).ThenBy(e => e.Id).Last().Id);
        // Dead weight: a waiting run whose head's pull request is merged or closed, or has moved past that head, resolved
        // from the run's head_sha and head_branch (never pull_requests) in one GraphQL read. Runs on main are never asked;
        // an unreadable read, or unknown data, never makes a run dead weight.
        JsonElement? repo = null;
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        bool Askable(string head, string branch) => Regex.IsMatch(head, "^[0-9a-f]{4,40}$", Ci) && branch.Length > 0 && !branch.Equals("main", StringComparison.OrdinalIgnoreCase);
        var heads = all.Where(e => e.Status != "in_progress" && Askable(e.Head, e.Branch)).Select(e => e.Head).Distinct().Order(StringComparer.Ordinal).Take(50).ToList();
        if (heads.Count > 0)
        {
            var fields = string.Join(' ', heads.Select((h, i) => (aliases[h] = $"c{i}") +
                $$""": object(oid: "{{h}}") { ... on Commit { associatedPullRequests(first: 5) { totalCount pageInfo { hasNextPage } nodes { number state headRefOid headRefName isCrossRepository } } } }"""));
            var parts = repository.Split('/');
            var query = Call("api", "graphql", "-f", $$"""query=query { repository(owner: "{{parts[0]}}", name: "{{parts[1]}}") { {{fields}} } }""");
            repo = query.Ok && Field(Field(Json(query.Out), "data"), "repository") is { ValueKind: JsonValueKind.Object } r ? r : null;
            if (repo is null) lines.Add("warning: pull requests could not be read; the dead-weight rule is skipped this sweep");
        }
        // Narrower than the script, which weighs only the run's branch: the association list must be complete (no next page,
        // totalCount matching) and every association known (number, branch, cross-repository flag, OPEN, MERGED or CLOSED,
        // and an open one's head). An open one at the run's head, on any branch or fork, keeps it live; a fork on the
        // run's branch is ambiguous. Otherwise, on its branch: an open one at another head, then merged, then closed.
        string? Dead(string head, string branch)
        {
            if (repo is null || !Askable(head, branch) || !aliases.TryGetValue(head, out var alias)) return null;
            var link = Field(Field(repo, alias), "associatedPullRequests");
            if (Field(link, "nodes") is not { ValueKind: JsonValueKind.Array } nodes || Field(Field(link, "pageInfo"), "hasNextPage") is not { ValueKind: JsonValueKind.False } ||
                Field(link, "totalCount") is not { ValueKind: JsonValueKind.Number } total || !total.TryGetInt32(out var count) || count != nodes.GetArrayLength()) return null;
            var prs = nodes.EnumerateArray().ToList();
            string State(JsonElement p) => Text(Field(p, "state"));
            string Oid(JsonElement p) => Text(Field(p, "headRefOid"));
            if (prs.Any(p => p.ValueKind != JsonValueKind.Object || !Truthy(Field(p, "number")) || Text(Field(p, "headRefName")).Length == 0 ||
                Field(p, "isCrossRepository")?.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                State(p) is not ("OPEN" or "MERGED" or "CLOSED") || State(p) == "OPEN" && Oid(p).Length == 0)) return null;
            if (prs.Any(p => State(p) == "OPEN" && Oid(p).Equals(head, StringComparison.OrdinalIgnoreCase))) return null;
            var mine = prs.Where(p => Text(Field(p, "headRefName")) == branch).ToList();
            if (mine.Count == 0 || mine.Any(p => Field(p, "isCrossRepository")?.ValueKind != JsonValueKind.False)) return null;
            string? First(string state, string why) => mine.Where(p => State(p) == state).Select(p => $"{why} (#{Text(Field(p, "number"))})").FirstOrDefault();
            return First("OPEN", "head superseded") ?? First("MERGED", "pull request merged") ?? First("CLOSED", "pull request closed");
        }
        var dead = all.Where(e => e.Status != "in_progress" && Dead(e.Head, e.Branch) is not null).Select(e => e.Id).ToHashSet();
        // One POST per run per sweep: a 409 is moot (logged, skipped), never forced.
        void Post(long id, string action, string what)
        {
            var call = Call("api", "-X", "POST", $"repos/{repository}/actions/runs/{id}/{action}");
            if (call.Ok) { acted++; lines.Add($"{(action == "cancel" ? "cancelled" : "force-cancelled")} {what}"); return; }
            var moot = Moot(call.All);
            if (moot.Contains("never queued", StringComparison.Ordinal)) newGhosts.Add(id);
            if (moot.Length > 0) lines.Add($"warning: {what}: {moot}; skipped; {Diagnostic(call.All)}");
            else { failed++; lines.Add($"FAILED to stop {what}: {Diagnostic(call.All)}"); }
        }
        // Oldest first: the stuck ones are the old ones, so the read budget goes to them. With the holder rule, a queued run
        // first of all: that is how GitHub lists the one whose judge holds the lock waiting for a runner, holding every other up.
        foreach (var entry in all.OrderBy(e => locks && e.Status == "queued" ? 0 : 1).ThenBy(e => e.Since).ThenBy(e => e.Id))
        {
            // A queued run is read at any age with the holder rule on, so its clock starts at its first sighting.
            if (!dead.Contains(entry.Id) && !(locks && entry.Status == "queued") && (now - entry.Since).TotalMinutes <= Math.Min(waitingMax, runningMax)) continue;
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
            // Dead weight, only for a run still waiting on the fresh read, re-checked against the same GraphQL snapshot: a plain
            // cancel at any age, the newest too. A run that started since goes to the jobs and age checks.
            if (dead.Contains(entry.Id) && status is ("queued" or "waiting" or "pending") &&
                Dead(Text(Field(run, "head_sha")), Text(Field(run, "head_branch"))) is { } reason)
            {
                var deadWhat = $"run {entry.Id} ({status}, {(int)Math.Round((now - since).TotalMinutes, MidpointRounding.ToEven)} min, dead weight: {reason})";
                if (dryRun) lines.Add($"would cancel {deadWhat}");
                // With the Dec 15 rules (a holder file), nothing of it runs, so force: a plain cancel leaves its always() judge
                // waiting in the lock queue.
                else Post(entry.Id, locks ? "force-cancel" : "cancel", deadWhat);
                continue;
            }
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
            // The merge job (merge-rule.yml's merge-step-v1, after a finished judge) queued for a runner holds the one merge-step
            // group, and its 5-minute timeout starts only on a runner: seen so on sweeps holderMax apart, its run is
            // force-cancelled, as a judge's is. Safe: GitHub's merge is atomic and the next merge job reads everything again.
            // One waiting in the group, or merging, is left alone.
            if (locks && state is ("completed" or "") && jobs?.FirstOrDefault(x => Text(Field(x, "name")) is MergeJob or CarryJob && Text(Field(x, "status")) != "completed") is { ValueKind: JsonValueKind.Object } merger)
            {
                if (status == "queued" && Text(Field(merger, "status")) == "queued" && Field(merger, "id") is { } mergerId)
                {
                    var job = Number(mergerId);
                    seenJudges.Add(job);
                    var first = holders.TryGetValue(job, out var seenAt) ? seenAt.Seen : now;
                    stillHeld[job] = (first, entry.Id);
                    var holdWhat = $"run {entry.Id} ({status}, {(Text(Field(merger, "name")) == CarryJob ? "carry job" : "merge job")} {job} holding the {(Text(Field(merger, "name")) == CarryJob ? "merge-rule" : "merge-step")} group queued for a runner since at least {first:yyyy-MM-dd'T'HH:mm'Z'})";
                    if ((now - first).TotalMinutes >= holderMax && dryRun) lines.Add($"would force-cancel {holdWhat}");
                    else if ((now - first).TotalMinutes >= holderMax) Post(entry.Id, "force-cancel", holdWhat);
                }
                continue;
            }
            var unstarted = jobs is { Count: 0 } && status is "queued" or "waiting" or "pending";
            if (jobs is null || Field(parsed, "total_count") is not { ValueKind: JsonValueKind.Number } c || !c.TryGetInt32(out var jobCount) ||
                jobCount != jobs.Count || !(unstarted || state is "queued" or "waiting" or "pending" || started is not null))
            { lines.Add($"skipped run {entry.Id} ({status}): its jobs gave no complete judge evidence; never cancelled blind"); continue; }
            var running = started is not null;
            foreach (var judge in judges) if (Field(judge, "id") is { } judgeId) seenJudges.Add(Number(judgeId));
            // A judge queued for a runner holds the lock (its run is listed queued); seen so on two sweeps holderMax apart, it is
            // stuck, the newest per key too: nothing of it has started.
            if (locks && !running && status == "queued" && state == "queued" && Field(judges[0], "id") is { } jobId)
            {
                var job = Number(jobId);
                var first = holders.TryGetValue(job, out var seenAt) ? seenAt.Seen : now;
                stillHeld[job] = (first, entry.Id);
                if ((now - first).TotalMinutes >= holderMax)
                {
                    var holdWhat = $"run {entry.Id} ({status}, judge {job} holding the lock queued for a runner since at least {first:yyyy-MM-dd'T'HH:mm'Z'})";
                    if (dryRun) lines.Add($"would force-cancel {holdWhat}");
                    else Post(entry.Id, "force-cancel", holdWhat);
                    continue;
                }
            }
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
            // With the Dec 15 rules, a run that hasn't started is forced: its always() judge survives a plain cancel in the lock
            // queue. A running one is cancelled, and forced only past twice its limit.
            Post(entry.Id, locks && !running || age > 2 * limit ? "force-cancel" : "cancel", what);
        }
        // Remember the ghosts still listed; a save that fails still prints every action above, and fails the sweep.
        if (ghostFile.Length > 0 && !dryRun)
            try
            {
                File.WriteAllLines(ghostFile, ghosts.Where(g => partial || listed.Contains(g)).Concat(newGhosts).Distinct().Order()
                    .Select(g => g.ToString(CultureInfo.InvariantCulture)), new UTF8Encoding(false));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; lines.Add($"FAILED to save the ghost file: {Diagnostic(e.Message)}"); }
        if (holderFile.Length > 0 && !dryRun)
            try
            {
                foreach (var (job, held) in holders)
                    if (!seenJudges.Contains(job) && held.Run != 0 && (partial || listed.Contains(held.Run))) stillHeld.TryAdd(job, held);
                File.WriteAllLines(holderFile, stillHeld.OrderBy(h => h.Key).Select(h =>
                    $"{h.Key.ToString(CultureInfo.InvariantCulture)} {h.Value.Seen.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'} {h.Value.Run.ToString(CultureInfo.InvariantCulture)}"),
                    new UTF8Encoding(false));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; lines.Add($"FAILED to save the holder file: {Diagnostic(e.Message)}"); }
        if (known > 0) lines.Add($"skipped {known} run(s) GitHub said earlier were never queued (no call)");
        if (old > 0) lines.Add($"skipped {old} run(s) older than {IgnoreOlderThanDays} days outright (ghosts GitHub still lists)");
        if (deferred > 0) lines.Add($"budget: {deferred} more run(s) left for the next sweep (at most {MaxReads} run and jobs reads per sweep, 2 per run)");
        return new(acted, failed, lines);
    }
}

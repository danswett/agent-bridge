using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class PublishPendingCommand
{
    const string Usage = "  publish-pending --repository OWNER/REPO [--workflow ci.yml] [--version-prefix 0.1.] [--wait-minutes 0] [--release-train true|false] [--train-pool release|hosted] [--wake EVENT]\n";
    // The longest a run woken by CI may stay to see the 15-minute window open (the spacing itself, plus a minute).
    const int MaxWaitMinutes = 16;
    // The release train's cadence (validation-rings design §3.10): the release dispatch of main's newest green commit once the newest release is this old.
    internal static readonly TimeSpan TrainInterval = TimeSpan.FromHours(4);
    // How far behind main's head the train may reach for a green commit (Eng R3, Dec 17).
    static readonly TimeSpan MaxBehind = TimeSpan.FromHours(8);
    // An open window held only by a red, stale or missing daily ring: the train checks again this soon, chaining as for the window
    // (#10375), since the ring's fix may be a scheduled CI or Ring run that wakes no check, and an idle main would wait on the schedule.
    static readonly TimeSpan RingRetry = TimeSpan.FromMinutes(30);
    // A release run still going is rechecked this often; a re-read that fails after a sleep is retried this often within the budget.
    static readonly TimeSpan ReleaseRetry = TimeSpan.FromMinutes(10);
    static readonly TimeSpan ReadRetry = TimeSpan.FromMinutes(1);
    // A compare's workflow files (#9490), or its whole list when GitHub cut it at 300 and one may hide; ci.yml's plan guard reads the same.
    internal const string WorkflowChanges = """if (.files | length) >= 300 then "over 300 files" else ([.files[].filename | select(startswith(".github/workflows/"))] | join(" ")) end""";
    [QualityCommand("publish-pending", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, Execute, () => DateTimeOffset.Now, Thread.Sleep);

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, (int Exit, string Output)> execute, DateTimeOffset now) =>
        Run(args, output, execute, () => now, _ => { });

    // With --wait-minutes N, a deferred publish whose window opens within N minutes of the start is waited for and checked once
    // more, so a run woken by main's CI publishes as soon as the spacing allows rather than at the next scheduled check, which
    // GitHub may delay by hours.
    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, (int Exit, string Output)> execute, Func<DateTimeOffset> clock, Action<TimeSpan> sleep)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
                if (args[i] is not ("--repository" or "--workflow" or "--version-prefix" or "--wait-minutes" or "--release-train" or "--train-pool" or "--wake") ||
                    i + 1 == args.Count || !options.TryAdd(args[i], args[++i]))
                    throw new ArgumentException(Usage.Trim());
            if (!options.TryGetValue("--repository", out var repository) || string.IsNullOrWhiteSpace(repository))
                throw new ArgumentException(Usage.Trim());
            var budget = TimeSpan.Zero;
            if (options.TryGetValue("--wait-minutes", out var minutes))
            {
                if (!int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count > MaxWaitMinutes)
                    throw new ArgumentException($"--wait-minutes takes 0 to {MaxWaitMinutes}");
                budget = TimeSpan.FromMinutes(count);
            }
            var workflow = options.GetValueOrDefault("--workflow", "ci.yml");
            var prefix = options.GetValueOrDefault("--version-prefix", "0.1.");
            var train = options.GetValueOrDefault("--release-train", "");
            if (train is not ("" or "true" or "false")) throw new ArgumentException("--release-train takes true or false");
            // Where the train's plan, Windows product shards, product-complete and light jobs run: the release pool (use_ab_ci,
            // the default) or hosted runners. Dec 23: a Windows shard took 6.4 minutes hosted, and the pool's two runners take nine in turn.
            var pool = options.GetValueOrDefault("--train-pool", "release");
            if (pool is not ("release" or "hosted")) throw new ArgumentException("--train-pool takes release or hosted");
            if (options.TryGetValue("--wake", out var wake))
            {
                if (!Regex.IsMatch(wake, @"\A[a-z_]{1,40}\z")) throw new ArgumentException("--wake takes the event's name");
                output.WriteLine($"woken by {wake}");
            }
            if (train == "true")
            {
                // On the train a push publishes nothing, so there is no deferred publish to re-run: only the train to dispatch. A train
                // that waits for its window sleeps toward it within the budget, then chains the next check (#10362): Dec 27, GitHub's
                // schedule gapped about 4 hours and the train missed its 09:35Z window.
                var begun = clock();
                var now = begun;
                DateTimeOffset? known = null;
                while (true)
                {
                    string said;
                    TimeSpan? window;
                    try
                    {
                        said = Train(repository, workflow, pool == "release", execute, now, out window);
                    }
                    catch (Exception e) when (known is { } deadline && Transient(e))
                    {
                        // A failed re-read after a sleep keeps the known deadline: retry each minute within the budget, then chain, so a
                        // transient API failure doesn't end the chain and leave quiet main to cron.
                        output.WriteLine($"::warning::couldn't re-read the train: {e.Message}; retrying");
                        var remaining = budget - (clock() - begun);
                        if (remaining <= TimeSpan.Zero)
                        {
                            output.WriteLine(NextCheck(repository, execute, deadline));
                            return 0;
                        }
                        sleep(remaining < ReadRetry ? remaining : ReadRetry);
                        now = clock();
                        continue;
                    }
                    // The window is due from the pass's start. The clock is read once after Train, so slow API calls are charged to the
                    // budget and both spans come from one read: a runner preempted between two reads at the budget's edge would sleep a
                    // negative span.
                    DateTimeOffset? due = window is { } wait ? now + wait : null;
                    var after = clock();
                    output.WriteLine(said);
                    if (due is not { } at) return 0;
                    known = at;
                    var left = budget - (after - begun);
                    if (left <= TimeSpan.Zero)
                    {
                        output.WriteLine(NextCheck(repository, execute, at));
                        return 0;
                    }
                    var span = at - after;
                    if (span < TimeSpan.Zero) span = TimeSpan.Zero;
                    if (span > left)
                    {
                        // The due time is past the budget: spend it, then chain without re-reading, since nothing is due yet. A chained run
                        // starts its own retry, so a red ring is re-read about once per run (every 16 minutes) while the train waits.
                        sleep(left);
                        output.WriteLine(NextCheck(repository, execute, at));
                        return 0;
                    }
                    sleep(span);
                    now = clock();
                }
            }
            var start = clock();
            var message = Pending(repository, workflow, prefix, execute, start, out var opens);
            while (opens is { } wait && clock() - start + wait <= budget)
            {
                output.WriteLine(message);
                sleep(wait);
                message = Pending(repository, workflow, prefix, execute, clock(), out opens);
            }
            output.WriteLine(message);
        }
        catch (Exception e) when (Transient(e))
        {
            output.WriteLine($"::warning::nothing re-run this time: {e.Message}; the next check tries again");
        }
        return 0;
    }

    static bool Transient(Exception e) => e is ArgumentException or FormatException or InvalidOperationException
        or JsonException or OverflowException or KeyNotFoundException or IOException or System.ComponentModel.Win32Exception;

    static string Pending(string repository, string workflow, string prefix,
        Func<IReadOnlyList<string>, (int Exit, string Output)> execute, DateTimeOffset now, out TimeSpan? opens)
    {
        opens = null;
        string Call(string[] args, string? failure = null)
        {
            var result = execute(args);
            if (result.Exit != 0)
                throw new InvalidOperationException(failure ?? $"gh {args[0]} {args[1]} failed ({result.Exit})");
            return result.Output;
        }
        JsonElement[] Read(string path, string query, bool paginate = false) =>
            Call(paginate ? ["api", path, "--paginate", "--jq", query] : ["api", path, "--jq", query])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => !string.IsNullOrWhiteSpace(line))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        var root = $"repos/{repository}";
        var runs = Read($"{root}/actions/workflows/{workflow}/runs?branch=main&event=push&per_page=30",
            ".workflow_runs[] | {id, run_number, run_attempt, head_sha, status, conclusion, created_at}");
        JsonElement? green = null;
        JsonElement publish = default;
        foreach (var run in runs.Where(r => Equal(Text(r, "status"), "completed")).OrderByDescending(r => Number(r, "run_number")).Take(5))
        {
            var jobs = Read($"{root}/actions/runs/{Number(run, "id")}/jobs?filter=latest&per_page=100", ".jobs[] | {id, name, conclusion}");
            var gates = jobs.Where(j => Text(j, "name") == "quality-gate" && Equal(Text(j, "conclusion"), "success")).ToArray();
            var publishes = jobs.Where(j => Text(j, "name") == "publish" && Equal(Text(j, "conclusion"), "success")).ToArray();
            if (gates.Length == 1 && publishes.Length == 1) { green = run; publish = publishes[0]; break; }
        }
        if (green is not { } selected) return "no finished run of main's newest 5 built, checked and handed its app to publish";
        var number = Number(selected, "run_number");
        foreach (var run in runs)
            if (Number(run, "run_number") > number && !Equal(Text(run, "status"), "completed") &&
                now - DateTimeOffset.Parse(Text(run, "created_at"), CultureInfo.InvariantCulture) < TimeSpan.FromHours(3))
                return $"run {Number(run, "run_number")} is still going and may publish first";
        var version = prefix + number.ToString(CultureInfo.InvariantCulture);
        var semver = Regex.Match(version, @"\A(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z");
        if (!semver.Success || semver.Groups[4].Value.Split('.').Any(part => part.Length > 1 && part[0] == '0' && part.All(char.IsAsciiDigit)))
            throw new FormatException($"Invalid semantic version: {version}");
        var core = new Version(int.Parse(semver.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(semver.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(semver.Groups[3].Value, CultureInfo.InvariantCulture));
        var tagged = Call(["api", $"{root}/git/matching-refs/tags/v{version}", "--jq", ".[].ref"], $"couldn't read v{version}'s tag");
        if (tagged.Split('\n').Any(tag => Equal(tag.TrimEnd('\r'), $"refs/tags/v{version}")))
            return $"v{version} is tagged already; nothing to re-run";
        var attempts = Number(selected, "run_attempt");
        if (attempts >= 5) return $"::warning::run {number} was run {attempts} times; not re-running its publish again (v{version} stays unpublished until a later run, or Quality, publishes)";
        var releases = Read($"{root}/releases?per_page=100", ".[] | {id, tag_name, draft, prerelease, published_at}", true);
        var released = releases.Where(r => !r.GetProperty("draft").GetBoolean() && Regex.IsMatch(Text(r, "tag_name"), @"\Av(\d+\.\d+\.\d+)\z", RegexOptions.IgnoreCase))
            .Select(r => Version.Parse(Text(r, "tag_name")[1..])).OrderDescending().ToArray();
        if (released.Length > 0 && released[0] >= core)
            return $"v{version}, main's newest green run's, is released or behind v{released[0]}";
        if (released.Length > 0)
        {
            var tag = released[0];
            var reference = Call(["api", $"{root}/git/ref/tags/v{tag}", "--jq", ".object.type, .object.sha"], $"couldn't read v{tag}'s commit")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToArray();
            if (reference.Length != 2 || reference[0] != "commit" || !Regex.IsMatch(reference[1], @"\A[0-9a-f]{40}\z"))
                throw new InvalidOperationException($"couldn't read v{tag}'s commit");
            var sha = Text(selected, "head_sha");
            var ancestry = Call(["api", $"{root}/compare/{reference[1]}...{sha}", "--jq", ".status"], $"couldn't compare {sha} with v{tag}'s commit").TrimEnd('\r', '\n');
            if (ancestry != "ahead") return $"{sha} doesn't follow v{tag}'s commit ({ancestry})";
        }
        (string Tag, DateTimeOffset At)? newest = null;
        foreach (var release in releases.Where(r => !r.GetProperty("draft").GetBoolean()))
        {
            var tag = Text(release, "tag_name");
            var timestamp = Text(release, "published_at");
            if (!DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                throw new InvalidOperationException($"couldn't read {tag}'s publication time ('{timestamp}')");
            if (at > now) throw new InvalidOperationException($"{tag}'s publication time {at:o} is in the future");
            if (newest is null || at > newest.Value.At) newest = (tag, at);
        }
        if (newest is { } latest && now - latest.At < TimeSpan.FromMinutes(15))
        {
            // A few seconds past the window, so the next check is never still inside it.
            opens = TimeSpan.FromMinutes(15) - (now - latest.At) + TimeSpan.FromSeconds(5);
            return $"v{version} waits: {latest.Tag} was published {(now - latest.At).TotalMinutes:N1} minutes ago";
        }
        Call(["api", "-X", "POST", $"{root}/actions/jobs/{Number(publish, "id")}/rerun"], $"re-running run {number}'s publish job failed");
        return $"re-ran run {number}'s publish job for v{version}";
    }

    // A waiting train's next check is this workflow dispatched again, unless one is queued already: GitHub's schedule may gap for hours.
    // Only a queued schedule or dispatch run counts: a CI or Full wake's job may be skipped by its if:, so it isn't a check.
    static string NextCheck(string repository, Func<IReadOnlyList<string>, (int Exit, string Output)> execute, DateTimeOffset opens)
    {
        var path = $"repos/{repository}/actions/workflows/publish-pending.yml";
        var queued = execute(["api", $"{path}/runs?per_page=30", "--jq",
            ".workflow_runs[] | select(.status != \"completed\" and .status != \"in_progress\" and (.event == \"schedule\" or .event == \"workflow_dispatch\")) | {id}"]);
        if (queued.Exit != 0) throw new InvalidOperationException("couldn't read the queued checks");
        var first = queued.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        if (first is not null) return $"the next check is queued already (run {Number(JsonSerializer.Deserialize<JsonElement>(first), "id")})";
        if (execute(["api", "-X", "POST", $"{path}/dispatches", "-f", "ref=main"]).Exit != 0)
            throw new InvalidOperationException("couldn't dispatch the next check");
        return $"dispatched the next check; the window opens at {opens.ToUniversalTime():yyyy-MM-dd HH:mm}Z";
    }

    // With AB_CI_RELEASE_TRAIN on, the release dispatch (release=train; use_ab_ci, the release pool, unless --train-pool hosted) of the newest commit on main's
    // first-parent line whose R0 (the workflow's push run) and R1 (Full <sha>) passed, once the newest release is TrainInterval old
    // (validation-rings design §3.10, Fable plan 6.1; Eng R3's Dec 17 conditions). Main's head itself was green 12% of the time, so a
    // head-only train rarely left. The walk goes back from the head and stops at the latest release (nothing newer is green), past a
    // revert (a commit older than a revert may carry what it reverted), or 8 hours behind the head. It also needs the latest finished
    // daily ring not red, the commit to follow the latest release, and no release run going. The plan job's guard checks the commit's
    // rings, its place on main and the release again, and publish checks it is still on main's first-parent line with no revert after
    // it, so this only spares a refused run. One train per commit: one whose plan passed the guard and then failed waits for a newer
    // green commit, or Quality; one the guard refused may go again, at most once an hour.
    static string Train(string repository, string workflow, bool releasePool, Func<IReadOnlyList<string>, (int Exit, string Output)> execute, DateTimeOffset now,
        out TimeSpan? opens)
    {
        opens = null;
        string Call(string[] args, string failure)
        {
            var result = execute(args);
            if (result.Exit != 0) throw new InvalidOperationException(failure);
            return result.Output;
        }
        JsonElement[] Read(string path, string query, string what, bool paginate = false) =>
            Call(paginate ? ["api", path, "--paginate", "--jq", query] : ["api", path, "--jq", query], $"couldn't read {what}")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => !string.IsNullOrWhiteSpace(line))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        var root = $"repos/{repository}";
        var releases = Read($"{root}/releases?per_page=100", ".[] | {tag_name, draft, published_at}", "the releases", true)
            .Where(r => !r.GetProperty("draft").GetBoolean()).ToArray();
        (string Tag, DateTimeOffset At)? newest = null;
        foreach (var release in releases)
        {
            var tag = Text(release, "tag_name");
            var timestamp = Text(release, "published_at");
            if (!DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                throw new InvalidOperationException($"couldn't read {tag}'s publication time ('{timestamp}')");
            if (at > now) throw new InvalidOperationException($"{tag}'s publication time {at:o} is in the future");
            if (newest is null || at > newest.Value.At) newest = (tag, at);
        }
        (string Head, string? Latest, string? Released) Tip()
        {
            var tip = Call(["api", $"{root}/commits/main", "--jq", ".sha"], "couldn't read main's head").Trim();
            if (!Regex.IsMatch(tip, @"\A[0-9a-f]{40}\z")) throw new InvalidOperationException($"main's head is '{tip}', not a commit");
            var tag = releases.Select(r => Text(r, "tag_name")).Where(t => Regex.IsMatch(t, @"\Av\d+\.\d+\.\d+\z"))
                .OrderByDescending(t => Version.Parse(t[1..])).FirstOrDefault();
            return (tip, tag, tag is null ? null : Call(["api", $"{root}/commits/{tag}", "--jq", ".sha"], $"couldn't read {tag}'s commit").Trim());
        }
        if (newest is { } last && now - last.At < TrainInterval)
        {
            // Only a head the latest release isn't yet is worth waking for when the window opens (5 seconds after, so it has).
            var (tipHead, _, tipReleased) = Tip();
            if (tipReleased != tipHead) opens = last.At + TrainInterval - now + TimeSpan.FromSeconds(5);
            return $"the train waits: {last.Tag} was published {(now - last.At).TotalHours:N1} hours ago; the next may leave from {(last.At + TrainInterval).ToUniversalTime():yyyy-MM-dd HH:mm}Z";
        }
        var since = (now - TimeSpan.FromHours(24)).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var dispatched = Read($"{root}/actions/workflows/{workflow}/runs?branch=main&event=workflow_dispatch&created=%3E%3D{since}&per_page=100",
            ".workflow_runs[] | {id, display_title, status, conclusion, created_at}", "the release runs", true);
        foreach (var run in dispatched)
            if (Text(run, "display_title").StartsWith("Release ", StringComparison.Ordinal) && !Equal(Text(run, "status"), "completed"))
            {
                // A temporary hold: a release finishing on main doesn't wake this workflow, so recheck later rather than stop the chain.
                opens = ReleaseRetry;
                return $"release run {Number(run, "id")} ({Text(run, "display_title")}) is still going";
            }
        var (head, latest, released) = Tip();
        if (released == head) return $"{head} is released already as {latest}";
        // One page each: 100 commits and 100 push runs cover 8 hours of main many times over.
        var commits = Read($"{root}/commits?sha={head}&per_page=100",
            ".[] | {sha, parents: [.parents[].sha], date: .commit.committer.date, subject: (.commit.message | split(\"\\n\")[0])}", "main's commits")
            .ToDictionary(c => Text(c, "sha"), StringComparer.Ordinal);
        var r0 = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var run in Read($"{root}/actions/workflows/{workflow}/runs?branch=main&event=push&per_page=100",
            ".workflow_runs[] | {head_sha, status, conclusion}", "main's R0 runs"))
            r0.TryAdd(Text(run, "head_sha"), State(run));
        // R1 is main's pushed FULL run for the commit, or the one this dispatched on train/<sha> for a commit whose pushed run stood down (#9170).
        var r1 = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var run in Read($"{root}/actions/workflows/full.yml/runs?per_page=100", ".workflow_runs[] | {display_title, head_branch, status, conclusion}", "the Full runs"))
            if (Text(run, "display_title") is var title && title.StartsWith("Full ", StringComparison.Ordinal) &&
                Text(run, "head_branch") is var branch && (branch == "main" || branch == "train/" + title[5..]) &&
                !Equal(Text(run, "conclusion"), "skipped") && !Equal(Text(run, "conclusion"), "cancelled"))
                r1.TryAdd(title[5..], State(run));
        var trains = Read($"{root}/git/matching-refs/heads/train/", ".[] | {ref}", "the train refs")
            .Select(r => Text(r, "ref")["refs/heads/train/".Length..]).ToHashSet(StringComparer.Ordinal);
        var walked = new HashSet<string>(StringComparer.Ordinal);
        string? untested = null;
        string? candidate = null;
        var behind = 0;
        var stop = "past the 100 commits read";
        DateTimeOffset? headAt = null;
        for (var sha = head; ; behind++)
        {
            if (!commits.TryGetValue(sha, out var commit)) break;
            var at = DateTimeOffset.Parse(Text(commit, "date"), CultureInfo.InvariantCulture);
            headAt ??= at;
            if (sha == released) { stop = $"back to {latest}"; break; }
            if (headAt.Value - at > MaxBehind) { stop = $"back {MaxBehind.TotalHours:N0} hours"; break; }
            walked.Add(sha);
            if (Equal(r0.GetValueOrDefault(sha, "none"), "success") && Equal(r1.GetValueOrDefault(sha, "none"), "success")) { candidate = sha; break; }
            // The newest FAST-green commit with no FULL verdict yet: the train starts FULL for it if nothing qualifies.
            if (untested is null && Equal(r0.GetValueOrDefault(sha, "none"), "success") && !Equal(r1.GetValueOrDefault(sha, "none"), "failure")
                && !Equal(r1.GetValueOrDefault(sha, "none"), "timed_out")) untested = sha;
            if (Text(commit, "subject").StartsWith("Revert ", StringComparison.Ordinal)) { stop = $"back to the revert {sha}"; break; }
            if (commit.GetProperty("parents").EnumerateArray().FirstOrDefault() is not { ValueKind: JsonValueKind.String } parent) break;
            sha = parent.GetString()!;
        }
        // A train/<sha> ref goes once its FULL run failed, its commit fell off the walk (released, past a revert or 8 hours), or its train
        // ran; one with FULL still going or green and no train yet stays (Eng R7b's conditions for #9170).
        foreach (var sha in trains)
        {
            var full = r1.GetValueOrDefault(sha, "none");
            if (walked.Contains(sha) && !Equal(full, "failure") && !Equal(full, "timed_out") &&
                !dispatched.Any(r => Text(r, "display_title") == $"Release train {sha}" && Equal(Text(r, "status"), "completed")))
                continue;
            Call(["api", "-X", "DELETE", $"{root}/git/refs/heads/train/{sha}"], $"deleting train/{sha} failed");
        }
        // #9490: the train runs main's workflow on the candidate's checkout, so a workflow changed since then passes options the candidate's
        // tools don't know (8304b85: --first-classes, every shard red). The plan guard refuses it too; here the train waits instead. Checked
        // before the #9170 fallback so a skewed older candidate can't hold back FULL for a newer FAST-green commit after the change.
        string? skew = null;
        if (candidate is not null && candidate != head)
        {
            var changed = Call(["api", $"{root}/compare/{candidate}...{head}", "--jq", WorkflowChanges], $"couldn't compare {candidate} with main's head {head}").Trim();
            if (changed.Length > 0)
            {
                skew = $"the train waits: main's workflows changed after {candidate} ({changed}), and a train runs main's workflow on its commit (#9490); it waits for a green commit after them";
                if (untested is null || untested == candidate || (untested != head &&
                    Call(["api", $"{root}/compare/{untested}...{head}", "--jq", WorkflowChanges], $"couldn't compare {untested} with main's head {head}").Trim().Length > 0))
                    return skew;
                candidate = null;
            }
        }
        if (candidate is null)
        {
            var waits = skew ?? $"no commit on main's line from its head {head} (R0 {r0.GetValueOrDefault(head, "none")}, R1 {r1.GetValueOrDefault(head, "none")}) {stop} ({behind} commits) has R0 and R1 green; the train waits";
            // Main's pushed FULL runs stand down for main's newer head, so a busy main gives no commit both rings (no train Dec 19-21).
            // Start FULL by hand on train/<sha> for the newest FAST-green commit and return; a later check dispatches it once green.
            if (untested is null) return waits;
            if (trains.Contains(untested) || r1.ContainsKey(untested))
                return $"{waits} for FULL on {untested} (R1 {r1.GetValueOrDefault(untested, "requested")})";
            Call(["api", "-X", "POST", $"{root}/git/refs", "-f", $"ref=refs/heads/train/{untested}", "-f", $"sha={untested}"], $"creating train/{untested} failed");
            Call(["api", "-X", "POST", $"{root}/actions/workflows/full.yml/dispatches", "-f", $"ref=train/{untested}"], $"dispatching FULL for {untested} failed");
            return $"{waits}; started FULL (R1) for {untested} on train/{untested}";
        }
        foreach (var run in dispatched.Where(r => Text(r, "display_title") == $"Release train {candidate}"))
        {
            var id = Number(run, "id");
            if (now - DateTimeOffset.Parse(Text(run, "created_at"), CultureInfo.InvariantCulture) < TimeSpan.FromHours(1))
                return $"the train ran for {candidate} less than an hour ago (run {id}, {Text(run, "conclusion")})";
            var plan = Read($"{root}/actions/runs/{id}/jobs?filter=latest&per_page=100", ".jobs[] | {name, conclusion}", $"run {id}'s jobs")
                .FirstOrDefault(j => Text(j, "name") == "plan");
            if (plan.ValueKind != JsonValueKind.Undefined && Equal(Text(plan, "conclusion"), "success"))
                return $"the train ran for {candidate} already (run {id}, {Text(run, "conclusion")}); it waits for a newer green commit";
        }
        var rings = Read($"{root}/actions/workflows/{workflow}/{DailyRing.Schedule}", $".workflow_runs[] | {DailyRing.Select} | {{id, conclusion, created_at}}", "the daily ring")
            .Concat(Read($"{root}/actions/workflows/{workflow}/{DailyRing.Dispatch}", $".workflow_runs[] | {DailyRing.Select} | {{id, conclusion, created_at}}", "the Ring dispatches"));
        var (daily, stale) = DailyRing.Newest(rings, r => Text(r, "created_at"), r => Text(r, "conclusion"), now);
        if (stale is not null)
        {
            opens = RingRetry;
            return stale;
        }
        if (Text(daily!.Value, "conclusion") is var ring && (Equal(ring, "failure") || Equal(ring, "timed_out")))
        {
            // The permanent win-arm64 waiver (#2454): a daily ring red only on those legs isn't red (Dec 15: one
            // app-installer (win-arm64) failure held the train 20 hours). The plan guard reads it the same way.
            var failed = Equal(ring, "failure")
                ? Read($"{root}/actions/runs/{Number(daily.Value, "id")}/jobs?filter=latest&per_page=100", ".jobs[] | {name, conclusion}", "the daily ring's jobs", true)
                    .Where(j => Equal(Text(j, "conclusion"), "failure") || Equal(Text(j, "conclusion"), "timed_out")).Select(j => Text(j, "name")).ToList()
                : [];
            if (failed.Count == 0 || failed.Any(name => !Arm64Waiver.Waivable.Contains(name, StringComparer.Ordinal)))
            {
                opens = RingRetry;
                return $"the latest daily whole ring is {ring}; the train waits for it to pass";
            }
        }
        if (released is not null)
        {
            var ancestry = Call(["api", $"{root}/compare/{released}...{candidate}", "--jq", ".status"], $"couldn't compare {candidate} with {latest}'s commit").Trim();
            if (ancestry != "ahead") return $"{candidate} doesn't follow {latest}'s commit ({ancestry})";
        }
        Call(["api", "-X", "POST", $"{root}/actions/workflows/{workflow}/dispatches", "-f", "ref=main", "-f", "inputs[release]=train", "-f", $"inputs[use_ab_ci]={(releasePool ? "true" : "false")}",
            "-f", $"inputs[commit]={candidate}"], "dispatching the release train failed");
        return $"dispatched the release train for {candidate}, {behind} commits behind main's head {head} (R0 and R1 green; newest release {newest?.Tag ?? "none"})";
    }

    static string State(JsonElement run) => Equal(Text(run, "status"), "completed") ? Text(run, "conclusion") : Text(run, "status");

    static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static string Text(JsonElement item, string name) => item.GetProperty(name).GetString() ?? "";
    static long Number(JsonElement item, string name) => item.GetProperty(name).GetInt64();
    static (int, string) Execute(IReadOnlyList<string> args)
    {
        // Inherit exactly the workflow's GH_TOKEN; never select the merge-rule posting identity.
        var start = new ProcessStartInfo("gh") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start gh.");
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout);
    }
}

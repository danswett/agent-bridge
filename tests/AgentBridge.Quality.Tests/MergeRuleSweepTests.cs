using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentBridge.Quality.Tests;

// Parity with the retired quality/test-merge-rule-sweep.ps1 (its workflow pins are ported below) for slice 2 (planning, dry run, cancel, force-cancel and ghosts), plus the
// port's fail-closed narrowings: the same offline stand-in for gh, which answers a run's re-read with its current state
// and records every POST in order.
public sealed class MergeRuleSweepTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
    readonly Dictionary<string, List<JsonObject>> runs = [];
    readonly Dictionary<long, JsonArray> jobs = [];
    readonly Dictionary<long, JsonObject> fresh = [];
    readonly Dictionary<long, string> cancelErrors = [], jobsBody = [];
    readonly Dictionary<string, string> listBody = [], commits = [];
    readonly HashSet<string> truncated = [];
    readonly List<string> calls = [], posts = [];
    List<long> jobsFail = [], refuse = [], runGetFail = [];
    Action? onPost;
    bool listFails;
    int remaining = 900;
    string? rateHeader = "X-Ratelimit-Remaining: {0}", graphqlBody;

    static string At(double minutes) => Now.AddMinutes(-minutes).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    // The judge is queued while its run waits and in progress (since runningMinutes ago, default its age) once it runs,
    // unless judgeQueued pins it.
    JsonObject Run(long id, double age, string path = MergeRuleSweepCommand.Workflow, int pr = 1, string head = "", double runningMinutes = -1,
        bool? judgeQueued = null, int attempt = 1, double attemptMinutes = -1, double updatedMinutes = -1, string branch = "")
    {
        var created = At(age);
        jobs[id] = [new JsonObject { ["name"] = "backstop", ["status"] = "completed", ["started_at"] = created },
            new JsonObject { ["id"] = id * 10 + 1, ["name"] = "merge-rule-scoped-v1", ["status"] = judgeQueued switch { true => "queued", false => "in_progress", _ => "auto" },
                ["started_at"] = judgeQueued == true ? created : At(runningMinutes >= 0 ? runningMinutes : age) }];
        var attemptStart = attemptMinutes >= 0 ? At(attemptMinutes) : created;
        return new JsonObject
        {
            ["id"] = id, ["path"] = path, ["created_at"] = created, ["run_started_at"] = attemptStart, ["run_attempt"] = attempt,
            ["updated_at"] = updatedMinutes >= 0 ? At(updatedMinutes) : attemptStart, ["head_sha"] = head.Length > 0 ? head : $"head{id}",
            ["head_branch"] = branch.Length > 0 ? branch : $"br{id}", ["pull_requests"] = pr == 0 ? new JsonArray() : new JsonArray(new JsonObject { ["number"] = pr }),
        };
    }
    JsonObject Keeper() => Run(99, 1);

    // A run's state now: as set in fresh, else as listed (in_progress wins).
    (string Status, JsonObject Run) Current(long id)
    {
        if (fresh.TryGetValue(id, out var f)) return ((string)f["status"]!, f);
        var hits = runs.SelectMany(kv => kv.Value.Where(r => (long)r["id"]! == id).Select(r => (kv.Key, r))).ToList();
        return hits.Any(h => h.Key == "in_progress") ? hits.First(h => h.Key == "in_progress") : hits[0];
    }

    (int, string, string) Gh(IReadOnlyList<string> args)
    {
        var a = string.Join(' ', args);
        calls.Add(a);
        Match m;
        if ((m = Regex.Match(a, @"^api (-i )?repos/o/r/actions/workflows/merge-rule\.yml/runs\?status=(\w+)&per_page=100&page=(\d+)$")).Success)
        {
            if (listFails) return (1, "", "");
            var every = runs.GetValueOrDefault(m.Groups[2].Value) ?? [];
            var page = every.Skip((int.Parse(m.Groups[3].Value) - 1) * 100).Take(100).Select(r => JsonNode.Parse(r.ToJsonString())).ToArray();
            var head = m.Groups[1].Length > 0
                ? "HTTP/2.0 200 OK\nX-Ratelimit-Limit: 1000\n" + (rateHeader is null ? "" : string.Format(rateHeader, remaining) + "\n") + "\n" : "";
            return (0, head + (listBody.GetValueOrDefault(m.Groups[2].Value) ??
                new JsonObject { ["total_count"] = every.Count, ["workflow_runs"] = new JsonArray(page) }.ToJsonString()), "");
        }
        if ((m = Regex.Match(a, @"^api -X POST repos/o/r/actions/runs/(\d+)/(force-)?cancel$")).Success)
        {
            var (id, force) = (long.Parse(m.Groups[1].Value), m.Groups[2].Length > 0);
            var error = cancelErrors.GetValueOrDefault(id) ?? (!force && refuse.Contains(id) ? "gh: Conflict (HTTP 409)" : null);
            posts.Add($"{(force ? "f" : "c")}:{id}{(error is null ? "" : "!")}");
            onPost?.Invoke();
            return error is null ? (0, "", "") : (1, "", error);
        }
        if ((m = Regex.Match(a, @"^api repos/o/r/actions/runs/(\d+)$")).Success)
        {
            var id = long.Parse(m.Groups[1].Value);
            if (runGetFail.Contains(id)) return (1, "", "gh: HTTP 502");
            var (status, run) = Current(id);
            var copy = JsonNode.Parse(run.ToJsonString())!.AsObject();
            copy["status"] = status;
            return (0, copy.ToJsonString(), "");
        }
        if ((m = Regex.Match(a, @"^api repos/o/r/actions/runs/(\d+)/(attempts/\d+/jobs\?|jobs\?filter=latest&)per_page=20$")).Success)
        {
            var id = long.Parse(m.Groups[1].Value);
            if (jobsBody.TryGetValue(id, out var body)) return (0, body, "");
            if (jobsFail.Contains(id)) return (1, "", "gh: HTTP 502");
            var list = JsonNode.Parse(jobs[id].ToJsonString())!.AsArray();
            foreach (var job in list.Where(j => (string?)j!["status"] == "auto")) job!["status"] = Current(id).Status == "in_progress" ? "in_progress" : "queued";
            return (0, new JsonObject { ["total_count"] = list.Count, ["jobs"] = list }.ToJsonString(), "");
        }
        // One query for every waiting run's head and its pull requests, as GitHub answers it. commits: sha -> nodes,
        // "null" (answered null) or "omit" (left out); a missing sha is answered null; a truncated sha has a next page.
        if ((m = Regex.Match(a, @"^api graphql -f query=query \{ repository\(owner: ""o"", name: ""r""\) \{ (.*) \} \}$")).Success)
        {
            if (graphqlBody is not null) return graphqlBody == "fail" ? (1, "", "gh: HTTP 502") : (0, graphqlBody, "");
            var repo = new JsonObject();
            foreach (Match c in Regex.Matches(m.Groups[1].Value, @"(c\d+): object\(oid: ""(\w+)""\) \{ \.\.\. on Commit \{ associatedPullRequests\(first: 5\) \{ totalCount pageInfo \{ hasNextPage \} nodes \{ number state headRefOid headRefName isCrossRepository \} \} \} \}"))
                if (commits.GetValueOrDefault(c.Groups[2].Value) is var v && v != "omit")
                {
                    var (nodes, more) = (v is null or "null" ? null : JsonNode.Parse($"[{v}]")!.AsArray(), truncated.Contains(c.Groups[2].Value));
                    repo[c.Groups[1].Value] = nodes is null ? null : new JsonObject { ["associatedPullRequests"] = new JsonObject {
                        ["totalCount"] = nodes.Count + (more ? 5 : 0), ["pageInfo"] = new JsonObject { ["hasNextPage"] = more }, ["nodes"] = nodes } };
                }
            return (0, new JsonObject { ["data"] = new JsonObject { ["repository"] = repo } }.ToJsonString(), "");
        }
        throw new InvalidOperationException("Unexpected fake gh request: " + a);
    }

    MergeRuleSweepCommand.Result Plan(bool dryRun = true, int maxPages = 5, string ghostFile = "") => MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now, dryRun, Gh, ghostFile, maxPages);
    MergeRuleSweepCommand.Result Sweep(string ghostFile = "") => Plan(dryRun: false, ghostFile: ghostFile);
    void Set(string status, params JsonObject[] list) => runs[status] = [.. list];
    void Reset() { runs.Clear(); calls.Clear(); posts.Clear(); cancelErrors.Clear(); commits.Clear(); truncated.Clear(); }
    // Every POST the fake saw, in order: "c:ID" a plain cancel, "f:ID" a force-cancel, "!" when GitHub refused it.
    string Writes() => string.Join(',', posts);
    int Calls(string pattern) => calls.Count(c => Regex.IsMatch(c, pattern));
    static int Lines(MergeRuleSweepCommand.Result r, string pattern) => r.Lines.Count(l => Regex.IsMatch(l, pattern));
    static string JobsJson(int total, string judge) => $$"""{"total_count":{{total}},"jobs":[{"name":"backstop","status":"completed"}{{judge}}]}""";
    static string Pr(int number, string state, string oid, string branch, bool cross = false) =>
        $$"""{"number":{{number}},"state":"{{state}}","headRefOid":"{{oid}}","headRefName":"{{branch}}","isCrossRepository":{{(cross ? "true" : "false")}}}""";

    // The merge job (after a finished judge) queued for a runner holds the one merge-step group, untimed until a runner takes
    // it: seen so on sweeps ten minutes apart its run is force-cancelled, however young. One waiting in the group, or merging,
    // is never cancelled and nothing is said of it; without the holder file the sweep stays the script's.
    [Fact]
    public void A_merge_job_queued_for_a_runner_across_sweeps_is_force_cancelled_and_one_waiting_or_merging_is_left_alone()
    {
        var holders = Path.GetTempFileName();
        try
        {
            JsonObject Merging(long id, double age, string merger)
            {
                var run = Run(id, age);
                jobs[id][1]!["status"] = "completed";
                jobs[id].Add(new JsonObject { ["id"] = id * 10 + 2, ["name"] = MergeRuleSweepCommand.MergeJob, ["status"] = merger });
                return run;
            }
            MergeRuleSweepCommand.Result At(double minutes) => MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now.AddMinutes(minutes), false, Gh, holderFile: holders, holderMax: 10);
            Set("queued", Merging(70, 2, "queued"));
            Assert.Equal(("", 0), (Writes(), At(0).Lines.Count));
            Assert.Equal($"702 {Now.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'} 70", Assert.Single(File.ReadAllLines(holders)));
            Assert.Equal(("", 0), (Writes(), At(9).Lines.Count));
            Assert.Equal((1, "f:70"), (Lines(At(10), @"^force-cancelled run 70 \(queued, merge job 702 holding the merge-step group queued for a runner since "), Writes()));

            foreach (var (status, merger) in new[] { ("pending", "pending"), ("in_progress", "in_progress"), ("queued", "pending") })
            {
                Reset(); File.WriteAllText(holders, "");
                Set(status, Merging(71, 40, merger));
                At(0);
                Assert.Equal((0, "", 0), (At(60).Lines.Count, Writes(), File.ReadAllLines(holders).Length));
            }
            // The carry job after a finished merge job waits in the global writer's group: queued for a runner, it is bounded the same way.
            Reset(); File.WriteAllText(holders, "");
            Set("queued", Merging(73, 2, "completed"));
            jobs[73].Add(new JsonObject { ["id"] = 733, ["name"] = MergeRuleSweepCommand.CarryJob, ["status"] = "queued" });
            At(0);
            Assert.Equal((1, "f:73"), (Lines(At(10), @"^force-cancelled run 73 \(queued, carry job 733 holding the merge-rule group queued for a runner since "), Writes()));
            Reset(); Set("queued", Merging(72, 40, "queued"));
            Assert.Equal((1, ""), (Lines(Sweep(), @"^skipped run 72 \(queued\): its jobs gave no complete judge evidence; never cancelled blind$"), Writes()));
        }
        finally { File.Delete(holders); }
    }

    // Dec 15: a judge held the global lock 2.7 h queued for a hosted runner, and every plain cancel left an always() judge
    // in the lock queue. With a holder file, a judge seen queued for a runner on sweeps holderMax apart is forced (the newest
    // too), and a run that hasn't started is forced, never plainly cancelled. Without one, the sweep stays the script's.
    [Fact]
    public void A_lock_holder_queued_for_a_runner_across_sweeps_is_force_cancelled_and_unstarted_runs_are_forced()
    {
        var holders = Path.GetTempFileName();
        try
        {
            Set("queued", Run(70, 40, judgeQueued: true));
            var first = MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now, false, Gh, holderFile: holders, holderMax: 10);
            Assert.Equal(("", 0), (Writes(), first.Acted));
            Assert.Equal($"701 {Now.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'} 70", Assert.Single(File.ReadAllLines(holders)));
            // Five minutes on it is not yet stuck; ten minutes after it was first seen it is, though it is the newest run.
            MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now.AddMinutes(5), false, Gh, holderFile: holders, holderMax: 10);
            Assert.Equal("", Writes());
            var stuck = MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now.AddMinutes(10), false, Gh, holderFile: holders, holderMax: 10);
            Assert.Equal(("f:70", 1), (Writes(), Lines(stuck, @"^force-cancelled run 70 \(queued, judge 701 holding the lock")));

            // A holder that got its runner is forgotten.
            Reset(); File.WriteAllText(holders, $"701 {Now.AddMinutes(-60).UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}\n");
            Set("in_progress", Run(70, 40, runningMinutes: 1));
            MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now, false, Gh, holderFile: holders, holderMax: 10);
            Assert.Equal(("", 0), (Writes(), File.ReadAllLines(holders).Length));

            // A young holder starts its clock at once, not after the waiting limit; a run GitHub lists pending (waiting in the
            // lock queue, whatever its judge says) is never a holder.
            Reset(); File.WriteAllText(holders, "");
            Set("queued", Run(72, 2, judgeQueued: true));
            Set("pending", Run(73, 2, pr: 2, judgeQueued: true));
            MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now, false, Gh, holderFile: holders, holderMax: 10);
            Assert.Equal(("", 0), (Writes(), Calls("/runs/73/")));
            Assert.Equal($"721 {Now.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'} 72", Assert.Single(File.ReadAllLines(holders)));

            // A sweep that can't read the holder's jobs keeps its first sighting while its run is listed; the next sweep that sees
            // it still queued, ten minutes on, forces it. Once its run is no longer listed it is forgotten.
            Reset(); File.WriteAllText(holders, "");
            Set("queued", Run(74, 40, judgeQueued: true));
            MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now, false, Gh, holderFile: holders, holderMax: 10);
            jobsFail = [74];
            MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now.AddMinutes(5), false, Gh, holderFile: holders, holderMax: 10);
            Assert.Equal(("", $"741 {Now.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'} 74"), (Writes(), Assert.Single(File.ReadAllLines(holders))));
            jobsFail = [];
            MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now.AddMinutes(10), false, Gh, holderFile: holders, holderMax: 10);
            Assert.Equal("f:74", Writes());
            Reset(); File.WriteAllText(holders, $"741 {Now.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'} 74\n");
            Set("pending", Keeper());
            MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now, false, Gh, holderFile: holders, holderMax: 10);
            Assert.Empty(File.ReadAllLines(holders));

            // A waiting run past its limit: forced with the holder file, plainly cancelled without it.
            Reset(); Set("pending", Run(71, 45), Keeper());
            MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now, false, Gh, holderFile: holders, holderMax: 10);
            Assert.Equal("f:71", Writes());
            Reset(); Set("pending", Run(71, 45), Keeper());
            Sweep();
            Assert.Equal("c:71", Writes());
        }
        finally { File.Delete(holders); }
    }

    // The workflow runs this command, with the holder rule, and not only on its cron (GitHub drops it under load): also when
    // CI's push run on main finishes, and only that run of CI.
    [Fact]
    public void The_sweep_workflow_runs_the_native_sweep_with_holders_on_its_cron_and_after_mains_ci()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule-sweep.yml")).ReplaceLineEndings("\n");
        var doc = new YamlDotNet.RepresentationModel.YamlStream();
        doc.Load(new StringReader(yaml));
        var workflow = (YamlDotNet.RepresentationModel.YamlMappingNode)doc.Documents[0].RootNode;
        YamlDotNet.RepresentationModel.YamlMappingNode Map(YamlDotNet.RepresentationModel.YamlNode n, string key) =>
            (YamlDotNet.RepresentationModel.YamlMappingNode)((YamlDotNet.RepresentationModel.YamlMappingNode)n)[key];
        static string Flow(YamlDotNet.RepresentationModel.YamlNode n) => "[" + string.Join(",", ((YamlDotNet.RepresentationModel.YamlSequenceNode)n).Children) + "]";

        // Nothing a fork can start: its cron, a dispatch, and CI's push run on main finishing (GitHub drops the cron under load).
        var on = Map(workflow, "on");
        Assert.Equal(["schedule", "workflow_dispatch", "workflow_run"], on.Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
        var run = Map(on, "workflow_run");
        Assert.Equal(("[CI]", "[completed]", "[main]"), (Flow(run["workflows"]), Flow(run["types"]), Flow(run["branches"])));
        // Off-minutes: GitHub drops schedules on the quarter hour under load.
        var cron = Assert.Single(((YamlDotNet.RepresentationModel.YamlSequenceNode)on["schedule"]).Children.Cast<YamlDotNet.RepresentationModel.YamlMappingNode>())["cron"].ToString();
        Assert.Equal("7,22,37,52 * * * *", cron);
        Assert.DoesNotContain(cron.Split(' ')[0].Split(',').Select(int.Parse), m => m % 15 == 0);

        // The least token: none at the top, the job actions: write, contents: read, pull-requests: read only; no secrets.
        Assert.Empty(Map(workflow, "permissions").Children);
        var job = Map(Map(workflow, "jobs"), "sweep");
        Assert.Equal(["actions=write", "contents=read", "pull-requests=read"],
            Map(job, "permissions").Children.Select(p => $"{p.Key}={p.Value}").Order(StringComparer.Ordinal));
        Assert.DoesNotContain("secrets.", yaml, StringComparison.Ordinal);
        // Its own group, never cancelling a sweep in flight.
        var concurrency = Map(workflow, "concurrency");
        Assert.Equal(("merge-rule-sweep", "false"), (concurrency["group"].ToString(), concurrency["cancel-in-progress"].ToString()));
        // Main's own checkout, no credentials kept; and only CI's push run on main from this repository starts it.
        var steps = ((YamlDotNet.RepresentationModel.YamlSequenceNode)job["steps"]).Children.Cast<YamlDotNet.RepresentationModel.YamlMappingNode>().ToList();
        var checkout = Assert.Single(steps, s => s.Children.TryGetValue("uses", out var u) && u.ToString().StartsWith("actions/checkout@", StringComparison.Ordinal));
        Assert.Equal(("main", "false"), (Map(checkout, "with")["ref"].ToString(), Map(checkout, "with")["persist-credentials"].ToString()));
        var condition = Regex.Replace(job["if"].ToString(), @"\s+", " ");
        Assert.Contains("github.event_name != 'workflow_run' || github.event.workflow_run.event == 'push' && github.event.workflow_run.head_branch == 'main' && github.event.workflow_run.head_repository.full_name == github.repository", condition, StringComparison.Ordinal);

        // The native sweep with the holder rule, never a script.
        Assert.Contains("agent-bridge-quality.dll merge-rule-sweep", yaml, StringComparison.Ordinal);
        Assert.Contains("--ghost-file .sweep/ghosts.txt --holder-file .sweep/holders.txt --holder-max-minutes 10", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain(".ps1", yaml, StringComparison.Ordinal);

        // Ghost and holder lists: the repository's pinned actions/cache, restored by prefix, saved under a key of their
        // contents, never one per run.
        Assert.Equal(4, Regex.Matches(yaml, @"uses: actions/cache/(restore|save)@55cc8345863c7cc4c66a329aec7e433d2d1c52a9 # v6\.1\.0").Count);
        foreach (var list in new[] { "ghosts", "holders" })
        {
            Assert.Contains($"          key: merge-rule-sweep-{list}-\n          restore-keys: merge-rule-sweep-{list}-\n", yaml, StringComparison.Ordinal);
            Assert.Contains($"          key: merge-rule-sweep-{list}-${{{{ hashFiles('.sweep/{list}.txt') }}}}\n", yaml, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("run_id", yaml, StringComparison.Ordinal);

        // The judge pattern matches every name merge-rule.yml's evaluate job renders, and not the backstop.
        // Only the job's name: a whole-file scan took the writer lock's group for a job name once the lock was
        // renamed 'merge-rule-writer-v2' (Dec 17, a run stuck holding the old one), and main went red on it.
        var mergeRule = File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule.yml")).ReplaceLineEndings("\n");
        var jobName = Regex.Match(Regex.Match(mergeRule, @"(?ms)^  evaluate:\n(.*?)(?=^  \S|\z)").Groups[1].Value, @"(?ms)^    name: >-\n(.*?)(?=^    \S)").Groups[1].Value;
        var names = Regex.Matches(jobName, @"'(merge-rule-[a-z]+-v\d+)'").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.True(names.Count >= 2);
        Assert.All(names, n => Assert.Matches(MergeRuleSweepCommand.Judge, n));
        Assert.DoesNotMatch(MergeRuleSweepCommand.Judge, "backstop");
    }

    [Fact]
    public void Plain_cancel_past_its_limit_force_cancel_past_twice_by_age_only_never_as_a_fallback()
    {
        Set("in_progress", Run(1, 40), Run(2, 200), Run(33, 35)); Set("queued", Run(3, 5), Run(4, 45)); Set("pending", Run(5, 31));
        var r = Sweep();
        Assert.Equal(("f:2,c:4,f:1,f:33,c:5", 5, 0), (Writes(), r.Acted, r.Failed));
        Assert.Equal(2, Lines(r, "^cancelled run [45] ")); Assert.Equal(3, Lines(r, "^force-cancelled run (1|2|33) "));
        Reset(); refuse = [7];
        Set("in_progress", Run(7, 50), Keeper());
        var acted = Sweep().Acted;
        Assert.Equal(("f:7", 1), (Writes(), acted));
        Reset(); cancelErrors[8] = "gh: HTTP 500";
        Set("in_progress", Run(8, 50), Keeper());
        r = Sweep();
        Assert.Equal(("f:8!", 1, 1), (Writes(), r.Failed, Lines(r, @"^FAILED to stop run 8 .*gh: HTTP 500$")));
    }

    [Fact]
    public void A_run_of_any_other_workflow_is_never_touched_and_a_run_listed_twice_is_acted_on_once()
    {
        Set("in_progress", Run(9, 50), Run(10, 50, ".github/workflows/ci.yml"), Run(11, 50, "merge-rule.yml"), Keeper());
        Sweep();
        Assert.Equal(("f:9", 0), (Writes(), Calls("/runs/1[01]")));
        var twice = Run(810, 45, judgeQueued: true);
        Reset(); Set("queued", twice, Keeper()); Set("pending", twice);
        var r = Sweep();
        Assert.Equal(("c:810", 1, 1), (Writes(), Calls("/runs/810/.*jobs"), Lines(r, "run 810 ")));
    }

    [Fact]
    public void Each_write_is_judged_on_a_fresh_read_of_the_run_and_its_attempt()
    {
        // Narrower than the script, which writes on what it listed: each of these would be cancelled on its listing.
        var moved = Run(900, 50, runningMinutes: 2);
        Set("queued", moved, Keeper());
        Set("pending", Run(950, 50, runningMinutes: 1));
        fresh[950] = Run(950, 50, runningMinutes: 1); fresh[950]["status"] = "in_progress";
        var attempt2 = Run(951, 90, attempt: 2, attemptMinutes: 1, judgeQueued: true);
        Set("waiting", Run(951, 90)); Set("requested", attempt2);
        fresh[951] = attempt2; attempt2["status"] = "queued";
        Set("in_progress", moved, Run(952, 45, judgeQueued: true)); runGetFail = [952];
        var r = Sweep();
        Assert.Equal(("", 0), (Writes(), Calls("POST")));
        Assert.Equal((1, 1), (Lines(r, "^skipped run 951: attempt 2 began after it was listed"), Lines(r, "^skipped run 952: it could not be re-read")));
    }

    [Fact]
    public void Re_reads_cost_two_of_the_20_reads_and_past_them_a_run_waits_for_the_next_sweep()
    {
        Set("queued", [.. Enumerable.Range(1, 12).Select(i => Run(100 + i, 45)), Keeper()]);
        var r = Sweep();
        Assert.Equal((string.Join(',', Enumerable.Range(101, 10).Select(i => $"c:{i}")), 1), (Writes(), Lines(r, "^budget: 2 more")));
        var twice = Run(901, 50, judgeQueued: true);
        Reset(); Set("queued", twice, Keeper()); Set("pending", twice);
        Set("in_progress", [.. Enumerable.Range(1, 10).Select(i => Run(700 + i, 100 + i, pr: 300 + i, runningMinutes: 1))]);
        r = Sweep();
        Assert.Equal(("", 10, 0, 1), (Writes(), Calls(@"/jobs\?"), Calls("/runs/901"), Lines(r, "^budget: 1 more")));
    }

    [Fact]
    public void A_dry_run_makes_the_same_reads_no_writes_and_lists_only_what_it_would_cancel()
    {
        Set("queued", Run(43, 45), Keeper(), Run(44, 10, pr: 13)); Set("in_progress", Run(45, 300));
        Assert.Equal(["would cancel run 45 (in_progress, 300 min, newest: no, over 15 min running)", "would cancel run 43 (queued, 45 min, newest: no, over 30 min waiting)"],
            Plan().Lines);
        Assert.Equal(("", 0, 2), (Writes(), Calls("POST"), Calls(@"/jobs\?")));
    }

    [Fact]
    public void Listing_errors_and_truncation_fail_loudly_pages_are_followed_and_old_runs_skipped()
    {
        Sweep();
        Assert.Equal((5, 0), (Calls(@"/runs\?status="), Calls("POST")));
        listFails = true;
        Assert.Contains("could not list", Assert.Throws<InvalidOperationException>(() => Sweep()).Message);
        listFails = false; Set("queued", [.. Enumerable.Range(1, 101).Select(i => Run(2000 + i, 2)), Run(2200, 200, pr: 3)]);
        var capped = Plan(dryRun: false, maxPages: 1);
        Assert.Equal((1, 0), (Lines(capped, @"^warning: more than 100 queued Merge rule runs \(102\); swept the first 100$"), Calls("POST")));
        calls.Clear(); Set("queued", [.. Enumerable.Range(1, 150).Select(i => Run(1000 + i, 2)), Run(999, 200, pr: 2), Run(71, 8 * 1440)]);
        var r = Sweep();
        Assert.Equal(("f:999", 2, 0), (Writes(), Calls("status=queued&per_page=100&page="), Calls("/runs/71")));
        Assert.Equal(1, Lines(r, "older than 7 days"));
    }

    [Theory]
    [InlineData("""{"workflow_runs":[]}""")] [InlineData("""{"total_count":0}""")]
    public void A_listing_without_its_fields_refuses_before_any_post(string body)
    {
        Set("queued", Run(930, 45), Keeper()); listBody["pending"] = body;
        Assert.Contains("no workflow_runs or total_count", Assert.Throws<InvalidOperationException>(() => Sweep()).Message);
        Assert.Equal("", Writes());
    }

    // Run 51066043747: GitHub counted pending runs it never listed. The sweep warns, sweeps what it listed, and keeps the
    // ghosts it did not see; a partial listing can only make a run look newest, so nothing newer is cancelled for it.
    [Fact]
    public void A_listing_short_of_its_total_count_warns_and_sweeps_the_listed_runs()
    {
        var ghostFile = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(ghostFile, ["12345"]);
            Set("queued", Run(930, 45), Keeper()); listBody["pending"] = """{"total_count":5,"workflow_runs":[]}""";
            var r = Sweep(ghostFile);
            Assert.Equal("c:930", Writes());
            Assert.Equal(1, Lines(r, @"^warning: the pending Merge rule listing stopped short of its total_count \(0 of 5\); swept the runs it listed$"));
            Assert.Equal(["12345"], File.ReadAllLines(ghostFile));
        }
        finally { File.Delete(ghostFile); listBody.Remove("pending"); }
    }

    [Fact]
    public void A_run_with_no_pull_request_or_head_is_never_grouped_or_cancelled()
    {
        var (a, b) = (Run(920, 50, pr: 0), Run(921, 40, pr: 0));
        a.Remove("head_sha"); b["head_sha"] = "";
        Set("queued", a, b);
        var r = Sweep();
        Assert.Equal(("", 2), (Writes(), Lines(r, "^skipped run 92[01] .*no pull request or head_sha")));
    }

    [Fact]
    public void Newest_run_per_pull_request_or_head_is_kept_unless_stuck_itself()
    {
        Set("queued", Run(20, 90, pr: 7), Run(21, 60, pr: 7)); Set("in_progress", Run(22, 120, pr: 7));
        Sweep();
        Assert.Equal("f:22,f:20", Writes());
        Reset(); Set("pending", Run(23, 100, pr: 8)); Set("in_progress", Run(27, 40, pr: 9));
        Sweep();
        Assert.Equal("", Writes());
        Reset(); Set("queued", Run(24, 50, pr: 0, head: "abc"), Run(25, 40, pr: 0, head: "abc"), Run(26, 45, pr: 0, head: "def"));
        Sweep();
        Assert.Equal("c:24", Writes());
        Reset(); Set("in_progress", Run(40, 50, pr: 11)); Set("pending", Run(41, 130, pr: 12));
        var r = Sweep();
        Assert.Equal(("f:41,f:40", 2), (Writes(), Lines(r, "newest: yes")));
    }

    [Fact]
    public void Recent_progress_is_never_cancelled_judge_start_and_re_run_attempt_set_the_age()
    {
        Set("in_progress", Run(30, 20), Run(31, 40, runningMinutes: 10), Keeper()); Set("queued", Run(32, 20));
        Sweep();
        Assert.Equal("c:30", Writes());
        Reset();
        Set("in_progress", Run(60, 25, runningMinutes: 5), Run(61, 20, judgeQueued: true), Run(62, 35, judgeQueued: true), Keeper());
        Sweep();
        Assert.Equal(("c:62", 3), (Writes(), Calls(@"/jobs\?")));
        Reset(); refuse = [410];
        Set("queued", Run(400, 3 * 1440, attempt: 2, attemptMinutes: 5), Run(401, 3 * 1440, attempt: 2, attemptMinutes: 45),
            Run(410, 3 * 1440, attempt: 2, updatedMinutes: 10), Keeper());
        Sweep();
        Assert.Equal(("c:401", 0), (Writes(), Calls("/runs/(400|410)")));
    }

    [Fact]
    public void A_run_whose_jobs_are_unreadable_or_incomplete_is_skipped_never_cancelled()
    {
        // The script ages each of these as waiting or by the first judge it sees; only 914's queued judge is evidence here.
        jobsFail = [63]; jobsBody[64] = "<html>not json"; jobsBody[65] = "{}";
        jobsBody[910] = JobsJson(3, $$""",{"name":"merge-rule-scoped-v1","status":"in_progress","started_at":"{{At(50)}}"}""");
        jobsBody[911] = JobsJson(1, ""); jobsBody[912] = JobsJson(2, """,{"name":"merge-rule-scoped-v1","status":"in_progress"}""");
        jobsBody[913] = JobsJson(2, """,{"name":"merge-rule-scoped-v1","status":"completed"}""");
        Set("in_progress", [.. new[] { 63, 64, 65, 910, 911, 912, 913 }.Select(i => Run(i, 50)), Run(914, 50, judgeQueued: true), Keeper()]);
        var r = Sweep();
        Assert.Equal(("c:914", 0), (Writes(), r.Failed));
        Assert.Equal((1, 6), (Lines(r, "^skipped run 63 .*jobs could not be read"), Lines(r, "^skipped run (6[45]|91[0-3]) .*no complete judge evidence; never cancelled blind")));
    }

    [Fact]
    public void Http_409_is_logged_and_skipped_once_and_never_forced()
    {
        foreach (var age in new[] { 45, 90 })
        {
            Reset(); refuse = [820];
            Set("queued", Run(820, age), Run(821, age - 5), Keeper());
            if (age == 90) cancelErrors[820] = "gh: Conflict (HTTP 409)";
            var r = Sweep();
            Assert.Equal((0, 1, age == 45 ? "c:820!,c:821" : "f:820!,f:821"), (r.Failed, r.Acted, Writes()));
            Assert.Equal(1, Lines(r, @"^warning: run 820 .*HTTP 409: run is not cancellable; skipped; gh: Conflict \(HTTP 409\)$"));
        }
        Reset(); cancelErrors[70] = "gh: Cannot cancel a workflow run that is completed. (HTTP 409)";
        Set("queued", Run(70, 45), Keeper());
        var done = Sweep();
        Assert.Equal(("c:70!", 0, 1), (Writes(), done.Failed, Lines(done, "^warning: run 70 .*already completed")));
    }

    [Fact]
    public void A_queued_or_pending_run_with_no_jobs_yet_or_a_pending_judge_waits_and_the_backstop_is_never_the_judge()
    {
        // Live shape: a run waiting in the group lists no jobs (total_count 0); a pending run's judge is pending.
        jobsBody[960] = jobsBody[961] = """{"total_count":0,"jobs":[]}"""; jobsBody[962] = """{"jobs":[]}""";
        jobsBody[963] = JobsJson(2, """,{"name":"merge-rule-scoped-v1","status":"pending"}""");
        jobsBody[964] = JobsJson(2, $$""",{"name":"merge-rule-scoped-v1","status":"in_progress","started_at":"{{At(2)}}"}""");
        jobsBody[965] = $$"""{"total_count":1,"jobs":[{"name":"backstop","status":"in_progress","started_at":"{{At(50)}}"}]}""";
        Set("queued", Run(960, 90), Run(961, 40), Run(962, 50), Keeper()); Set("pending", Run(963, 45), Run(964, 50), Run(965, 50));
        var r = Sweep();
        Assert.Equal(("f:960,c:963,c:961", 2), (Writes(), Lines(r, "^skipped run 96[25] .*no complete judge evidence")));
    }

    [Theory]
    [InlineData(400, "plain")] [InlineData(400, "force")] [InlineData(400, "dead")] [InlineData(401, "plain")] [InlineData(401, "force")] [InlineData(401, "dead")]
    [InlineData(403, "plain")] [InlineData(403, "force")] [InlineData(403, "dead")] [InlineData(500, "plain")] [InlineData(500, "force")] [InlineData(500, "dead")]
    public void Other_cancel_errors_fail_with_a_bounded_single_line_diagnostic(int code, string kind)
    {
        Set("queued", Run(830, kind == "force" ? 90 : 45, head: "a830"), Keeper());
        if (kind == "dead") commits["a830"] = Pr(1, "CLOSED", "a830", "br830");
        cancelErrors[830] = $"gh: run is completed or has not been queued yet (HTTP {code})\r\n\t\0{new string('x', 400)}diagnostic-tail";
        var r = Sweep();
        Assert.Equal((1, 0, kind == "force" ? "f:830!" : "c:830!"), (r.Failed, r.Acted, Writes()));
        var line = Assert.Single(r.Lines, l => l.StartsWith("FAILED to stop run 830 ", StringComparison.Ordinal));
        Assert.Matches($@"{(kind == "dead" ? "dead weight: pull request closed \\(#1\\)" : "newest: no")}.*\(HTTP {code}\) x+ \[truncated\]$", line);
        Assert.DoesNotMatch(@"\p{C}|diagnostic-tail", line);
        Assert.True(line.Length < 450);
    }
    [Theory]
    [InlineData(149, null, 0)] [InlineData(150, null, -1)] [InlineData(900, "missing", 1)] [InlineData(900, "X-Ratelimit-Remaining: lots", 1)] [InlineData(900, "X-Ratelimit-Remaining: ", 1)]
    public void Rate_limit_too_low_or_unreadable_stops_after_one_read(int left, string? header, int failed)
    {
        remaining = left; if (header is not null) rateHeader = header == "missing" ? null : header;
        Set("queued", Run(80, 45), Keeper()); Set("in_progress", Run(81, 50));
        var r = Sweep();
        if (failed < 0) { Assert.Equal("f:81,c:80", Writes()); return; }
        Assert.Equal((1, failed, ""), (calls.Count, r.Failed, Writes()));
        Assert.Matches(failed == 0 ? "^warning: .*149 .*rate limit" : "^warning: no readable x-ratelimit-remaining", Assert.Single(r.Lines));
    }

    [Fact]
    public void Ghosts_are_logged_skipped_remembered_and_forgotten_once_unlisted()
    {
        var file = Path.Combine(Path.GetTempPath(), $"sweep-ghosts-{Guid.NewGuid():N}.txt");
        try
        {
            Set("queued", Run(42, 45), Keeper()); cancelErrors[42] = "gh: Cannot cancel a workflow run that has not been queued yet. (HTTP 409)";
            var r = Sweep(file);
            Assert.Equal(("c:42!", 0, 1), (Writes(), r.Failed, Lines(r, "^warning: run 42 .*never queued; skipped")));
            Assert.Equal(["42"], File.ReadAllLines(file));
            posts.Clear(); Plan(ghostFile: file + ".dry");
            Assert.Equal(("", false), (Writes(), File.Exists(file + ".dry")));
            Reset(); Set("queued", Run(42, 60), Keeper());
            r = Sweep(file);
            Assert.Equal(("", 0, 1), (Writes(), Calls("/runs/42"), Lines(r, @"^skipped 1 run\(s\) GitHub said earlier were never queued \(no call\)$")));
            Assert.Equal(["42"], File.ReadAllLines(file));
            Set("queued", Keeper());
            Sweep(file);
            Assert.Equal("", File.ReadAllText(file).Trim());
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void A_ghost_file_that_cannot_be_written_refuses_first_and_a_failed_save_still_prints_every_action()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sweep-ghosts-{Guid.NewGuid():N}");
        Set("queued", Run(940, 45), Keeper());
        var output = new StringWriter();
        Assert.Equal(2, MergeRuleSweepCommand.Run(["--repository", "o/r", "--ghost-file", Path.Combine(dir, "g.txt")], output, Gh, Now));
        Assert.Equal(("", 0), (Writes(), calls.Count));
        Directory.CreateDirectory(dir);
        onPost = () => Directory.Delete(dir, true);
        output = new StringWriter();
        Assert.Equal(1, MergeRuleSweepCommand.Run(["--repository", "o/r", "-GhostFile", Path.Combine(dir, "g.txt")], output, Gh, Now));
        Assert.Equal("c:940", Writes());
        Assert.Matches(@"(?s)- cancelled run 940 .*- FAILED to save the ghost file: .*::error title=merge-rule sweep::1 ", output.ToString());
    }

    [Fact]
    public void Budgets_go_oldest_first_refusals_spend_reads_and_running_runs_are_never_starved()
    {
        Set("queued", [.. Enumerable.Range(1, 25).Select(i => Run(100 + i, 45)), Keeper()]);
        var r = Sweep();
        Assert.Equal((string.Join(',', Enumerable.Range(101, 10).Select(i => $"c:{i}")), true, 1), (Writes(), calls.Count <= 35, Lines(r, "^budget: 15 more")));
        Reset(); refuse = [520, 519];
        Set("queued", [Keeper(), .. Enumerable.Range(1, 20).Select(i => Run(500 + i, 30 + i))]);
        r = Sweep();
        Assert.Equal(("c:520!,c:519!," + string.Join(',', Enumerable.Range(511, 8).Reverse().Select(i => $"c:{i}")), 1), (Writes(), Lines(r, "^budget: 10 more")));
        Reset(); Set("in_progress", [.. Enumerable.Range(1, 25).Select(i => Run(700 + i, 20, pr: 200 + i, runningMinutes: 1))]);
        r = Sweep();
        Assert.Equal(("", 10, 1), (Writes(), Calls(@"/jobs\?"), Lines(r, "^budget: 15 more")));
        Reset(); Set("in_progress", [.. Enumerable.Range(1, 21).Select(i => Run(300 + i, 1 + i / 10.0, pr: 100 + i)), Run(399, 200, pr: 99, runningMinutes: 50)]);
        r = Sweep();
        Assert.Equal(("f:399", 1, 0), (Writes(), Calls(@"/jobs\?"), Lines(r, "^budget")));
    }

    [Fact]
    public void Dead_weight_merged_closed_or_superseded_runs_are_plainly_cancelled_at_any_age_from_one_query()
    {
        commits["a050"] = Pr(21, "MERGED", "a050", "b50"); commits["a051"] = Pr(22, "OPEN", "a0ff", "b51");
        commits["a052"] = Pr(23, "OPEN", "a052", "b52"); commits["a053"] = Pr(21, "MERGED", "a053", "b53");
        Set("pending", Run(50, 2, pr: 0, head: "a050", branch: "b50"), Run(51, 3, pr: 22, head: "a051", branch: "b51"), Run(52, 1, pr: 23, head: "a052", branch: "b52"));
        Set("in_progress", Run(53, 5, pr: 0, head: "a053", branch: "b53"));
        var r = Sweep();
        Assert.Equal(("c:51,c:50", 1, 0, 0), (Writes(), Calls("^api graphql"), Calls("a053"), Calls(@"/jobs\?")));
        Assert.Equal(["cancelled run 51 (pending, 3 min, dead weight: head superseded (#22))", "cancelled run 50 (pending, 2 min, dead weight: pull request merged (#21))"], r.Lines);
        // A refused plain cancel is logged, never forced (even past twice the limit), never a failure.
        Reset(); refuse = [54, 55]; commits["a054"] = Pr(24, "CLOSED", "a054", "b54"); commits["a055"] = Pr(25, "CLOSED", "a055", "b55");
        Set("queued", Run(54, 2, pr: 0, head: "a054", branch: "b54"), Run(55, 90, pr: 0, head: "a055", branch: "b55"));
        r = Sweep();
        Assert.Equal(("c:55!,c:54!", 0, 0, 2), (Writes(), r.Acted, r.Failed, Lines(r, @"^warning: run 5[45] .*dead weight: pull request closed .*gh: Conflict \(HTTP 409\)$")));
        // A run on main is never asked; a commit whose pull request is another branch's is never dead weight.
        Reset(); commits["a057"] = Pr(26, "MERGED", "a0aa", "feature"); commits["a058"] = Pr(27, "MERGED", "a058", "feature");
        Set("queued", Run(57, 2, pr: 0, head: "a057", branch: "main"), Run(58, 2, pr: 0, head: "a058", branch: "other"));
        Sweep();
        Assert.Equal(("", 0, 0), (Writes(), Calls("a057"), Calls("/runs/58")));
        // Omitted, null, stateless, numberless or unknown-state data is unknown: never dead weight, and the sweep goes on.
        Reset(); commits["a090"] = Pr(30, "MERGED", "a090", "br90"); commits["a091"] = "omit"; commits["a092"] = "null";
        commits["a093"] = """{"headRefOid":"a093","headRefName":"br93"}"""; commits["a096"] = Pr(0, "MERGED", "a096", "br96"); commits["a097"] = Pr(37, "DRAFT", "a097", "br97");
        Set("pending", [.. new[] { 90, 91, 92, 93, 96, 97 }.Select(i => Run(i, 2, pr: i == 90 ? 0 : i - 60, head: $"a0{i}"))]); Set("queued", Run(94, 45, pr: 31), Run(95, 1, pr: 31));
        r = Sweep();
        Assert.Equal(("c:94,c:90", 0), (Writes(), r.Failed));
        // Two pull requests on one branch at one head: an OPEN one keeps the run live, in either order.
        foreach (var openFirst in new[] { false, true })
        {
            Reset(); string closed = Pr(1, "CLOSED", "a0e0", "shared"), open = Pr(2, "OPEN", "a0e0", "shared");
            commits["a0e0"] = openFirst ? $"{open},{closed}" : $"{closed},{open}"; commits["a0e1"] = $"{Pr(3, "CLOSED", "a0e1", "two")},{Pr(4, "OPEN", "a0ff", "two")}";
            Set("pending", Run(800, 2, pr: 2, head: "a0e0", branch: "shared"), Run(801, 2, pr: 4, head: "a0e1", branch: "two"));
            r = Sweep();
            Assert.Equal(("c:801", 1), (Writes(), Lines(r, @"^cancelled run 801 .*head superseded \(#4\)")));
        }
    }

    [Fact]
    public void Dead_weight_fails_closed_on_an_unreadable_query_and_verifies_each_run_before_its_cancel()
    {
        foreach (var body in new[] { "fail", "not json", """{"data":null}""", """{"data":{"repository":null}}""", """{"data":{"repository":[]}}""" })
        {
            Reset(); graphqlBody = body; commits["a056"] = Pr(25, "MERGED", "a056", "b56");
            Set("queued", Run(56, 2, pr: 0, head: "a056", branch: "b56"));
            var q = Sweep();
            Assert.Equal(("", 0, 1, 1), (Writes(), q.Failed, Calls("^api graphql"), Lines(q, "^warning: pull requests could not be read; the dead-weight rule is skipped")));
        }
        Reset(); graphqlBody = null; runGetFail = [972];
        foreach (var i in new[] { 970, 971, 972, 973, 974 }) commits[$"a{i}"] = Pr(i, "CLOSED", $"a{i}", $"b{i}");
        Set("queued", [.. new[] { 970, 971, 972, 973, 974 }.Select(i => Run(i, 2, pr: 0, head: $"a{i}", branch: $"b{i}"))]);
        (fresh[970] = Run(970, 2, pr: 0, head: "a970", branch: "b970"))["status"] = "completed";
        (fresh[971] = Run(971, 2, pr: 0, head: "a971", branch: "b971", attempt: 2))["status"] = "queued";
        (fresh[973] = Run(973, 2, pr: 0, head: "a973", branch: "other"))["status"] = "queued";
        var r = Sweep();
        Assert.Equal(("c:974", 0, 1), (Writes(), Calls("/runs/974/attempts"), Calls("/runs/973/attempts")));
        Assert.Equal((2, 1), (Lines(r, "^skipped run 97[02]: it could not be re-read, or has finished"), Lines(r, "^skipped run 971: attempt 2 began")));
        // Dead-weight runs spend the read budget, oldest first; the rest wait.
        Reset(); runGetFail = [];
        foreach (var i in Enumerable.Range(601, 20)) commits[$"a{i}"] = Pr(40, "CLOSED", $"a{i}", $"b{i}");
        Set("pending", [.. Enumerable.Range(601, 20).Reverse().Select(i => Run(i, 1, pr: 0, head: $"a{i}", branch: $"b{i}"))]);
        r = Sweep();
        Assert.Equal((string.Join(',', Enumerable.Range(601, 10).Select(i => $"c:{i}")), 1), (Writes(), Lines(r, "^budget: 10 more")));
        // A second page is asked about, a run listed twice once, and a dry run writes nothing.
        Reset(); commits["a975"] = Pr(5, "MERGED", "a975", "b975");
        var twice = Run(975, 2, pr: 0, head: "a975", branch: "b975");
        Set("queued", [.. Enumerable.Range(1, 150).Select(i => Run(1000 + i, 2)), twice]); Set("pending", twice);
        Assert.Equal(["would cancel run 975 (queued, 2 min, dead weight: pull request merged (#5))"], Plan().Lines);
        Assert.Equal(("", 1, 1, 1), (Writes(), Calls("status=queued&per_page=100&page=2"), Regex.Matches(Assert.Single(calls, c => c.StartsWith("api graphql", StringComparison.Ordinal)), "a975").Count, Calls("/runs/975$")));
        Sweep();
        Assert.Equal("c:975", Writes());
    }

    [Fact]
    public void Dead_weight_never_writes_on_a_started_run_incomplete_or_unknown_associations_or_a_head_open_anywhere()
    {
        foreach (var i in new[] { 980, 981 }) commits[$"a{i}"] = Pr(i, "CLOSED", $"a{i}", $"b{i}");
        (fresh[980] = Run(980, 2, pr: 0, head: "a980", branch: "b980", judgeQueued: false))["status"] = "in_progress";
        truncated.Add("a981");
        commits["a982"] = $$"""{{Pr(1, "CLOSED", "a982", "b982")}},{"number":2,"state":"OPEN","headRefName":"b982","isCrossRepository":false}""";
        commits["a983"] = $"{Pr(3, "WEIRD", "a983", "b983")},{Pr(4, "CLOSED", "a983", "b983")}";
        commits["a984"] = $"{Pr(5, "CLOSED", "a984", "feature")},{Pr(6, "OPEN", "a984", "fork-feature", cross: true)}";
        commits["a985"] = Pr(7, "CLOSED", "a985", "b985", cross: true);
        Set("queued", [.. new[] { 980, 981, 982, 983, 985 }.Select(i => Run(i, 2, pr: 0, head: $"a{i}", branch: $"b{i}")), Run(984, 2, pr: 0, head: "a984", branch: "feature")]);
        var r = Sweep();
        Assert.Equal(("", 0, 0, 0), (Writes(), Calls("POST"), r.Failed, Lines(r, "dead weight")));
        // A dead-weight cancel is the query, then the fresh run, then one plain POST: never force, even past twice the limit.
        Reset(); commits["a986"] = Pr(8, "CLOSED", "a986", "b986");
        Set("queued", Run(986, 90, pr: 0, head: "a986", branch: "b986"));
        Sweep();
        Assert.Equal(["api graphql", "api repos/o/r/actions/runs/986", "api -X POST repos/o/r/actions/runs/986/cancel"],
            calls.Where(c => !c.Contains("/workflows/", StringComparison.Ordinal)).Select(c => c.StartsWith("api graphql ", StringComparison.Ordinal) ? "api graphql" : c));
    }

    [Fact]
    public void Judge_pattern_matches_every_name_merge_rule_yml_renders_and_not_the_backstop()
    {
        var yml = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml")).ReplaceLineEndings("\n");
        var evaluate = Regex.Match(yml, @"(?ms)^  evaluate:\n(.*?)(?=^  \S|\z)").Groups[1].Value;
        var names = Regex.Matches(Regex.Match(evaluate, @"(?ms)^    name: >-\n(.*?)(?=^    \S)").Groups[1].Value, @"'(merge-rule-[a-z]+-v\d+)'").Select(m => m.Groups[1].Value).ToArray();
        Assert.True(names.Length >= 2 && names.Contains("merge-rule-scoped-v1"));
        Assert.All(names, n => Assert.Matches(MergeRuleSweepCommand.Judge, n));
        Assert.DoesNotMatch(MergeRuleSweepCommand.Judge, "backstop");
    }

    [Fact]
    public void Command_prints_the_script_summary_and_fails_only_when_a_run_could_not_be_stopped()
    {
        var output = new StringWriter();
        Assert.Equal(0, MergeRuleSweepCommand.Run(["-Repository", "o/r", "-DryRun"], output, Gh, Now));
        Assert.Equal("### Merge rule sweep (waiting over 30 min, judging over 15 min)\n- nothing stuck\n", output.ToString().ReplaceLineEndings("\n"));
        Set("in_progress", Run(8, 50), Keeper()); cancelErrors[8] = "gh: HTTP 500"; output = new StringWriter();
        Assert.Equal(1, MergeRuleSweepCommand.Run(["--repository", "o/r"], output, Gh, Now));
        Assert.Contains("::error title=merge-rule sweep::1 stuck Merge rule run(s) could not be stopped", output.ToString(), StringComparison.Ordinal);
        Assert.Equal("f:8!", Writes());
        Reset(); rateHeader = null; output = new StringWriter();
        Assert.Equal(1, MergeRuleSweepCommand.Run(["--repository", "o/r", "--dry-run"], output, Gh, Now));
        Assert.Contains("::error title=merge-rule sweep::1 ", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, MergeRuleSweepCommand.Run(["--repository", "o/r", "--running-max-minutes", "10"], new StringWriter(), Gh, Now));
    }
}

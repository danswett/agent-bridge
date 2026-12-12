using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentBridge.Quality.Tests;

// Parity with quality/test-merge-rule-sweep.ps1 for slice 2 (planning, dry run, cancel, force-cancel and ghosts), plus the
// port's fail-closed narrowings: the same offline stand-in for gh, which answers a run's re-read with its current state
// and records every POST in order.
public sealed class MergeRuleSweepTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
    readonly Dictionary<string, List<JsonObject>> runs = [];
    readonly Dictionary<long, JsonArray> jobs = [];
    readonly Dictionary<long, JsonObject> fresh = [];
    readonly Dictionary<long, string> cancelErrors = [], jobsBody = [];
    readonly Dictionary<string, string> listBody = [];
    readonly List<string> calls = [], posts = [];
    List<long> jobsFail = [], refuse = [], runGetFail = [];
    Action? onPost;
    bool listFails;
    int remaining = 900;
    string? rateHeader = "X-Ratelimit-Remaining: {0}";

    static string At(double minutes) => Now.AddMinutes(-minutes).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    // The judge is queued while its run waits and in progress (since runningMinutes ago, default its age) once it runs,
    // unless judgeQueued pins it.
    JsonObject Run(long id, double age, string path = MergeRuleSweepCommand.Workflow, int pr = 1, string head = "", double runningMinutes = -1,
        bool? judgeQueued = null, int attempt = 1, double attemptMinutes = -1, double updatedMinutes = -1)
    {
        var created = At(age);
        jobs[id] = [new JsonObject { ["name"] = "backstop", ["status"] = "completed", ["started_at"] = created },
            new JsonObject { ["name"] = "merge-rule-scoped-v1", ["status"] = judgeQueued switch { true => "queued", false => "in_progress", _ => "auto" },
                ["started_at"] = judgeQueued == true ? created : At(runningMinutes >= 0 ? runningMinutes : age) }];
        var attemptStart = attemptMinutes >= 0 ? At(attemptMinutes) : created;
        return new JsonObject
        {
            ["id"] = id, ["path"] = path, ["created_at"] = created, ["run_started_at"] = attemptStart, ["run_attempt"] = attempt,
            ["updated_at"] = updatedMinutes >= 0 ? At(updatedMinutes) : attemptStart, ["head_sha"] = head.Length > 0 ? head : $"head{id}",
            ["head_branch"] = $"br{id}", ["pull_requests"] = pr == 0 ? new JsonArray() : new JsonArray(new JsonObject { ["number"] = pr }),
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
        throw new InvalidOperationException("Unexpected fake gh request: " + a);
    }

    MergeRuleSweepCommand.Result Plan(bool dryRun = true, int maxPages = 5, string ghostFile = "") => MergeRuleSweepCommand.Sweep("o/r", 30, 15, Now, dryRun, Gh, ghostFile, maxPages);
    MergeRuleSweepCommand.Result Sweep(string ghostFile = "") => Plan(dryRun: false, ghostFile: ghostFile);
    void Set(string status, params JsonObject[] list) => runs[status] = [.. list];
    void Reset() { runs.Clear(); calls.Clear(); posts.Clear(); cancelErrors.Clear(); }
    // Every POST the fake saw, in order: "c:ID" a plain cancel, "f:ID" a force-cancel, "!" when GitHub refused it.
    string Writes() => string.Join(',', posts);
    int Calls(string pattern) => calls.Count(c => Regex.IsMatch(c, pattern));
    static int Lines(MergeRuleSweepCommand.Result r, string pattern) => r.Lines.Count(l => Regex.IsMatch(l, pattern));
    static string JobsJson(int total, string judge) => $$"""{"total_count":{{total}},"jobs":[{"name":"backstop","status":"completed"}{{judge}}]}""";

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
        listFails = false; Set("queued", [.. Enumerable.Range(1, 101).Select(i => Run(2000 + i, 2))]);
        Assert.Contains("truncated", Assert.Throws<InvalidOperationException>(() => Plan(dryRun: false, maxPages: 1)).Message);
        Assert.Equal(0, Calls("POST"));
        calls.Clear(); Set("queued", [.. Enumerable.Range(1, 150).Select(i => Run(1000 + i, 2)), Run(999, 200, pr: 2), Run(71, 8 * 1440)]);
        var r = Sweep();
        Assert.Equal(("f:999", 2, 0), (Writes(), Calls("status=queued&per_page=100&page="), Calls("/runs/71")));
        Assert.Equal(1, Lines(r, "older than 7 days"));
    }

    [Theory]
    [InlineData("""{"workflow_runs":[]}""")] [InlineData("""{"total_count":0}""")] [InlineData("""{"total_count":5,"workflow_runs":[]}""")]
    public void An_incomplete_listing_refuses_before_any_post(string body)
    {
        Set("queued", Run(930, 45), Keeper()); listBody["pending"] = body;
        Assert.Matches("no workflow_runs or total_count|stopped short", Assert.Throws<InvalidOperationException>(() => Sweep()).Message);
        Assert.Equal("", Writes());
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
    [InlineData(400, false)] [InlineData(400, true)] [InlineData(401, false)] [InlineData(401, true)]
    [InlineData(403, false)] [InlineData(403, true)] [InlineData(500, false)] [InlineData(500, true)]
    public void Other_cancel_errors_fail_with_a_bounded_single_line_diagnostic(int code, bool force)
    {
        Set("queued", Run(830, force ? 90 : 45), Keeper());
        cancelErrors[830] = $"gh: run is completed or has not been queued yet (HTTP {code})\r\n\t\0{new string('x', 400)}diagnostic-tail";
        var r = Sweep();
        Assert.Equal((1, 0, force ? "f:830!" : "c:830!"), (r.Failed, r.Acted, Writes()));
        var line = Assert.Single(r.Lines, l => l.StartsWith("FAILED to stop run 830 ", StringComparison.Ordinal));
        Assert.Matches($@"\(HTTP {code}\) x+ \[truncated\]$", line);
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

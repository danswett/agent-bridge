using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentBridge.Quality.Tests;

// Parity with quality/test-merge-rule-sweep.ps1 for slice 1 (read-only planning and dry run): the same offline
// stand-in for gh, minus any write; a POST fails the test.
public sealed class MergeRuleSweepTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
    readonly Dictionary<string, List<JsonObject>> runs = [];
    readonly Dictionary<long, JsonArray> jobs = [];
    readonly List<string> calls = [];
    List<long> jobsFail = [];
    bool listFails;
    int remaining = 900;
    string? rateHeader = "X-Ratelimit-Remaining: {0}";

    static string At(double minutes) => Now.AddMinutes(-minutes).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    JsonObject Run(long id, double age, string path = MergeRuleSweepCommand.Workflow, int pr = 1, string head = "", double runningMinutes = -1,
        bool judgeQueued = false, int attempt = 1, double attemptMinutes = -1, double updatedMinutes = -1)
    {
        var created = At(age);
        jobs[id] = [new JsonObject { ["name"] = "backstop", ["status"] = "completed", ["started_at"] = created },
            new JsonObject { ["name"] = "merge-rule-scoped-v1", ["status"] = judgeQueued ? "queued" : "in_progress",
                ["started_at"] = judgeQueued ? created : At(runningMinutes >= 0 ? runningMinutes : age) }];
        var attemptStart = attemptMinutes >= 0 ? At(attemptMinutes) : created;
        return new JsonObject
        {
            ["id"] = id, ["path"] = path, ["created_at"] = created, ["run_started_at"] = attemptStart, ["run_attempt"] = attempt,
            ["updated_at"] = updatedMinutes >= 0 ? At(updatedMinutes) : attemptStart, ["head_sha"] = head.Length > 0 ? head : $"head{id}",
            ["head_branch"] = $"br{id}", ["pull_requests"] = pr == 0 ? new JsonArray() : new JsonArray(new JsonObject { ["number"] = pr }),
        };
    }
    JsonObject Keeper() => Run(99, 1);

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
            return (0, head + new JsonObject { ["total_count"] = every.Count, ["workflow_runs"] = new JsonArray(page) }.ToJsonString(), "");
        }
        if ((m = Regex.Match(a, @"^api repos/o/r/actions/runs/(\d+)/jobs\?filter=latest&per_page=20$")).Success)
        {
            var id = long.Parse(m.Groups[1].Value);
            return jobsFail.Contains(id) ? (1, "", "gh: HTTP 502") : (0, new JsonObject { ["jobs"] = JsonNode.Parse(jobs[id].ToJsonString()) }.ToJsonString(), "");
        }
        throw new InvalidOperationException("Unexpected fake gh request: " + a);
    }

    MergeRuleSweepCommand.Result Plan(int maxPages = 5) => MergeRuleSweepCommand.Plan("o/r", 30, 15, Now, Gh, maxPages);
    void Set(string status, params JsonObject[] list) => runs[status] = [.. list];
    string Would() => Would(Plan());
    static string Would(MergeRuleSweepCommand.Result r) => string.Join(',', r.Lines
        .Select(l => Regex.Match(l, @"^would cancel run (\d+) ")).Where(m => m.Success).Select(m => long.Parse(m.Groups[1].Value)).Order());
    int Calls(string pattern) => calls.Count(c => Regex.IsMatch(c, pattern));
    static int Lines(MergeRuleSweepCommand.Result r, string pattern) => r.Lines.Count(l => Regex.IsMatch(l, pattern));

    [Fact]
    public void A_run_of_any_other_workflow_is_never_planned_and_a_run_listed_twice_once()
    {
        Set("in_progress", Run(9, 50), Run(10, 50, ".github/workflows/ci.yml"), Run(11, 50, "merge-rule.yml"), Keeper());
        Assert.Equal("9", Would());
        Assert.Equal(0, Calls("/runs/1[01]/"));
        var twice = Run(810, 45);
        runs.Clear(); Set("queued", twice, Keeper()); Set("pending", twice);
        var r = Plan();
        Assert.Equal(1, Lines(r, "run 810 "));
    }

    [Fact]
    public void A_dry_run_lists_only_what_it_would_cancel_and_without_dry_run_refuses_with_no_call()
    {
        Set("queued", Run(43, 45), Keeper(), Run(44, 10, pr: 13));
        Assert.Equal(["would cancel run 43 (queued, 45 min, newest: no, over 30 min waiting)"], Plan().Lines);
        calls.Clear();
        var output = new StringWriter();
        Assert.Equal(2, MergeRuleSweepCommand.Run(["--repository", "o/r"], output, Gh, Now));
        Assert.Contains("cancelling is not ported yet", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public void Listing_errors_and_truncation_fail_loudly_pages_are_followed_and_old_runs_skipped()
    {
        Plan();
        Assert.Equal(5, Calls(@"/runs\?status="));
        listFails = true;
        Assert.Contains("could not list", Assert.Throws<InvalidOperationException>(() => Plan()).Message);
        listFails = false; Set("queued", [.. Enumerable.Range(1, 101).Select(i => Run(2000 + i, 2))]);
        Assert.Contains("truncated", Assert.Throws<InvalidOperationException>(() => Plan(maxPages: 1)).Message);
        calls.Clear(); Set("queued", [.. Enumerable.Range(1, 150).Select(i => Run(1000 + i, 2)), Run(999, 200, pr: 2), Run(71, 8 * 1440)]);
        var r = Plan();
        Assert.Equal(("999", 2), (Would(r), Calls("status=queued&per_page=100&page=")));
        Assert.Equal(1, Lines(r, "older than 7 days"));
    }

    [Fact]
    public void Newest_run_per_pull_request_or_head_is_kept_unless_stuck_itself()
    {
        Set("in_progress", Run(1, 40), Run(2, 200)); Set("queued", Run(3, 5), Run(4, 45)); Set("pending", Run(5, 31));
        Assert.Equal("1,2,4,5", Would());
        runs.Clear(); Set("queued", Run(20, 90, pr: 7), Run(21, 60, pr: 7)); Set("in_progress", Run(22, 120, pr: 7));
        Assert.Equal("20,22", Would());
        runs.Clear(); Set("pending", Run(23, 100, pr: 8)); Set("in_progress", Run(27, 40, pr: 9));
        Assert.Equal("", Would());
        runs.Clear(); Set("queued", Run(24, 50, pr: 0, head: "abc"), Run(25, 40, pr: 0, head: "abc"), Run(26, 45, pr: 0, head: "def"));
        Assert.Equal("24", Would());
        runs.Clear(); Set("in_progress", Run(40, 50, pr: 11)); Set("pending", Run(41, 130, pr: 12));
        var r = Plan();
        Assert.Equal(("40,41", 2), (Would(r), Lines(r, "newest: yes")));
    }

    [Fact]
    public void Recent_progress_is_never_planned_judge_start_and_re_run_attempt_set_the_age()
    {
        Set("in_progress", Run(30, 20), Run(31, 40, runningMinutes: 10), Keeper()); Set("queued", Run(32, 20));
        Assert.Equal("30", Would());
        runs.Clear(); calls.Clear();
        Set("in_progress", Run(60, 25, runningMinutes: 5), Run(61, 20, judgeQueued: true), Run(62, 35, judgeQueued: true), Keeper());
        Assert.Equal(("62", 4), (Would(), Calls(@"/jobs\?")));
        runs.Clear();
        Set("queued", Run(400, 3 * 1440, attempt: 2, attemptMinutes: 5), Run(401, 3 * 1440, attempt: 2, attemptMinutes: 45),
            Run(410, 3 * 1440, attempt: 2, updatedMinutes: 10), Keeper());
        Assert.Equal("401", Would());
        runs.Clear(); calls.Clear();
        Set("in_progress", [.. Enumerable.Range(1, 21).Select(i => Run(300 + i, 1 + i / 10.0, pr: 100 + i)), Run(399, 200, pr: 99, runningMinutes: 50)]);
        var r = Plan();
        Assert.Equal(("399", 20, 1, 1), (Would(r), Calls(@"/jobs\?"), Calls(@"/runs/399/jobs\?"), Lines(r, "^budget: 2 more")));
        runs.Clear(); jobsFail = [63];
        Set("in_progress", Run(63, 50), Keeper());
        r = Plan();
        Assert.Equal(("", 0, 1), (Would(r), r.Failed, Lines(r, "run 63.*jobs could not be read")));
    }

    [Theory]
    [InlineData(149, null, 0)] [InlineData(150, null, -1)] [InlineData(900, "missing", 1)] [InlineData(900, "X-Ratelimit-Remaining: lots", 1)] [InlineData(900, "X-Ratelimit-Remaining: ", 1)]
    public void Rate_limit_too_low_or_unreadable_stops_after_one_read(int left, string? header, int failed)
    {
        remaining = left; if (header is not null) rateHeader = header == "missing" ? null : header;
        Set("queued", Run(80, 45), Keeper()); Set("in_progress", Run(81, 50));
        var r = Plan();
        if (failed < 0) { Assert.Equal("80,81", Would(r)); return; }
        Assert.Equal((1, failed), (calls.Count, r.Failed));
        Assert.Matches(failed == 0 ? "^warning: .*149 .*rate limit" : "^warning: no readable x-ratelimit-remaining", Assert.Single(r.Lines));
    }

    [Fact]
    public void Judge_pattern_matches_every_name_merge_rule_yml_renders_and_not_the_backstop()
    {
        var yml = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml")).ReplaceLineEndings("\n");
        var evaluate = Regex.Match(yml, @"(?ms)^  evaluate:\n(.*?)(?=^  \S|\z)").Groups[1].Value;
        var names = Regex.Matches(Regex.Match(evaluate, @"(?ms)^    name: >-\n(.*?)(?=^    \S)").Groups[1].Value, @"'(merge-rule-[a-z]+-v\d+)'").Select(m => m.Groups[1].Value).ToArray();
        Assert.True(names.Length >= 2);
        Assert.All(names, n => Assert.Matches(MergeRuleSweepCommand.Judge, n));
        Assert.DoesNotMatch(MergeRuleSweepCommand.Judge, "backstop");
    }

    [Fact]
    public void Command_prints_the_script_summary_and_exit_codes()
    {
        var output = new StringWriter();
        Assert.Equal(0, MergeRuleSweepCommand.Run(["-Repository", "o/r", "-DryRun"], output, Gh, Now));
        Assert.Equal("### Merge rule sweep (waiting over 30 min, judging over 15 min)\n- nothing stuck\n", output.ToString().ReplaceLineEndings("\n"));
        rateHeader = null; output = new StringWriter();
        Assert.Equal(1, MergeRuleSweepCommand.Run(["--repository", "o/r", "--dry-run"], output, Gh, Now));
        Assert.Contains("::error title=merge-rule sweep::1 ", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, MergeRuleSweepCommand.Run(["--repository", "o/r", "--dry-run", "--running-max-minutes", "10"], new StringWriter(), Gh, Now));
    }
}

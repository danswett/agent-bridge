using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class FullRedCommandTests
{
    const string Sha = "abcdef0123456789abcdef0123456789abcdef01";
    const string Other = "1111111111111111111111111111111111111111";
    const string RunUrl = "https://github.com/o/r/actions/runs/101";
    static object Job(string name, string result) => new { name, conclusion = result, html_url = RunUrl + "/job/1" };
    static object Issue(string key = "spikes", string last = Other, string state = "red", string login = "github-actions[bot]", string type = "Bot", int number = 7) =>
        new { number, user = new { login, type }, body = $"<!-- full-red-job:{key} -->\n<!-- full-red-last:{last} -->\n<!-- full-red-state:{state} -->\nold body" };

    sealed class Fixture
    {
        internal readonly Dictionary<string, object?> Run = new()
        {
            ["status"] = "completed", ["conclusion"] = "failure", ["head_sha"] = Sha, ["head_branch"] = "main",
            ["event"] = "workflow_run", ["run_attempt"] = 2, ["head_repository"] = new { full_name = "o/r" }, ["html_url"] = RunUrl
        };
        internal object[] Jobs = [Job("spikes", "failure"), Job("full-gate", "failure")];
        internal object[] Issues = [];
        internal readonly List<string[]> Calls = [];
        internal string? FailPath;
        internal string Failure = "HTTP 500";
        internal string Output = "";
        internal long RunId = 101;
        internal string Gh(IReadOnlyList<string> args)
        {
            Calls.Add([.. args]);
            if (FailPath is not null && args.Contains(FailPath)) throw new InvalidOperationException(Failure);
            return args[1] switch
            {
                var path when path == $"repos/o/r/actions/runs/{RunId}" => JsonSerializer.Serialize(Run),
                var path when path == $"repos/o/r/actions/runs/{RunId}/attempts/{Run["run_attempt"]}/jobs?per_page=100" => JsonSerializer.Serialize(new[] { new { jobs = Jobs.Take(1) }, new { jobs = Jobs.Skip(1) } }),
                "repos/o/r/issues?state=open&per_page=100" => JsonSerializer.Serialize(new[] { Array.Empty<object>(), Issues }),
                "-X" => "{}",
                _ => throw new InvalidOperationException("Unexpected API call")
            };
        }
        internal void Execute(string summary = "")
        {
            using var output = new StringWriter();
            Assert.Equal(0, FullRedCommand.Run(["--run-id", $"{RunId}", "--repository", "o/r", "--summary", summary], output, Gh));
            Output = output.ToString();
        }
        internal string[][] Writes => Calls.Where(call => call[1] == "-X").ToArray();
    }

    [Fact]
    public void A_green_full_run_without_an_open_issue_writes_nothing()
    {
        var f = new Fixture { Jobs = [Job("trigger", "success"), Job("spikes", "success"), Job("full-gate", "success")] };
        f.Run["conclusion"] = "success"; f.Execute();
        Assert.Empty(f.Writes);
        Assert.Equal("No red job in run 101." + Environment.NewLine, f.Output);
    }

    [Fact]
    public void Failed_and_timed_out_jobs_each_open_an_issue_with_one_shared_label_creation()
    {
        var f = new Fixture { Jobs = [Job("trigger", "success"), Job("spikes", "failure"), Job("pwa-e2e", "timed_out"), Job("full-gate", "failure")] };
        f.Execute();
        Assert.Equal(3, f.Writes.Length);
        Assert.Equal("repos/o/r/labels", f.Writes[0][3]);
        Assert.Equal("title=FULL lane red: spikes", f.Writes[1][5]);
        Assert.Equal("title=FULL lane red: pwa-e2e", f.Writes[2][5]);
        Assert.Contains("is red: [timed_out]", f.Writes[2][7]);
    }

    [Fact]
    public void Red_jobs_have_exact_bodies_titles_and_summary_bytes_and_use_latest_attempt_pages()
    {
        var f = new Fixture(); var summary = Path.GetTempFileName();
        try
        {
            f.Execute(summary);
            var lines = new[]
            {
                "<!-- full-red-job:spikes -->", $"<!-- full-red-last:{Sha} -->", "<!-- full-red-state:red -->", "<!-- full-red-run:101 attempt 2 -->",
                $"FULL lane job **spikes** is red: [failure]({RunUrl}/job/1) on commit [abcdef0](https://github.com/o/r/commit/{Sha}), run [101]({RunUrl}).", "",
                "**Blocking: the release train will not publish a commit this is red on.**", "",
                "A red FULL lane never holds a merge. Each later commit it is red on is a comment here; close this when the cause is fixed."
            };
            Assert.Equal(["api", "-X", "POST", "repos/o/r/labels", "-f", "name=full-red", "-f", "color=B60205", "-f", "description=The FULL lane (full.yml) is red for a job"], f.Writes[0]);
            Assert.Equal(["api", "-X", "POST", "repos/o/r/issues", "-f", "title=FULL lane red: spikes", "-f", "body=" + string.Join(Environment.NewLine, lines), "-f", "labels[]=full-red"], f.Writes[1]);
            Assert.Equal("spikes: opened an issue." + Environment.NewLine, f.Output);
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(f.Output), File.ReadAllBytes(summary));
            Assert.All(f.Calls.Where(call => call[1].Contains('?')), call => Assert.Equal(["--paginate", "--slurp"], call[^2..]));
        }
        finally { File.Delete(summary); }
    }

    [Theory]
    [InlineData(Other, "red", "failure", "spikes: commented on #7.", 2)]
    [InlineData(Sha, "red", "failure", "spikes: already recorded for abcdef0.", 0)]
    [InlineData(Other, "red", "success", "spikes: green again, commented on #7.", 2)]
    [InlineData(Other, "green", "success", "No red job in run 101.", 1)]
    public void Later_red_commits_reruns_and_recovery_keep_one_issue(string last, string state, string result, string expected, int writes)
    {
        var f = new Fixture { Jobs = [Job("spikes", result)], Issues = [Issue(last: last, state: state)] };
        f.Run["conclusion"] = result; f.Execute();
        Assert.Equal(expected + Environment.NewLine, f.Output); Assert.Equal(writes, f.Writes.Length);
        if (writes < 2) return;
        Assert.Equal(["PATCH", "repos/o/r/issues/7"], f.Writes[0][2..4]);
        var comment = result == "failure"
            ? $"Red again on [abcdef0](https://github.com/o/r/commit/{Sha}): [failure]({RunUrl}/job/1), run [101]({RunUrl})."
            : $"Green again on [abcdef0](https://github.com/o/r/commit/{Sha}), run [101]({RunUrl}). Close this if the cause is fixed.";
        Assert.Equal(["api", "-X", "POST", "repos/o/r/issues/7/comments", "-f", "body=" + comment], f.Writes[1]);
        Assert.Contains("full-red-state:" + (result == "success" ? "green" : "red"), f.Writes[0][5]);
    }

    // FULL runs for different commits overlap and finish in any order: the red is recorded on the commit the run's title names (a
    // workflow_run's head_sha is main's tip when it started), and an older run finishing green never clears a newer run's red.
    [Fact]
    public void The_title_names_the_red_commit_and_an_older_green_run_never_clears_a_newer_red()
    {
        var f = new Fixture { Issues = [] };
        f.Run["head_sha"] = Other; f.Run["display_title"] = "Full " + Sha; f.Execute();
        Assert.Contains($"<!-- full-red-last:{Sha} -->", f.Writes[1][7]);
        var newerRed = new { number = 7, user = new { login = "github-actions[bot]", type = "Bot" },
            body = $"<!-- full-red-job:spikes -->\n<!-- full-red-last:{Other} -->\n<!-- full-red-state:red -->\nred: [failure](u) on commit [1111111](c), run [102](u)." };
        var late = new Fixture { Jobs = [Job("spikes", "success")], Issues = [newerRed] };
        late.Run["conclusion"] = "success"; late.Execute();
        Assert.Empty(late.Writes);
    }

    // Failure 101, success 103, late failure 102: the green run recorded 103, so 102 only comments; a later success advances the record.
    [Fact]
    public void A_green_run_records_its_id_so_a_late_older_failure_never_turns_the_issue_red_again()
    {
        object Open(string body) => new { number = 7, user = new { login = "github-actions[bot]", type = "Bot" }, body };
        var first = new Fixture { Jobs = [Job("spikes", "failure")] }; first.Execute();
        var green = new Fixture { RunId = 103, Jobs = [Job("spikes", "success")], Issues = [Open(first.Writes[1][7]["body=".Length..])] };
        green.Run["conclusion"] = "success"; green.Execute();
        var body = green.Writes[0][5]["body=".Length..];
        Assert.Contains("<!-- full-red-state:green -->", body); Assert.Contains("<!-- full-red-run:103 attempt 2 -->", body);
        var late = new Fixture { RunId = 102, Jobs = [Job("spikes", "failure")], Issues = [Open(body)] }; late.Run["head_sha"] = Other; late.Execute();
        Assert.Equal("POST", Assert.Single(late.Writes)[2]); Assert.StartsWith("body=Red again", late.Writes[0][5]);
        var later = new Fixture { RunId = 104, Jobs = [Job("spikes", "success")], Issues = [Open(body)] };
        later.Run["conclusion"] = "success"; later.Execute();
        Assert.Contains("<!-- full-red-run:104 attempt 2 -->", Assert.Single(later.Writes)[5]);
    }

    // A re-run keeps its run id: attempt 3 going green clears attempt 2's red, as does any attempt over a record from before
    // attempts were recorded; the attempt that recorded the red, read again, changes nothing.
    [Theory]
    [InlineData(null, 3, 2)]
    [InlineData("<!-- full-red-run:101 -->", 2, 2)]
    [InlineData(null, 2, 0)]
    public void A_later_attempt_of_the_same_run_going_green_clears_its_red(string? marker, int attempt, int writes)
    {
        object Open(string body) => new { number = 7, user = new { login = "github-actions[bot]", type = "Bot" }, body };
        var red = new Fixture { Jobs = [Job("spikes", "failure")] }; red.Execute();
        var body = red.Writes[1][7]["body=".Length..];
        if (marker is not null) body = body.Replace("<!-- full-red-run:101 attempt 2 -->", marker, StringComparison.Ordinal);
        var green = new Fixture { Jobs = [Job("spikes", "success")], Issues = [Open(body)] };
        green.Run["conclusion"] = "success"; green.Run["run_attempt"] = attempt; green.Execute();
        Assert.Equal(writes, green.Writes.Length);
        if (writes == 0) return;
        Assert.Contains($"<!-- full-red-run:101 attempt {attempt} -->", green.Writes[0][5]);
        Assert.Contains("<!-- full-red-state:green -->", green.Writes[0][5]);
        Assert.StartsWith("body=Green again", green.Writes[1][5]);
    }
    // Attempt 2 red, attempt 3 green, attempt 4 red again on the same commit: the issue goes red again; attempt 4 read twice adds nothing.
    [Fact]
    public void A_later_attempt_going_red_after_a_green_attempt_of_the_same_commit_turns_the_issue_red_again()
    {
        object Open(string body) => new { number = 7, user = new { login = "github-actions[bot]", type = "Bot" }, body };
        var red = new Fixture { Jobs = [Job("spikes", "failure")] }; red.Execute();
        var green = new Fixture { Jobs = [Job("spikes", "success")], Issues = [Open(red.Writes[1][7]["body=".Length..])] };
        green.Run["conclusion"] = "success"; green.Run["run_attempt"] = 3; green.Execute();
        var again = new Fixture { Jobs = [Job("spikes", "failure")], Issues = [Open(green.Writes[0][5]["body=".Length..])] };
        again.Run["run_attempt"] = 4; again.Execute();
        Assert.Equal(2, again.Writes.Length);
        Assert.Contains("<!-- full-red-state:red -->", again.Writes[0][5]); Assert.Contains("<!-- full-red-run:101 attempt 4 -->", again.Writes[0][5]);
        var twice = new Fixture { Jobs = [Job("spikes", "failure")], Issues = [Open(again.Writes[0][5]["body=".Length..])] };
        twice.Run["run_attempt"] = 4; twice.Execute();
        Assert.Empty(twice.Writes);
    }
    // Run 103 records red; run 101 fails later and only comments, keeping 103 as the recorded run; so run 102's green never clears it.
    [Fact]
    public void A_late_older_failure_keeps_the_newer_runs_identity_so_a_middle_green_never_clears_its_red()
    {
        var recorded = new { number = 7, user = new { login = "github-actions[bot]", type = "Bot" },
            body = $"<!-- full-red-job:spikes -->\n<!-- full-red-last:{Other} -->\n<!-- full-red-state:red -->\nred: [failure](u) on commit [1111111](c), run [103](u)." };
        var older = new Fixture { Jobs = [Job("spikes", "failure")], Issues = [recorded] };
        older.Execute();
        Assert.DoesNotContain(older.Writes, write => write[2] == "PATCH");
        var middle = new Fixture { RunId = 102, Jobs = [Job("spikes", "success")], Issues = [recorded] };
        middle.Run["conclusion"] = "success"; middle.Execute();
        Assert.Empty(middle.Writes);
    }

    [Theory]
    [InlineData("app (win-arm64)", true)] [InlineData("app-selftest (win-arm64)", true)]
    [InlineData("app-installer (win-arm64)", true)] [InlineData("product (windows-11-arm)", true)]
    [InlineData("app-pack (win-arm64)", false)] [InlineData("app (win-x64)", false)]
    public void All_exact_waived_jobs_and_blocking_pack_are_reported_even_on_success(string name, bool waived)
    {
        var f = new Fixture { Jobs = [Job(name, "timed_out")] }; f.Run["conclusion"] = "success"; f.Execute();
        Assert.Equal(name + ": opened an issue." + Environment.NewLine, f.Output);
        Assert.Equal("title=" + (waived ? "FULL lane Arm64 result red (waived): " : "FULL lane red: ") + name, f.Writes[1][5]);
        Assert.Contains(waived ? "**Waived: the Arm64 self-test, tests and installer (owner, #2454). Recorded here, and publish continues.**" :
            "**Blocking: the release train will not publish a commit this is red on.**", f.Writes[1][7]);
    }

    [Theory]
    [InlineData("failure")] [InlineData("timed_out")] [InlineData("startup_failure")]
    public void Failed_runs_without_a_cause_report_the_whole_run(string result)
    {
        var f = new Fixture { Jobs = result == "startup_failure" ? [] : [Job("trigger", "failure"), Job("spikes", "cancelled"), Job("full-gate", "failure")] };
        f.Run["conclusion"] = result; f.Execute();
        Assert.Equal("(whole run): opened an issue." + Environment.NewLine, f.Output);
        Assert.Contains($"is red: [{result}]({RunUrl})", f.Writes[1][7]);
        Assert.Contains(Environment.NewLine + Environment.NewLine + "The run failed with no failed job behind it: a startup failure, or a job it needs was skipped or cancelled.", f.Writes[1][7]);
    }

    [Theory]
    [InlineData("status", "in_progress")] [InlineData("conclusion", "cancelled")] [InlineData("conclusion", "skipped")]
    [InlineData("event", "pull_request")] [InlineData("event", "push")] [InlineData("head_branch", "feature")]
    [InlineData("head_repository", null)] [InlineData("head_repository", "evil/r")]
    public void Ineligible_runs_have_exact_passed_over_output_and_read_nothing_else(string field, string? value)
    {
        var f = new Fixture(); f.Run[field] = field == "head_repository" && value is not null ? new { full_name = value } : value;
        f.Execute(); Assert.Single(f.Calls);
        Assert.Equal($"Passed over: run 101 is {f.Run["status"]}/{f.Run["conclusion"]}, event {f.Run["event"]}, on {f.Run["head_branch"]} of {(field == "head_repository" ? value : "o/r")}." + Environment.NewLine, f.Output);
    }

    [Fact]
    public void Only_the_workflows_bot_issues_are_touched_and_names_are_sanitized_and_bounded()
    {
        object[] foreign = [Issue(login: "alice"), Issue(type: "User"), Issue(login: "dependabot[bot]"),
            new { number = 7, body = "<!-- full-red-job:spikes -->" }, new { number = 7, pull_request = new { }, user = new { login = "github-actions[bot]", type = "Bot" }, body = "<!-- full-red-job:spikes -->" }];
        foreach (var issue in foreign)
        {
            var f = new Fixture { Issues = [issue] }; f.Execute();
            Assert.Equal(2, f.Writes.Length); Assert.Equal("repos/o/r/issues", f.Writes[1][3]);
            f = new Fixture { Issues = [issue], Jobs = [Job("spikes", "success")] }; f.Run["conclusion"] = "success"; f.Execute(); Assert.Empty(f.Writes);
        }
        var hostile = new Fixture { Jobs = [Job("@org <b>[x](url) -->" + new string('a', 100), "failure"), Job("other", "failure")] };
        hostile.Run["event"] = "workflow_dispatch"; hostile.Execute();
        var safe = "?org ?b??x?(url) --?" + new string('a', 60);
        Assert.Equal(safe + ": opened an issue." + Environment.NewLine + "other: opened an issue." + Environment.NewLine, hostile.Output);
        Assert.Equal(3, hostile.Writes.Length);
        Assert.Equal("title=FULL lane red: " + safe, hostile.Writes[1][5]);
        Assert.Contains($"<!-- full-red-job:{safe} -->", hostile.Writes[1][7]);
        Assert.Contains($"FULL lane job **{safe}** is red:", hostile.Writes[1][7]);
    }

    [Fact]
    public void A_foreign_issue_cannot_shadow_the_bots_own_issue_and_another_jobs_issue_is_never_reused()
    {
        var mixed = new Fixture { Issues = [Issue(login: "alice", type: "User"), Issue(number: 8)] };
        mixed.Execute();
        Assert.Equal("spikes: commented on #8." + Environment.NewLine, mixed.Output);
        Assert.Equal(2, mixed.Writes.Length);
        Assert.All(mixed.Writes, call => Assert.StartsWith("repos/o/r/issues/8", call[3]));
        var otherJob = new Fixture { Issues = [Issue(key: "pwa-e2e")] };
        otherJob.Execute();
        Assert.Equal("spikes: opened an issue." + Environment.NewLine, otherJob.Output);
        Assert.Equal("repos/o/r/issues", otherJob.Writes[1][3]);
    }

    [Theory]
    [InlineData("repos/o/r/issues?state=open&per_page=100", "HTTP 500", false)] [InlineData("repos/o/r/issues", "HTTP 500", false)]
    [InlineData("repos/o/r/labels", "HTTP 403", false)] [InlineData("repos/o/r/labels", "HTTP 422 already_exists", true)]
    public void Api_failures_propagate_except_an_existing_label(string path, string error, bool succeeds)
    {
        var f = new Fixture { FailPath = path, Failure = error };
        if (succeeds) f.Execute(); else Assert.Throws<InvalidOperationException>(() => f.Execute());
        if (succeeds) Assert.Contains(f.Calls, call => call is ["api", "-X", "POST", "repos/o/r/issues", ..]);
        else Assert.Contains(path, f.Calls[^1]);
    }

    [Fact]
    public void Malformed_sha_fails_before_job_or_issue_reads_and_the_registered_verb_needs_no_catalog()
    {
        var f = new Fixture(); f.Run["head_sha"] = "not-a-sha";
        Assert.Throws<InvalidOperationException>(() => f.Execute()); Assert.Single(f.Calls);
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["full-red", "--help"], output)); Assert.Equal(FullRedCommand.Usage + Environment.NewLine, output.ToString());
    }
}

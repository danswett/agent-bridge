using System.Globalization;
using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// The critical-fix override (docs/app-windows.md, "Spacing"): a run of ci.yml by hand passes the
// plan job's guard as a critical release only on main and only with a reason, before anything is
// read or built; and the publish path it opens keeps publish-gate's form (CiPlan: no ||).
// The release dispatch (release: dev or train, docs/design/validation-rings-and-release-train.md §3.10) passes it only for a
// commit main's R0 and R1 passed, after a daily ring that wasn't red, not released yet, and (dev) inside 4 a day.
public class CriticalReleaseTests
{
    const string Override = "!(github.event_name == 'workflow_dispatch' && !inputs.critical-release && inputs.release != 'dev' && inputs.release != 'train')";
    static readonly string Sha = new('a', 40);

    // #8662: found without git, so the untagged YAML facts start no process under Category!=Process.
    static string Root
    {
        get
        {
            var root = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(root, "AgentBridge.slnx")))
                root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output.");
            return root;
        }
    }

    static YamlMappingNode Ci()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(Root, ".github", "workflows", "ci.yml"))));
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    static YamlMappingNode Job(string name) => (YamlMappingNode)((YamlMappingNode)Ci()["jobs"])[name];

    static YamlMappingNode Step(string job, string namePrefix) => ((YamlSequenceNode)Job(job)["steps"]).Children.Cast<YamlMappingNode>()
        .Single(s => s.Children.TryGetValue(new YamlScalarNode("name"), out var n) && n.ToString().StartsWith(namePrefix, StringComparison.Ordinal));

    static (int Code, string Output) RunGuard(string critical, string reason, string reference, string force = "false",
        string release = "none", Dictionary<string, string>? api = null, string commit = "", string head = "") => RunStep("plan", "A run by hand", api,
            ("CRITICAL", critical), ("REASON", reason), ("REF", reference), ("FORCE", force), ("RELEASE", release), ("RUN_ID", "42"),
            ("COMMIT", commit), ("HEAD_SHA", head == "" ? Sha : head));

    static (int Code, string Output) RunStep(string job, string step, Dictionary<string, string>? api, params (string, string)[] env)
    {
        // Git's bash on Windows, as GitHub's Windows runners have it; the guard itself runs on Ubuntu.
        var bash = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")
            : "/bin/bash";
        // gh, if the guard reaches it, says so and fails: a critical release decides before reading anything. With api, it
        // answers each read (after --jq) from the first key its path contains, and fails a read no key names.
        var fake = api is null ? "gh() { echo 'gh was called'; return 1; }\n"
            : "gh() { echo \"gh $2\" >&2; case \"$2\" in " + string.Concat(api.Select(a => $"*'{a.Key}'*) echo '{a.Value}' ;; ")) + "*) return 1 ;; esac; }\n";
        // git answers main's head from MAIN_HEAD, as the publish job's main-head checkout would; its first-parent line from
        // MAIN_LINE, the subjects after the commit from MAIN_LOG, and is-ancestor fails when NOT_ANCESTOR is set.
        var script = fake + "git() { case \"$3\" in rev-list) printf '%s\\n' $MAIN_LINE ;; log) printf '%s\\n' \"$MAIN_LOG\" ;; " +
            "merge-base) [ -z \"$NOT_ANCESTOR\" ] ;; *) echo \"$MAIN_HEAD\" ;; esac; }\n" + Step(job, step)["run"];
        // From a file, not -c: Git's bash truncates a -c script at about 8K characters, and the guard step is longer.
        var file = Path.Combine(Path.GetTempPath(), $"step-{Guid.NewGuid():N}.sh");
        File.WriteAllText(file, script);
        try
        {
            var start = new ProcessStartInfo(bash, [file]) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var (key, value) in env.Concat([("SHA", Sha), ("REPO", "danswett/agent-bridge"), ("RUNNER_TEMP", Path.GetTempPath())]))
                start.Environment[key] = value;
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, output);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_critical_release_on_main_with_a_reason_passes_the_plan_guard_without_reading_anything()
    {
        var (code, output) = RunGuard("true", "the relay drops every message", "refs/heads/main");
        Assert.True(code == 0, output);
        Assert.DoesNotContain("gh was called", output, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "Process")]
    [InlineData("true", "", "refs/heads/main", "false", "critical-release needs critical-reason")]
    [InlineData("true", " \t\n", "refs/heads/main", "false", "critical-release needs critical-reason")]
    [InlineData("true", "a reason", "refs/heads/fix", "false", "critical-release only on main")]
    [InlineData("false", "a reason", "refs/heads/fix", "false", "a Ring (release=none) only on main")]
    [InlineData("true", "a reason", "refs/heads/main", "false", "critical-release and release=dev are two releases", "dev")]
    [InlineData("false", "", "refs/heads/fix", "false", "release=train only on main", "train")]
    [InlineData("false", "", "refs/heads/main", "false", "release is none, dev or train, not beta", "beta")]
    public void Any_other_run_by_hand_on_main_is_refused_before_the_build(string critical, string reason, string reference, string force, string says,
        string release = "none")
    {
        var (code, output) = RunGuard(critical, reason, reference, force, release);
        Assert.True(code != 0, output);
        Assert.Contains(says, output, StringComparison.Ordinal);
        Assert.DoesNotContain("gh was called", output, StringComparison.Ordinal);
    }

    // A created_at hours ago, as the guard's jq prints it after the run's id and conclusion.
    static string Ago(double hours) => DateTime.UtcNow.AddHours(-hours).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    [Fact]
    [Trait("Category", "Process")]
    public void A_ring_of_main_passes_the_plan_guard_without_reading_anything()
    {
        var (code, output) = RunGuard("false", "", "refs/heads/main");
        Assert.True(code == 0, output);
        Assert.Contains("Ring of", output, StringComparison.Ordinal);
        Assert.DoesNotContain("gh was called", output, StringComparison.Ordinal);
    }

    // Dec 22: the cron fired late and its last run was red on a stale commit; the newest schedule or Ring run is the daily ring.
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("9 failure", 30, "8 success", 3, true, "R0 and R1 green")]
    [InlineData("9 success", 30, "8 failure", 3, false, "the latest daily whole ring is failure")]
    [InlineData("9 failure", 30, "8 cancelled", 3, false, "the latest daily whole ring is failure")]
    [InlineData("9 success", 37, "", 0, false, "over 36 hours old; dispatch a Ring (release=none) of main")]
    public void The_newest_schedule_or_ring_is_the_daily_ring_and_one_over_36_hours_old_holds_a_release(string schedule, double scheduleAge,
        string ring, double ringAge, bool passes, string says)
    {
        var api = Green();
        api["event=schedule"] = $"{schedule} {Ago(scheduleAge)}";
        api["event=workflow_dispatch&status=completed"] = ring == "" ? "" : $"{ring} {Ago(ringAge)}";
        api["runs/8/jobs"] = "product (ubuntu-latest, 2/4)";
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: "train", api: api);
        Assert.True(passes == (code == 0), output);
        Assert.Contains(says, output, StringComparison.Ordinal);
    }

    static Dictionary<string, string> Green() => new()
    {
        ["ci.yml/runs?head_sha="] = "success", ["full.yml/runs"] = "success", ["event=schedule"] = $"9 success {Ago(2)}",
        ["event=workflow_dispatch&status=completed"] = "",
        ["runs/9/jobs"] = "product (ubuntu-latest, 2/4)",
        ["/releases?"] = "v0.1.100", ["/commits/v0.1.100"] = new string('b', 40), ["/compare/"] = "ahead",
        ["event=workflow_dispatch"] = "101 completed success\n102 in_progress null\n103 completed success",
    };

    [Theory]
    [Trait("Category", "Process")]
    [InlineData("dev")]
    [InlineData("train")]
    public void A_release_dispatch_of_a_validated_unreleased_commit_passes_the_plan_guard(string release)
    {
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: release, api: Green());
        Assert.True(code == 0, output);
        Assert.Contains($"release={release} of {Sha}: R0 and R1 green", output, StringComparison.Ordinal);
        // Only dev counts today's dispatches; the train's 4-hour cadence is publish-pending's.
        Assert.Equal(release == "dev", output.Contains("created=%3E%3D", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Category", "Process")]
    [InlineData("ci.yml/runs?head_sha=", "failure", "dev", "R0 (ci.yml's push run) for")]
    [InlineData("ci.yml/runs?head_sha=", "none", "train", "R0 (ci.yml's push run) for")]
    [InlineData("full.yml/runs", "none", "train", "R1 (full.yml, Full")]
    [InlineData("full.yml/runs", "failure", "dev", "R1 (full.yml, Full")]
    [InlineData("event=schedule", "9 failure", "train", "the latest daily whole ring is failure")]
    [InlineData("event=schedule", "", "train", "no completed daily whole ring (schedule or Ring) on main")]
    [InlineData("/commits/v0.1.100", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "train", "is already released as v0.1.100")]
    [InlineData("/commits/v0.1.100", "", "dev", "v0.1.100's commit is '', not a commit")]
    [InlineData("event=workflow_dispatch", "101 completed success\n102 queued null\n103 completed success\n104 in_progress null", "dev", "4 dev or critical releases in the last 24 hours")]
    [InlineData("full.yml/runs", null, "dev", "couldn't read R1")]
    public void A_release_dispatch_is_refused_before_the_build_unless_main_validated_it(string read, string? answer, string release, string says)
    {
        var api = Green();
        if (answer is null) api.Remove(read); else api[read] = read == "event=schedule" && answer != "" ? $"{answer} {Ago(2)}" : answer;
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: release, api: api);
        Assert.True(code != 0, output);
        Assert.Contains(says, output, StringComparison.Ordinal);
    }

    // Fable plan 6.1: the train may name a commit behind main's head, which must be on main's line and follow the latest release.
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("train", "", "", null)]
    [InlineData("dev", "", "", "commit is the train's alone")]
    [InlineData("train", "abc", "", "commit is a full commit id")]
    [InlineData("train", "", "diverged", "doesn't follow")]
    [InlineData("train", "behind", "", "a train releases a commit on main")]
    [InlineData("train", "workflows", "", "main's workflows changed after")] // #9490
    public void A_train_may_release_a_validated_commit_behind_main_s_head(string release, string commit, string afterRelease, string? says)
    {
        var head = new string('c', 40);
        var api = Green();
        api[$"/compare/{Sha}...{head}"] = commit switch { "behind" => "behind", "workflows" => "ahead .github/workflows/ci.yml", _ => "ahead " };
        api.Remove("/compare/");
        api[$"/compare/{new string('b', 40)}...{Sha}"] = afterRelease == "" ? "ahead" : afterRelease;
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: release, api: api,
            commit: commit is "" or "behind" or "workflows" ? Sha : commit, head: head);
        Assert.True((says is null) == (code == 0), output);
        if (says is null) Assert.Contains($"compare/{Sha}...{head}", output, StringComparison.Ordinal);
        else Assert.Contains(says, output, StringComparison.Ordinal);
    }

    // The permanent win-arm64 waiver (#2454): Dec 15, one app-installer (win-arm64) failure in the daily ring held the train 20 hours.
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("app-installer (win-arm64)\nproduct (windows-11-arm)", true, "daily ring waived")]
    [InlineData("app-installer (win-arm64)\nproduct (ubuntu-latest, 2/4)", false, "the latest daily whole ring is failure")]
    [InlineData("", false, "the latest daily whole ring is failure")]
    [InlineData(null, false, "couldn't read the daily ring's jobs")]
    public void A_daily_ring_red_only_on_the_waived_arm64_legs_does_not_hold_a_release(string? failedJobs, bool passes, string says)
    {
        var api = Green();
        api["event=schedule"] = $"9 failure {Ago(2)}";
        if (failedJobs is null) api.Remove("runs/9/jobs"); else api["runs/9/jobs"] = failedJobs;
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: "train", api: api);
        Assert.True(passes == (code == 0), output);
        Assert.Contains(says, output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_train_dispatch_is_not_counted_against_the_daily_cap()
    {
        var api = Green();
        api["event=workflow_dispatch"] = string.Join('\n', Enumerable.Range(101, 9).Select(id => $"{id} completed success"));
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: "train", api: api);
        Assert.True(code == 0, output);
    }

    // A red dispatch whose publish job succeeded released all the same (attest failed after it, or a waived Arm64 leg).
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("777", false)]
    [InlineData("", true)]
    public void A_red_dev_dispatch_counts_against_the_cap_when_its_publish_job_succeeded(string publishJobs, bool passes)
    {
        var api = Green();
        api["event=workflow_dispatch"] = "101 completed success\n102 in_progress null\n103 completed success\n104 completed failure";
        api["runs/104/jobs"] = publishJobs;
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: "dev", api: api);
        Assert.True(passes == (code == 0), output);
        Assert.Contains("runs/104/jobs", output, StringComparison.Ordinal);
        Assert.DoesNotContain("runs/101/jobs", output, StringComparison.Ordinal);
    }

    // One release at a time: the step after the guard, run for real. This run waited for the release dispatched before it (the
    // workflow's concurrency group, ReleaseOneAtATimeTests), which may have shipped this commit meanwhile.
    static (int Code, string Output) RunTurn(Dictionary<string, string> api, string version = "0.1.120") =>
        RunStep("plan", "A release that waited its turn", api, ("RUN_ID", "42"), ("APP_VERSION", version));

    static Dictionary<string, string> Out(string tag, bool thisCommit, string published) => new()
    {
        ["/releases?"] = tag, [$"/commits/{tag}"] = thisCommit ? Sha : new string('b', 40),
        [$"/releases/tags/{tag}"] = published, ["actions/runs/42"] = "2026-12-17T10:18:20Z",
    };

    [Theory]
    [Trait("Category", "Process")]
    // Dec 17, runs 50029613304 and 50029815534: one commit dispatched twice a minute apart; the first published while the second waited.
    [InlineData("v0.1.119", true, "2026-12-17T11:02:00Z", "0.1.120", "a second dispatch of the same commit")]
    [InlineData("v0.1.119", true, "2026-12-17T10:18:20Z", "0.1.120", "a second dispatch of the same commit")]
    // Dec 16, run 49925559263's re-run: a later dispatch's release is out, so this run's version could never publish.
    [InlineData("v0.1.553", false, "2026-12-17T00:42:00Z", "0.1.525", "v0.1.553 is out and this run's v0.1.525 is older")]
    [InlineData("v0.1.1000", true, "2026-12-17T00:42:00Z", "0.1.999", "v0.1.1000 is out and this run's v0.1.999 is older")]
    public void A_release_that_waited_its_turn_stops_before_the_build_when_it_would_publish_nothing_new(string tag, bool thisCommit, string published, string version, string says)
    {
        var (code, output) = RunTurn(Out(tag, thisCommit, published), version);
        Assert.True(code != 0, output);
        Assert.Contains("::error title=one release at a time::", output, StringComparison.Ordinal);
        // Every refusal also says how the other lost release looks (replaced while waiting) and what to do about it.
        Assert.Contains("shows as cancelled with no jobs run was replaced while it waited by a later dispatch or a re-run: dispatch it again", output, StringComparison.Ordinal);
        Assert.Contains(says, output, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "Process")]
    [InlineData("v0.1.119", false, "2026-12-17T11:02:00Z")] // another commit is the latest release: this one is new
    [InlineData("v0.1.99", false, "2026-12-17T11:02:00Z")]  // versions compare as numbers: 99 is below 120
    [InlineData("v0.1.119", true, "2026-12-17T09:00:00Z")]  // released before this dispatch: releasing it again was asked for (a critical repair)
    [InlineData("v0.1.120", true, "2026-12-17T11:02:00Z")]  // this run's own version: a re-run of the run that published it, as before
    [InlineData("", false, "")]                             // nothing released yet
    public void A_release_that_waited_its_turn_goes_on_when_it_has_something_to_publish(string tag, bool thisCommit, string published)
    {
        var (code, output) = RunTurn(Out(tag, thisCommit, published));
        Assert.True(code == 0, output);
        Assert.DoesNotContain("one release at a time", output, StringComparison.Ordinal);
    }

    // A critical release never waits on the API: a read that fails, or an answer that is no time, refuses nothing and says so.
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("/releases?", null, "couldn't read the releases")]
    [InlineData("/commits/v0.1.119", null, "couldn't read v0.1.119's commit")]
    [InlineData("/releases/tags/v0.1.119", null, "couldn't read when v0.1.119 was published")]
    [InlineData("actions/runs/42", null, "couldn't read when this run was dispatched")]
    [InlineData("actions/runs/42", "yesterday", "couldn't read the two times")]
    public void A_read_that_fails_refuses_no_release(string read, string? answer, string says)
    {
        var api = Out("v0.1.119", true, "2026-12-17T11:02:00Z");
        if (answer is null) api.Remove(read); else api[read] = answer;
        var (code, output) = RunTurn(api);
        Assert.True(code == 0, output);
        Assert.Contains("::warning title=one release at a time::" + says, output, StringComparison.Ordinal);
    }

    static (int Code, string Output) RunFence(string mainHead, Dictionary<string, string> api) =>
        RunStep("publish", "A release dispatch publishes only", api, ("MAIN_HEAD", mainHead), ("MODE", "dev"));

    [Theory]
    [Trait("Category", "Process")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("cccccccccccccccccccccccccccccccccccccccc")]
    public void Under_the_publish_lock_a_dispatch_publishes_while_main_is_its_commit_or_a_validated_one(string mainHead)
    {
        var (code, output) = RunFence(mainHead, Green());
        Assert.True(code == 0, output);
        Assert.Equal(mainHead != Sha, output.Contains("head_sha=", StringComparison.Ordinal));
    }

    // Main moved to an unvalidated tip, or another run released this commit, after the plan guard passed (§3.10).
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("ci.yml/runs?head_sha=", "in_progress", "whose R0 is in_progress, not green")]
    [InlineData("full.yml/runs", "none", "whose R1 (Full cccccccccccccccccccccccccccccccccccccccc) is none")]
    [InlineData("full.yml/runs", null, "couldn't read R1 for main's head")]
    [InlineData("/commits/v0.1.100", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "was released as v0.1.100 after this dispatch's plan")]
    [InlineData("/commits/v0.1.100", "", "v0.1.100's commit is '', not a commit")]
    public void Under_the_publish_lock_a_dispatch_publishes_nothing_when_main_moved_unvalidated_or_it_was_released(string read, string? answer, string says)
    {
        var api = Green();
        if (answer is null) api.Remove(read); else api[read] = answer;
        var (code, output) = RunFence(new string('c', 40), api);
        Assert.True(code != 0, output);
        Assert.Contains(says, output, StringComparison.Ordinal);
        Assert.Contains("nothing publishes", output, StringComparison.Ordinal);
    }

    // A train's commit behind a red head (Fable plan 6.1): the head's R0 and R1 don't hold it, but it must still be on main's
    // first-parent line with no revert after it, and follow the latest release.
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("", "Fix the relay", "", null)]
    [InlineData("off", "Fix the relay", "", "is not on main's first-parent line")]
    [InlineData("", "Revert \"Fix the relay\" (#9)", "", "a revert landed on main after")]
    [InlineData("", "Fix the relay", "yes", "doesn't follow v0.1.100's commit")]
    public void Under_the_publish_lock_a_train_publishes_a_commit_behind_main_s_head_only_on_its_line(string off, string log, string notAncestor, string? says)
    {
        var head = new string('c', 40);
        var api = Green();
        api["ci.yml/runs?head_sha="] = "failure";
        var (code, output) = RunStep("publish", "A release dispatch publishes only", api, ("MAIN_HEAD", head), ("MODE", "train"),
            ("MAIN_LINE", off == "" ? $"{head} {Sha}" : head), ("MAIN_LOG", log), ("NOT_ANCESTOR", notAncestor));
        Assert.True((says is null) == (code == 0), output);
        Assert.DoesNotContain("head_sha=", output, StringComparison.Ordinal);
        if (says is not null) Assert.Contains(says, output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_publish_fence_runs_only_for_a_release_dispatch_and_before_the_publish()
    {
        var steps = ((YamlSequenceNode)Job("publish")["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var fence = Step("publish", "A release dispatch publishes only");
        Assert.Equal("github.event_name == 'workflow_dispatch' && (inputs.release == 'dev' || inputs.release == 'train')", fence["if"].ToString());
        Assert.True(steps.IndexOf(fence) < steps.IndexOf(Step("publish", "Publish the pre-release")));
        Assert.Equal("publish-prerelease", ((YamlMappingNode)Job("publish")["concurrency"])["group"].ToString());
    }

    [Fact]
    public void The_publish_path_is_a_push_or_a_critical_release_on_main_and_the_reason_reaches_publish_through_the_environment()
    {
        var gate = Job("publish-gate")["if"].ToString();
        Assert.DoesNotContain("||", gate, StringComparison.Ordinal);
        foreach (var expression in new[] { gate, ((YamlMappingNode)Ci()["env"])["APP_RELEASE"].ToString(), ((YamlMappingNode)Ci()["env"])["APP_SIGNING"].ToString() })
        {
            Assert.Contains(Override, expression, StringComparison.Ordinal);
            Assert.Contains("github.ref == 'refs/heads/main'", expression, StringComparison.Ordinal);
            Assert.Contains("github.event_name != 'pull_request'", expression, StringComparison.Ordinal);
        }
        var publish = Step("publish", "Publish the pre-release");
        var run = publish["run"].ToString();
        Assert.Contains("$sign.SkipSpacingReason = $env:CRITICAL_REASON", run, StringComparison.Ordinal);
        Assert.DoesNotContain("inputs.", run, StringComparison.Ordinal);
        Assert.Equal("${{ inputs.critical-reason }}", ((YamlMappingNode)publish["env"])["CRITICAL_REASON"].ToString());
    }
}

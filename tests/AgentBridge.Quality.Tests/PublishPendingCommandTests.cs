using System.Globalization;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class PublishPendingCommandTests
{
    [Fact]
    [Trait("Category", "Process")]
    public void Workflow_builds_and_invokes_the_native_publisher_without_a_PowerShell_shell()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
            ".github", "workflows", "publish-pending.yml"))));
        var job = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"])["pending"];
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var invoke = steps[^1];
        Assert.Equal("bash", invoke["shell"].ToString());
        Assert.Equal("dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll publish-pending --repository \"$REPOSITORY\" --wait-minutes \"$WAIT_MINUTES\" --release-train \"$RELEASE_TRAIN\" --train-pool \"$TRAIN_POOL\" --wake \"$WAKE\"",
            invoke["run"].ToString());
        var env = (YamlMappingNode)invoke["env"];
        Assert.Equal("${{ github.token }}", env["GH_TOKEN"].ToString());
        Assert.Equal("${{ github.repository }}", env["REPOSITORY"].ToString());
        // Every wake waits up to 16 minutes for the window, the train's chained dispatch too (#10362), and logs what woke it.
        Assert.Equal("16", env["WAIT_MINUTES"].ToString());
        Assert.Equal("${{ github.event_name }}", env["WAKE"].ToString());
        Assert.Equal("${{ vars.AB_CI_RELEASE_TRAIN == 'true' && 'true' || 'false' }}", env["RELEASE_TRAIN"].ToString());
        Assert.Equal("${{ vars.AB_CI_TRAIN_POOL == 'hosted' && 'hosted' || 'release' }}", env["TRAIN_POOL"].ToString());
        var on = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["on"];
        Assert.Equal(["schedule", "workflow_run", "workflow_dispatch"], on.Children.Keys.Select(k => k.ToString()));
        var ciRun = (YamlMappingNode)on["workflow_run"];
        Assert.Equal(["CI", "Full"], ((YamlSequenceNode)ciRun["workflows"]).Children.Select(c => c.ToString()));
        Assert.Equal(["completed"], ((YamlSequenceNode)ciRun["types"]).Children.Select(c => c.ToString()));
        // Main's pushes, and the train's FULL run by hand on train/<sha> (#9170).
        Assert.Equal(["main", "train/**"], ((YamlSequenceNode)ciRun["branches"]).Children.Select(c => c.ToString()));
        Assert.Contains("github.event.workflow_run.event == 'push'", job["if"].ToString(), StringComparison.Ordinal);
        Assert.Contains("(github.event.workflow_run.event == 'workflow_dispatch' && startsWith(github.event.workflow_run.head_branch, 'train/'))", job["if"].ToString(), StringComparison.Ordinal);
        Assert.True(int.Parse(job["timeout-minutes"].ToString(), CultureInfo.InvariantCulture) > 16 + 5);
        // The job holds the group, not the workflow: a wake whose job is skipped (CI on a pull request's branch) never takes
        // the one pending slot from the train's chained dispatch (#10362).
        Assert.False(((YamlMappingNode)yaml.Documents[0].RootNode).Children.ContainsKey("concurrency"));
        var concurrency = (YamlMappingNode)job["concurrency"];
        Assert.Equal("publish-pending", concurrency["group"].ToString());
        Assert.Equal("false", concurrency["cancel-in-progress"].ToString());
        var build = Array.FindIndex(steps, s => s.Children.TryGetValue("run", out var run) &&
            run.ToString() == "dotnet build tools/AgentBridge.Quality -c Release -m:1");
        var setup = Array.FindIndex(steps, s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/setup-dotnet@", StringComparison.Ordinal));
        Assert.True(setup >= 0 && setup < build && build < steps.Length - 1);
        Assert.Equal("10.0.x", ((YamlMappingNode)steps[setup]["with"])["dotnet-version"].ToString());
        foreach (var step in steps)
        {
            Assert.False(step.Children.ContainsKey("continue-on-error"));
            if (step.Children.TryGetValue("shell", out var shell)) Assert.Equal("bash", shell.ToString());
            if (step.Children.TryGetValue("run", out var run))
            {
                Assert.StartsWith("dotnet ", run.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(".ps1", run.ToString(), StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    const string Sha = "abcdef0123456789abcdef0123456789abcdef01";
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T12:00:00-08:00", CultureInfo.InvariantCulture);
    static string Run(long number = 20, string status = "completed", int attempt = 1, double hours = 1) =>
        JsonSerializer.Serialize(new { id = number, run_number = number, run_attempt = attempt, head_sha = Sha, status,
            conclusion = "failure", created_at = Now.AddHours(-hours) });
    static string Jobs(string gate = "quality-gate", string conclusion = "success", string publish = "success") =>
        $$"""{"id":1,"name":"{{gate}}","conclusion":"{{conclusion}}"}""" + "\n" + $$"""{"id":2,"name":"publish","conclusion":"{{publish}}"}""";
    static string Release(string tag = "v0.1.19", double minutes = 15, bool draft = false, string? at = null) =>
        JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease = true, published_at = at ?? Now.AddMinutes(-minutes).ToString("o") });
    sealed class Fixture
    {
        public string Runs = Run(), JobList = Jobs(), Releases = "", Tags = "", Reference = "commit\n" + Sha, Ancestry = "ahead";
        public string? Fail;
        public Func<string, string>? JobsFor;
        public List<string[]> Calls = [];
        public string Check(params string[] args)
        {
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            Assert.Equal(0, PublishPendingCommand.Run(args.Length == 0 ? ["--repository", "o/r"] : args, output, Exec, Now));
            return output.ToString().TrimEnd('\r', '\n');
        }
        // With a clock that the sleep moves on; returns the output and every sleep asked for.
        public (string Output, List<TimeSpan> Sleeps) CheckWaiting(params string[] args)
        {
            var now = Now;
            var sleeps = new List<TimeSpan>();
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            Assert.Equal(0, PublishPendingCommand.Run(["--repository", "o/r", .. args], output, Exec, () => now, d => { sleeps.Add(d); now += d; }));
            return (output.ToString().TrimEnd('\r', '\n'), sleeps);
        }
        (int, string) Exec(IReadOnlyList<string> args)
        {
            Calls.Add(args.ToArray());
            var path = args[1] == "-X" ? args[3] : args[1];
            if (Fail is not null && path.Contains(Fail, StringComparison.Ordinal)) return (1, "");
            return (0, path.Contains("/workflows/", StringComparison.Ordinal) ? Runs :
                path.Contains("/jobs?", StringComparison.Ordinal) ? JobsFor?.Invoke(path) ?? JobList :
                path.Contains("/matching-refs/", StringComparison.Ordinal) ? Tags :
                path.Contains("/releases?", StringComparison.Ordinal) ? Releases :
                path.Contains("/git/ref/", StringComparison.Ordinal) ? Reference :
                path.Contains("/compare/", StringComparison.Ordinal) ? Ancestry : "");
        }
        public void NoPost() => Assert.DoesNotContain(Calls, c => c.Contains("POST"));
        public void Refuses(string expected) { Assert.Equal(expected, Check()); NoPost(); }
    }
    [Fact]
    public void Waived_red_run_reruns_only_its_publish_job_with_the_original_api_arguments()
    {
        var f = new Fixture { Releases = Release() };
        Assert.Equal("re-ran run 20's publish job for v0.1.20", f.Check());
        Assert.Equal(["api", "repos/o/r/actions/workflows/ci.yml/runs?branch=main&event=push&per_page=30", "--jq",
            ".workflow_runs[] | {id, run_number, run_attempt, head_sha, status, conclusion, created_at}"], f.Calls[0]);
        Assert.Contains(f.Calls, c => c.SequenceEqual(new[] { "api", "repos/o/r/releases?per_page=100", "--paginate", "--jq", ".[] | {id, tag_name, draft, prerelease, published_at}" }));
        Assert.Equal(["api", "-X", "POST", "repos/o/r/actions/jobs/2/rerun"], f.Calls[^1]);
        Assert.Single(f.Calls, c => c.Contains("POST"));
    }
    [Theory]
    [InlineData("", "success")]
    [InlineData("Quality-gate", "success")]
    [InlineData("quality-gate", "failure")]
    [InlineData("publish", "success")]
    public void Missing_case_mismatched_failed_or_duplicate_jobs_refuse(string gate, string conclusion) =>
        new Fixture { JobList = Jobs(gate, conclusion) }.Refuses("no finished run of main's newest 5 built, checked and handed its app to publish");
    [Fact]
    public void Only_the_five_newest_completed_runs_are_considered_in_descending_number_order()
    {
        var f = new Fixture { Runs = string.Join("\n", Enumerable.Range(1, 7).Select(n => Run(n))), JobList = "" };
        f.Check(); f.NoPost();
        Assert.Equal(new[] { 7, 6, 5, 4, 3 }.Select(n => $"repos/o/r/actions/runs/{n}/jobs?filter=latest&per_page=100"),
            f.Calls.Skip(1).Select(c => c[1]));
    }
    [Fact]
    public void Selection_skips_bad_newer_completed_runs_and_ignores_older_running_runs() =>
        Assert.Equal("re-ran run 20's publish job for v0.1.20", new Fixture { Runs = Run(19, "in_progress") + "\n" + Run() + "\n" + Run(21),
            JobsFor = path => path.Contains("/21/", StringComparison.Ordinal) ? Jobs() + "\n" + Jobs() : Jobs() }.Check());
    [Theory]
    [InlineData(2.999, true)]
    [InlineData(3, false)]
    public void Newer_incomplete_runs_hold_only_under_three_hours(double hours, bool hold)
    {
        var f = new Fixture { Runs = Run(21, "in_progress", hours: hours) + "\n" + Run() };
        Assert.Equal(hold ? "run 21 is still going and may publish first" : "re-ran run 20's publish job for v0.1.20", f.Check());
        if (hold) f.NoPost();
    }
    [Theory]
    [InlineData("refs/tags/v0.1.20", 1, "v0.1.20 is tagged already; nothing to re-run")]
    [InlineData("", 5, "::warning::run 20 was run 5 times; not re-running its publish again (v0.1.20 stays unpublished until a later run, or Quality, publishes)")]
    public void Existing_exact_tag_and_fifth_attempt_stop_before_reading_releases(string tags, int attempt, string expected)
    {
        var f = new Fixture { Tags = tags, Runs = Run(attempt: attempt) };
        Assert.Equal(expected, f.Check()); f.NoPost(); Assert.Equal(3, f.Calls.Count);
    }
    [Theory]
    [InlineData("v0.1.20")]
    [InlineData("v0.2.1")]
    [InlineData("V0.1.20")]
    public void Equal_or_higher_numeric_release_blocks(string tag) =>
        new Fixture { Releases = Release(tag) }.Refuses($"v0.1.20, main's newest green run's, is released or behind v{tag[1..]}");
    [Theory]
    [InlineData("behind")]
    [InlineData("identical")]
    [InlineData("diverged")]
    [InlineData("Ahead")]
    public void Only_exact_ahead_ancestry_is_accepted(string status) =>
        new Fixture { Releases = Release(), Ancestry = status }.Refuses($"{Sha} doesn't follow v0.1.19's commit ({status})");
    [Theory]
    [InlineData("tag\n" + Sha)]
    [InlineData("commit\nABCDEF0123456789abcdef0123456789abcdef01")]
    [InlineData("commit")]
    public void Unreadable_or_annotated_release_refs_warn_without_rerunning(string reference) =>
        new Fixture { Releases = Release(), Reference = reference }.Refuses("::warning::nothing re-run this time: couldn't read v0.1.19's commit; the next check tries again");
    [Theory]
    [InlineData(14.9, true)]
    [InlineData(15, false)]
    public void Newest_publication_of_any_kind_controls_spacing_and_drafts_do_not(double minutes, bool hold)
    {
        var f = new Fixture { Releases = Release() + "\n" + Release("other", minutes) + "\n" + Release("v999.0.0", draft: true, at: "bad") };
        Assert.Equal(hold ? "v0.1.20 waits: other was published 14.9 minutes ago" : "re-ran run 20's publish job for v0.1.20", f.Check());
        if (hold) f.NoPost();
    }
    [Theory]
    [InlineData("bad", "couldn't read other's publication time ('bad')")]
    [InlineData("2026-12-01T20:01:00Z", "other's publication time 2026-12-01T20:01:00.0000000+00:00 is in the future")]
    public void Invalid_or_future_publication_times_warn(string at, string message) =>
        new Fixture { Releases = Release("other", at: at) }.Refuses($"::warning::nothing re-run this time: {message}; the next check tries again");
    // Woken by CI, a deferred publish is waited for until its window opens (a few seconds past it), then checked once more.
    [Fact]
    public void A_deferred_publish_inside_the_wait_is_waited_for_then_re_run()
    {
        var f = new Fixture { Releases = Release() + "\n" + Release("other", 3) };
        var (output, sleeps) = f.CheckWaiting("--wait-minutes", "16");

        Assert.Equal(TimeSpan.FromMinutes(12) + TimeSpan.FromSeconds(5), Assert.Single(sleeps));
        Assert.Equal(["v0.1.20 waits: other was published 3.0 minutes ago", "re-ran run 20's publish job for v0.1.20"], output.Split('\n').Select(l => l.TrimEnd('\r')));
        Assert.Single(f.Calls, c => c.Contains("POST"));
    }
    [Theory]
    [InlineData("0", 3)]     // the schedule and a run by hand: one check
    [InlineData("11", 3)]    // the window opens after the wait would end
    public void A_window_that_opens_after_the_wait_is_not_waited_for(string minutes, double published)
    {
        var f = new Fixture { Releases = Release() + "\n" + Release("other", published) };
        var (output, sleeps) = f.CheckWaiting("--wait-minutes", minutes);

        Assert.Empty(sleeps);
        Assert.Equal($"v0.1.20 waits: other was published {published:N1} minutes ago", output);
        f.NoPost();
    }
    [Fact]
    public void A_release_that_lands_while_waiting_ends_the_wait_without_a_second_sleep()
    {
        var f = new Fixture { Releases = Release() + "\n" + Release("other", 10) };
        var reads = 0;
        f.JobsFor = _ => { if (++reads > 1) f.Releases = Release("v0.1.21", 0); return Jobs(); };
        var (output, sleeps) = f.CheckWaiting("--wait-minutes", "16");

        Assert.Single(sleeps);
        Assert.EndsWith("v0.1.20, main's newest green run's, is released or behind v0.1.21", output, StringComparison.Ordinal);
        f.NoPost();
    }
    [Theory]
    [InlineData("17")]
    [InlineData("-1")]
    [InlineData("x")]
    public void A_wait_outside_0_to_16_minutes_warns(string minutes) =>
        Assert.Equal("::warning::nothing re-run this time: --wait-minutes takes 0 to 16; the next check tries again", new Fixture().Check("--repository", "o/r", "--wait-minutes", minutes));
    [Theory]
    [InlineData("/workflows/")]
    [InlineData("/jobs?")]
    [InlineData("/matching-refs/")]
    [InlineData("/releases?")]
    [InlineData("/git/ref/")]
    [InlineData("/compare/")]
    [InlineData("/rerun")]
    public void Every_failed_api_call_warns_once_and_is_never_retried(string fail)
    {
        var f = new Fixture { Releases = Release(), Fail = fail };
        var message = fail switch {
            "/matching-refs/" => "couldn't read v0.1.20's tag", "/git/ref/" => "couldn't read v0.1.19's commit",
            "/compare/" => $"couldn't compare {Sha} with v0.1.19's commit", "/rerun" => "re-running run 20's publish job failed",
            _ => $"gh api {fPath(fail)} failed (1)" };
        Assert.Equal($"::warning::nothing re-run this time: {message}; the next check tries again", f.Check());
        Assert.Single(f.Calls, c => c.Any(a => a.Contains(fail, StringComparison.Ordinal)));
        if (fail != "/rerun") f.NoPost();
        static string fPath(string fail) => fail == "/workflows/" ? "repos/o/r/actions/workflows/ci.yml/runs?branch=main&event=push&per_page=30" :
            fail == "/jobs?" ? "repos/o/r/actions/runs/20/jobs?filter=latest&per_page=100" : "repos/o/r/releases?per_page=100";
    }
    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("not json")]
    public void Unreadable_run_metadata_warns_without_rerunning(string runs)
    {
        var f = new Fixture { Runs = runs };
        Assert.StartsWith("::warning::nothing re-run this time:", f.Check()); f.NoPost();
    }
    [Fact]
    public void Defaults_options_help_empty_runs_and_fourth_attempt_are_offline()
    {
        Assert.Contains("no finished run", new Fixture { Runs = "" }.Check());
        Assert.Contains("no finished run", new Fixture { JobList = Jobs(publish: "failure") }.Check());
        Assert.Contains("no finished run", new Fixture { JobList = Jobs().Split('\n')[0] }.Check());
        var f = new Fixture { Runs = Run(attempt: 4), Tags = "refs/tags/v1.2.200", Releases = Release("ignored", draft: true, at: "bad") };
        Assert.Equal("re-ran run 20's publish job for v1.2.20", f.Check("--repository", "x/y", "--workflow", "other.yml", "--version-prefix", "1.2."));
        Assert.Contains("/other.yml/", f.Calls[0][1]); Assert.Contains("repos/x/y/", f.Calls[^1][3]);
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["publish-pending", "--help"], output)); Assert.Contains("--repository", output.ToString());
        Assert.Contains("::warning::", new Fixture().Check("--repository")); Assert.Contains("::warning::", new Fixture().Check("--unknown", "x"));
    }

    const string Head = "0123456789abcdef0123456789abcdef01234567";
    const string Older = "1111111111111111111111111111111111111111";
    static string Commit(string sha, string parent, double hours = 1, string subject = "Change (#1)") =>
        JsonSerializer.Serialize(new { sha, parents = new[] { parent }, date = Now.AddHours(-hours).ToUniversalTime().ToString("o"), subject });
    static string Ring(string sha, string conclusion = "success", string status = "completed") =>
        JsonSerializer.Serialize(new { head_sha = sha, status, conclusion });
    static string Full(string sha, string conclusion = "success", string branch = "main", string status = "completed") =>
        JsonSerializer.Serialize(new { display_title = "Full " + sha, head_branch = branch, status, conclusion });
    sealed class Train
    {
        // Main's line: Head, then Sha (the latest release, v0.1.19).
        public string Releases = Release("v0.1.19", minutes: 5 * 60), Dispatches = "", Main = Head, R0 = Ring(Head), Full = PublishPendingCommandTests.Full(Head),
            Daily = Whole(9, "success"), Rings = "", Tagged = Sha, Plan = """{"name":"plan","conclusion":"success"}""", DailyJobs = "", Compare = "ahead", Trains = "",
            Commits = Commit(Head, Sha) + "\n" + Commit(Sha, Older, 6), Workflows = "", Fresh = "-", Pending = "";
        public List<string[]> Calls = [];
        public List<TimeSpan> Sleeps = [];
        // How far the clock moves on each read, as if the runner were preempted between reads.
        public TimeSpan Tick;
        // Which reads of the releases list fail (1-based), as a transient API error would.
        public HashSet<int> FailReleaseReads = [];
        int releaseReads;
        public string Check(string train = "true", string? pool = null)
        {
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            Assert.Equal(0, PublishPendingCommand.Run(["--repository", "o/r", "--release-train", train, .. pool is null ? Array.Empty<string>() : ["--train-pool", pool]], output, Exec, Now));
            return output.ToString().TrimEnd('\r', '\n');
        }
        // A run that may wait (--wait-minutes) on a clock its sleeps advance.
        public string CheckWaiting(params string[] extra)
        {
            var now = Now;
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            Assert.Equal(0, PublishPendingCommand.Run(["--repository", "o/r", "--release-train", "true", .. extra], output, Exec,
                () => { var read = now; now += Tick; return read; },
                d => { if (d < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(d)); Sleeps.Add(d); now += d; }));
            return output.ToString().TrimEnd('\r', '\n');
        }
        public static readonly string[] Chain = ["api", "-X", "POST", "repos/o/r/actions/workflows/publish-pending.yml/dispatches", "-f", "ref=main"];
        (int, string) Exec(IReadOnlyList<string> args)
        {
            Calls.Add(args.ToArray());
            var path = args[1] == "-X" ? args[3] : args[1];
            if (path.StartsWith("repos/o/r/releases?", StringComparison.Ordinal) && FailReleaseReads.Contains(++releaseReads)) return (1, "");
            return (0, path.Contains("/publish-pending.yml/", StringComparison.Ordinal) ? Pending :
                args[^1] == PublishPendingCommand.WorkflowChanges ? (path.StartsWith($"repos/o/r/compare/{Fresh}...", StringComparison.Ordinal) ? "" : Workflows) :
                path.StartsWith("repos/o/r/releases?", StringComparison.Ordinal) ? Releases :
                path.Contains("event=workflow_dispatch&status=completed", StringComparison.Ordinal) ? Rings :
                path.Contains("event=workflow_dispatch", StringComparison.Ordinal) ? Dispatches :
                path.StartsWith("repos/o/r/actions/runs/7/jobs?", StringComparison.Ordinal) ? Plan :
                path.StartsWith("repos/o/r/actions/runs/9/jobs?", StringComparison.Ordinal) ? DailyJobs :
                path == "repos/o/r/commits/main" ? Main :
                path.StartsWith("repos/o/r/commits?sha=", StringComparison.Ordinal) ? Commits :
                path.StartsWith("repos/o/r/compare/", StringComparison.Ordinal) ? Compare :
                path == "repos/o/r/git/matching-refs/heads/train/" ? Trains :
                path.Contains("event=push", StringComparison.Ordinal) ? R0 :
                path.Contains("/full.yml/", StringComparison.Ordinal) ? Full :
                path.Contains("event=schedule", StringComparison.Ordinal) ? Daily :
                path == "repos/o/r/commits/v0.1.19" ? Tagged : "");
        }
        public void Waits(string expected) { Assert.Equal(expected, Check()); Assert.DoesNotContain(Calls, c => c.Contains("POST")); }
        // A red, stale or missing daily ring holds the train but rechecks in 30 minutes: an idle main has no other wake (#10375).
        public void Retries(string expected)
        {
            Assert.Equal(expected + Environment.NewLine + "dispatched the next check; the window opens at 2026-12-01 20:30Z", Check());
            Assert.Single(Calls, c => c.Contains("POST"));
            Assert.Single(Calls, c => c.SequenceEqual(Chain));
        }
    }
    // A daily whole ring as the train reads it: a schedule run, or a Ring dispatch, created hours before Now.
    static string Whole(int id, string conclusion, double hours = 2, string title = "CI", string evt = "schedule") =>
        JsonSerializer.Serialize(new { id, @event = evt, display_title = title, conclusion, created_at = Now.AddHours(-hours) });
    static string Ref(string sha) => JsonSerializer.Serialize(new { @ref = "refs/heads/train/" + sha });
    static string Dispatch(string title, string status = "completed", string conclusion = "failure", double hours = 2) =>
        JsonSerializer.Serialize(new { id = 7, display_title = title, status, conclusion, created_at = Now.AddHours(-hours) });
    [Fact]
    public void Train_dispatches_main_head_once_the_newest_release_is_four_hours_old_and_its_rings_passed()
    {
        var f = new Train { Dispatches = Dispatch("Release dev " + Sha, conclusion: "success") };
        Assert.Equal($"dispatched the release train for {Head}, 0 commits behind main's head {Head} (R0 and R1 green; newest release v0.1.19)", f.Check());
        Assert.Equal(["api", "-X", "POST", "repos/o/r/actions/workflows/ci.yml/dispatches", "-f", "ref=main", "-f", "inputs[release]=train", "-f", "inputs[use_ab_ci]=true",
            "-f", $"inputs[commit]={Head}"], f.Calls[^1]);
        Assert.Single(f.Calls, c => c.Contains("POST"));
        Assert.Contains(f.Calls, c => c[1] == $"repos/o/r/commits?sha={Head}&per_page=100");
        Assert.Contains(f.Calls, c => c[1] == "repos/o/r/actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100");
        Assert.Contains(f.Calls, c => c[1] == $"repos/o/r/compare/{Sha}...{Head}");
        // Every page of the last 24 hours' dispatches.
        Assert.Contains(f.Calls, c => c[1] == "repos/o/r/actions/workflows/ci.yml/runs?branch=main&event=workflow_dispatch&created=%3E%3D2026-11-30T20:00:00Z&per_page=100" && c[2] == "--paginate");
        // No release yet: the first train leaves too.
        Assert.StartsWith("dispatched the release train", new Train { Releases = "" }.Check());
    }

    // Fable plan 6.1: main's head was green 12% of the time, so the train takes the newest green commit behind it (Eng R3's Dec 17 conditions).
    [Fact]
    public void Train_dispatches_the_newest_green_commit_behind_a_red_head_and_no_further_than_a_revert_the_release_or_8_hours()
    {
        const string Middle = "2222222222222222222222222222222222222222";
        string Line(string middleSubject = "Change (#2)", double middleHours = 2) =>
            Commit(Head, Middle) + "\n" + Commit(Middle, Older, middleHours, middleSubject) + "\n" + Commit(Older, Sha, 3) + "\n" + Commit(Sha, "", 9);
        var rings = Ring(Head, "failure") + "\n" + Ring(Middle, "in_progress", "in_progress") + "\n" + Ring(Older) + "\n" + Ring(Older, "failure");
        var full = Full(Head) + "\n" + Full(Middle) + "\n" + Full(Older);
        var f = new Train { Commits = Line(), R0 = rings, Full = full };
        Assert.Equal($"dispatched the release train for {Older}, 2 commits behind main's head {Head} (R0 and R1 green; newest release v0.1.19)", f.Check());
        Assert.Equal($"inputs[commit]={Older}", f.Calls[^1][^1]);
        Assert.Contains(f.Calls, c => c[1] == $"repos/o/r/compare/{Sha}...{Older}");
        // A revert stops the walk: an older commit may carry what it reverted.
        new Train { Commits = Line("Revert \"Change (#1)\""), R0 = rings, Full = full }
            .Waits($"no commit on main's line from its head {Head} (R0 failure, R1 success) back to the revert {Middle} (1 commits) has R0 and R1 green; the train waits");
        // A green revert itself may go.
        Assert.StartsWith($"dispatched the release train for {Middle}",
            new Train { Commits = Line("Revert \"Change (#1)\""), R0 = Ring(Middle) + "\n" + rings, Full = full }.Check());
        // Nothing more than 8 hours behind the head.
        new Train { Commits = Line(middleHours: 9.5), R0 = rings, Full = full }
            .Waits($"no commit on main's line from its head {Head} (R0 failure, R1 success) back 8 hours (1 commits) has R0 and R1 green; the train waits");
        // Nothing at or before the latest release.
        new Train { Commits = Line(), R0 = Ring(Head, "failure") + "\n" + Ring(Sha), Full = full + "\n" + Full(Sha) }
            .Waits($"no commit on main's line from its head {Head} (R0 failure, R1 success) back to v0.1.19 (3 commits) has R0 and R1 green; the train waits");
        // One train per commit, whichever is head.
        new Train { Commits = Line(), R0 = rings, Full = full, Dispatches = Dispatch("Release train " + Older) }
            .Waits($"the train ran for {Older} already (run 7, failure); it waits for a newer green commit");
        new Train { Compare = "diverged" }.Waits($"{Head} doesn't follow v0.1.19's commit (diverged)");
        // #9490: a train of a commit behind a workflow change runs main's workflow on older tools; it waits, and the head itself is never compared.
        var skewed = new Train { Commits = Line(), R0 = rings, Full = full, Workflows = ".github/workflows/ci.yml" };
        skewed.Waits($"the train waits: main's workflows changed after {Older} (.github/workflows/ci.yml), and a train runs main's workflow on its commit (#9490); it waits for a green commit after them");
        Assert.Contains(skewed.Calls, c => c.SequenceEqual(["api", $"repos/o/r/compare/{Older}...{Head}", "--jq", PublishPendingCommand.WorkflowChanges]));
        // Q22 on #9546: a newer FAST-green commit after the change (its FULL cancelled) gets the #9170 FULL instead of the train waiting forever.
        var recover = new Train { Commits = Line(), R0 = Ring(Middle) + "\n" + rings, Full = Full(Head) + "\n" + Full(Middle, "cancelled") + "\n" + Full(Older),
            Workflows = ".github/workflows/ci.yml", Fresh = Middle };
        Assert.Equal($"the train waits: main's workflows changed after {Older} (.github/workflows/ci.yml), and a train runs main's workflow on its commit (#9490); it waits for a green commit after them; started FULL (R1) for {Middle} on train/{Middle}", recover.Check());
        Assert.Equal(["api", "-X", "POST", "repos/o/r/actions/workflows/full.yml/dispatches", "-f", $"ref=train/{Middle}"], recover.Calls[^1]);
        Assert.DoesNotContain(recover.Calls, c => c.Contains("inputs[release]=train"));
        // That commit behind the change too: nothing to recover, it waits.
        new Train { Commits = Line(), R0 = Ring(Middle) + "\n" + rings, Full = Full(Head) + "\n" + Full(Middle, "cancelled") + "\n" + Full(Older), Workflows = ".github/workflows/ci.yml" }
            .Waits($"the train waits: main's workflows changed after {Older} (.github/workflows/ci.yml), and a train runs main's workflow on its commit (#9490); it waits for a green commit after them");
        var atHead = new Train { Workflows = ".github/workflows/ci.yml" };
        Assert.StartsWith($"dispatched the release train for {Head}", atHead.Check());
        Assert.DoesNotContain(atHead.Calls, c => c[^1] == PublishPendingCommand.WorkflowChanges);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void The_release_guard_reads_the_same_workflow_changes_as_the_train()
    {
        var ci = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));
        Assert.Contains($"--jq '.status + \" \" + ({PublishPendingCommand.WorkflowChanges})'", ci, StringComparison.Ordinal);
    }
    // The permanent win-arm64 waiver (#2454): Dec 15, one app-installer (win-arm64) failure in the daily ring held the train 20 hours.
    [Fact]
    public void A_daily_ring_red_only_on_waived_arm64_legs_does_not_hold_the_train()
    {
        var f = new Train { Daily = Whole(9, "failure"),
            DailyJobs = """{"name":"app-installer (win-arm64)","conclusion":"failure"}""" + "\n" + """{"name":"product (windows-11-arm)","conclusion":"timed_out"}""" + "\n" + """{"name":"plan","conclusion":"success"}""" };
        Assert.StartsWith("dispatched the release train", f.Check());
        Assert.Contains(f.Calls, c => c[1] == "repos/o/r/actions/runs/9/jobs?filter=latest&per_page=100" && c[2] == "--paginate");
    }

    // Dec 22: the 04:17 cron fired late or not at all and its last run was red on a stale commit, so nothing released for 37 hours.
    // The newest completed schedule or Ring (a release=none dispatch of main) counts, red or green; over 36 hours old, none does.
    [Fact]
    public void The_newest_schedule_or_ring_is_the_daily_ring_and_one_over_36_hours_old_holds_the_train()
    {
        var staleRed = Whole(9, "failure", hours: 30);
        Assert.StartsWith("dispatched the release train", new Train { Daily = staleRed, Rings = Whole(8, "success", 3, "Ring " + Head, "workflow_dispatch") }.Check());
        new Train { Daily = Whole(9, "success", 30), Rings = Whole(8, "failure", 3, "Ring " + Head, "workflow_dispatch") }
            .Retries("the latest daily whole ring is failure; the train waits for it to pass");
        // A cancelled Ring is no result (#9451 Hv9jZ): the older red schedule is still the daily ring.
        new Train { Daily = staleRed, Rings = Whole(8, "cancelled", 3, "Ring " + Head, "workflow_dispatch") }
            .Retries("the latest daily whole ring is failure; the train waits for it to pass");
        new Train { Daily = Whole(9, "success", 37) }
            .Retries("the newest daily whole ring is from 2026-11-30 07:00Z, over 36 hours old; dispatch a Ring (release=none) of main");
        new Train { Daily = "" }.Retries("no completed daily whole ring (schedule or Ring) on main");
        var f = new Train(); f.Check();
        Assert.Contains(f.Calls, c => c[1] == "repos/o/r/actions/workflows/ci.yml/" + DailyRing.Dispatch);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void The_release_guard_reads_the_daily_ring_as_the_train_does()
    {
        var ci = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));
        Assert.Contains(DailyRing.Select, ci, StringComparison.Ordinal);
        Assert.Contains(DailyRing.Schedule, ci, StringComparison.Ordinal);
        Assert.Contains(DailyRing.Dispatch, ci, StringComparison.Ordinal);
        Assert.Contains("36 hours ago", ci, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void The_release_guard_waives_the_same_arm64_legs()
    {
        var ci = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));
        Assert.Contains("grep -vxF " + string.Join(" ", Arm64Waiver.Waivable.Select(name => $"-e '{name}'")), ci, StringComparison.Ordinal);
    }

    // Dec 27: GitHub's schedule gapped about 4 hours and the train missed its 09:35Z window. A train that waits sleeps toward the window
    // within its budget, then chains the next check by dispatching this workflow, so main idle still leaves within 15 minutes (#10362).
    [Fact]
    public void Train_sleeps_to_a_window_inside_its_budget_and_then_leaves()
    {
        var f = new Train { Releases = Release("v0.1.19", minutes: 3 * 60 + 50) };
        var output = f.CheckWaiting("--wait-minutes", "16");
        Assert.Equal([TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(5)], f.Sleeps);
        Assert.StartsWith("the train waits: v0.1.19 was published 3.8 hours ago; the next may leave from 2026-12-01 20:10Z" + Environment.NewLine + "dispatched the release train for " + Head, output);
        Assert.DoesNotContain(f.Calls, c => c.SequenceEqual(Train.Chain));
    }

    [Fact]
    public void Train_chains_the_next_check_when_its_window_is_past_the_budget()
    {
        var f = new Train { Releases = Release("v0.1.19", minutes: 3 * 60) };
        var output = f.CheckWaiting("--wait-minutes", "16", "--wake", "schedule");
        Assert.Equal([TimeSpan.FromMinutes(16)], f.Sleeps);
        Assert.Equal(string.Join(Environment.NewLine,
            "woken by schedule",
            "the train waits: v0.1.19 was published 3.0 hours ago; the next may leave from 2026-12-01 21:00Z",
            "dispatched the next check; the window opens at 2026-12-01 21:00Z"), output);
        Assert.Single(f.Calls, c => c.SequenceEqual(Train.Chain));
        // No budget: it chains at once.
        var now = new Train { Releases = Release("v0.1.19", minutes: 3 * 60) };
        Assert.EndsWith("dispatched the next check; the window opens at 2026-12-01 21:00Z", now.Check());
        Assert.Empty(now.Sleeps);
        Assert.Single(now.Calls, c => c.SequenceEqual(Train.Chain));
        // Slow API calls are charged to the budget: the clock is read after Train, so 9 minutes of reads leave a 7-minute sleep.
        var slow = new Train { Releases = Release("v0.1.19", minutes: 3 * 60), Tick = TimeSpan.FromMinutes(9) };
        Assert.EndsWith("dispatched the next check; the window opens at 2026-12-01 21:00Z", slow.CheckWaiting("--wait-minutes", "16"));
        Assert.Equal([TimeSpan.FromMinutes(7)], slow.Sleeps);
        // A check already queued (a schedule or dispatch run waiting on the job's concurrency group) is the next check.
        var queued = new Train { Releases = Release("v0.1.19", minutes: 3 * 60), Pending = """{"id":1}""" };
        Assert.EndsWith("the next check is queued already (run 1)", queued.Check());
        Assert.DoesNotContain(queued.Calls, c => c.Contains("POST"));
        // Only a queued schedule or dispatch run counts: a CI or Full wake's job may be skipped (its if:), so it isn't a check.
        var read = Assert.Single(queued.Calls, c => c[1] == "repos/o/r/actions/workflows/publish-pending.yml/runs?per_page=30");
        Assert.Equal(".workflow_runs[] | select(.status != \"completed\" and .status != \"in_progress\" and (.event == \"schedule\" or .event == \"workflow_dispatch\")) | {id}", read[^1]);
    }

    // Once the window is open a red daily ring held the train with no next check, and a later scheduled CI or Ring isn't a wake
    // (the job's if:), so an idle main stayed held until cron. The ring waits like a window and chains, so each run re-reads it (#10375).
    [Fact]
    public void A_red_daily_ring_rechecks_and_chains_the_next_check()
    {
        var f = new Train { Daily = Whole(9, "failure") };
        var output = f.CheckWaiting("--wait-minutes", "16");
        Assert.Equal([TimeSpan.FromMinutes(16)], f.Sleeps);
        Assert.Equal(string.Join(Environment.NewLine,
            "the latest daily whole ring is failure; the train waits for it to pass",
            "dispatched the next check; the window opens at 2026-12-01 20:30Z"), output);
        Assert.Single(f.Calls, c => c.SequenceEqual(Train.Chain));
    }

    // A release run still going left no due time, so the chain stopped and an idle main waited for cron. It rechecks in 10 minutes (#10375).
    [Fact]
    public void A_running_release_rechecks_and_chains_the_next_check()
    {
        var running = Dispatch("Release critical " + Sha, "in_progress");
        var f = new Train { Dispatches = running };
        Assert.Equal($"release run 7 (Release critical {Sha}) is still going" + Environment.NewLine +
            "dispatched the next check; the window opens at 2026-12-01 20:10Z", f.Check());
        Assert.Single(f.Calls, c => c.SequenceEqual(Train.Chain));
        var waiting = new Train { Dispatches = running };
        Assert.EndsWith("dispatched the next check; the window opens at 2026-12-01 20:20Z", waiting.CheckWaiting("--wait-minutes", "16"));
        Assert.Equal([TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(6)], waiting.Sleeps);
        Assert.Single(waiting.Calls, c => c.SequenceEqual(Train.Chain));
    }

    // A re-read after the sleep that failed ended the run with a warning and no next check (#10375). It retries each minute within
    // the budget, then chains to the window it knew.
    [Fact]
    public void A_failed_re_read_after_a_sleep_retries_then_chains()
    {
        var f = new Train { Releases = Release("v0.1.19", minutes: 3 * 60 + 50), FailReleaseReads = [2, 3, 4, 5, 6, 7, 8] };
        var output = f.CheckWaiting("--wait-minutes", "16");
        Assert.Equal([TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(5), .. Enumerable.Repeat(TimeSpan.FromMinutes(1), 5), TimeSpan.FromSeconds(55)], f.Sleeps);
        Assert.Contains("::warning::couldn't re-read the train:", output);
        Assert.EndsWith("dispatched the next check; the window opens at 2026-12-01 20:10Z", output);
        Assert.Single(f.Calls, c => c.SequenceEqual(Train.Chain));
        // One failed re-read, then the window is open: the train leaves.
        var once = new Train { Releases = Release("v0.1.19", minutes: 3 * 60 + 50), FailReleaseReads = [2] };
        Assert.Contains("dispatched the release train for " + Head, once.CheckWaiting("--wait-minutes", "16"));
        Assert.Equal([TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1)], once.Sleeps);
    }

    [Fact]
    public void Train_waits_without_dispatching_until_main_head_would_pass_the_release_guard()
    {
        // Main's head is the release already: nothing to wait for, so nothing is chained.
        new Train { Releases = Release("v0.1.19", minutes: 3 * 60), Tagged = Head }.Waits("the train waits: v0.1.19 was published 3.0 hours ago; the next may leave from 2026-12-01 21:00Z");
        new Train { Dispatches = Dispatch("Release train " + Head) }.Waits($"the train ran for {Head} already (run 7, failure); it waits for a newer green commit");
        new Train { Dispatches = Dispatch("Release train " + Head, hours: 0.5), Plan = "" }.Waits($"the train ran for {Head} less than an hour ago (run 7, failure)");
        // The guard refused that head's train (main had moved on when it was dispatched): it may go again.
        var refused = new Train { Dispatches = Dispatch("Release train " + Head), Plan = """{"name":"plan","conclusion":"failure"}""" };
        Assert.StartsWith("dispatched the release train", refused.Check());
        const string Waits = "back to v0.1.19 (1 commits) has R0 and R1 green; the train waits";
        new Train { R0 = Ring(Head, null!, "in_progress") }.Waits($"no commit on main's line from its head {Head} (R0 in_progress, R1 success) {Waits}");
        new Train { R0 = "" }.Waits($"no commit on main's line from its head {Head} (R0 none, R1 success) {Waits}");
        // The newest R0 per commit counts; skipped and cancelled R1 runs don't.
        new Train { R0 = Ring(Head, "failure") + "\n" + Ring(Head) }.Waits($"no commit on main's line from its head {Head} (R0 failure, R1 success) {Waits}");
        new Train { Full = Full(Head, "cancelled") + "\n" + Full(Head, "failure") }.Waits($"no commit on main's line from its head {Head} (R0 success, R1 failure) {Waits}");
        new Train { Full = Full(Sha), Trains = Ref(Head) }.Waits($"no commit on main's line from its head {Head} (R0 success, R1 none) {Waits} for FULL on {Head} (R1 requested)");
        new Train { Daily = Whole(9, "timed_out") }.Retries("the latest daily whole ring is timed_out; the train waits for it to pass");
        // A daily red on another leg, or red with no failed job to show for it, still holds the train.
        new Train { Daily = Whole(9, "failure"), DailyJobs = """{"name":"app-installer (win-arm64)","conclusion":"failure"}""" + "\n" + """{"name":"product (ubuntu-latest, 2/4)","conclusion":"failure"}""" }
            .Retries("the latest daily whole ring is failure; the train waits for it to pass");
        new Train { Daily = Whole(9, "failure") }.Retries("the latest daily whole ring is failure; the train waits for it to pass");
        new Train { Tagged = Head }.Waits($"{Head} is released already as v0.1.19");
        Assert.StartsWith("::warning::nothing re-run this time: main's head is 'main', not a commit", new Train { Main = "main" }.Check());
        Assert.StartsWith("::warning::nothing re-run this time: --release-train takes true or false", new Train().Check("yes"));
        // The pool (AB_CI_TRAIN_POOL): hosted leaves use_ab_ci off, so nothing of the train waits for the release pool; release is the default.
        foreach (var (pool, input) in new[] { ("hosted", "inputs[use_ab_ci]=false"), ("release", "inputs[use_ab_ci]=true") })
        {
            var t = new Train { Dispatches = Dispatch("Release dev " + Sha, conclusion: "success") }; t.Check(pool: pool);
            Assert.Equal(input, t.Calls[^1][9]);
        }
        Assert.StartsWith("::warning::nothing re-run this time: --train-pool takes release or hosted", new Train().Check(pool: "ab-ci-pr"));
        // Off, the deferred-publish check runs as before and dispatches nothing.
        var off = new Train(); off.Check("false"); Assert.DoesNotContain(off.Calls, c => c.Any(a => a.Contains("dispatches", StringComparison.Ordinal)));
    }

    // #9170: main's pushed FULL runs stand down for a newer head, so on a busy main no commit had both rings and no train left Dec 19-21.
    [Fact]
    public void Train_starts_full_on_a_train_ref_for_the_newest_fast_green_commit_and_deletes_finished_train_refs()
    {
        const string Waits = "back to v0.1.19 (1 commits) has R0 and R1 green; the train waits";
        var f = new Train { Full = Full(Head, "cancelled") };
        Assert.Equal($"no commit on main's line from its head {Head} (R0 success, R1 none) {Waits}; started FULL (R1) for {Head} on train/{Head}", f.Check());
        Assert.Equal(["api", "-X", "POST", "repos/o/r/git/refs", "-f", $"ref=refs/heads/train/{Head}", "-f", $"sha={Head}"], f.Calls[^2]);
        Assert.Equal(["api", "-X", "POST", "repos/o/r/actions/workflows/full.yml/dispatches", "-f", $"ref=train/{Head}"], f.Calls[^1]);
        // Its FULL going (or the ref there, the run not yet listed): no second start.
        new Train { Full = Full(Head, null!, $"train/{Head}", "in_progress"), Trains = Ref(Head) }
            .Waits($"no commit on main's line from its head {Head} (R0 success, R1 in_progress) {Waits} for FULL on {Head} (R1 in_progress)");
        // Green there, the train dispatches it; a FULL run on another branch never counts.
        Assert.StartsWith($"dispatched the release train for {Head}", new Train { Full = Full(Head, branch: $"train/{Head}"), Trains = Ref(Head) }.Check());
        new Train { Full = Full(Head, branch: "proof"), Trains = Ref(Head) }
            .Waits($"no commit on main's line from its head {Head} (R0 success, R1 none) {Waits} for FULL on {Head} (R1 requested)");
        // A failed FULL, a finished train or a commit off the walk deletes its ref.
        var failed = new Train { Full = Full(Head, "failure", $"train/{Head}"), Trains = Ref(Head) + "\n" + Ref(Sha) };
        failed.Check();
        Assert.Equal(2, failed.Calls.Count(c => c.Contains("DELETE")));
        Assert.Contains(failed.Calls, c => c.SequenceEqual(["api", "-X", "DELETE", $"repos/o/r/git/refs/heads/train/{Sha}"]));
        var ran = new Train { Full = Full(Head, branch: $"train/{Head}"), Trains = Ref(Head), Dispatches = Dispatch("Release train " + Head) };
        ran.Check();
        Assert.Contains(ran.Calls, c => c.SequenceEqual(["api", "-X", "DELETE", $"repos/o/r/git/refs/heads/train/{Head}"]));
    }
}

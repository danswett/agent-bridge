using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>
/// full.yml, the FULL lane (S2, #4104, quality/README.md §4.7). Piece 4 moved the spikes jobs here from ci.yml; a FULL job never
/// gates a merge, so none of it may run for a pull request, and each job tests the commit the FAST run passed on.
/// </summary>
public class FullWorkflowTests
{
    const string Sha = "${{ needs.trigger.outputs.tested }}";

    static string Root => ChangedFiles.RepoRoot(AppContext.BaseDirectory);

    static YamlMappingNode Load(string path)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(Root, path))));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static YamlMappingNode Jobs(string workflow) => (YamlMappingNode)Load($".github/workflows/{workflow}")["jobs"];

    static string Scalar(YamlNode node, string key) => ((YamlScalarNode)((YamlMappingNode)node)[key]).Value!;

    static string Expression(string value) => value.Trim().StartsWith("${{", StringComparison.Ordinal) ? value.Trim()[3..^2].Trim() : value.Trim();

    [Fact]
    public void Full_yml_has_the_trigger_job_the_spikes_pwa_e2e_and_the_gate_and_ci_yml_no_longer_has_them()
    {
        Assert.Equal(["full-gate", "pwa-e2e", "pwa-ui", "spikes", "spikes-linux", "trigger"], Jobs("full.yml").Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Jobs("ci.yml").Children.Keys, k => k.ToString().StartsWith("spikes", StringComparison.Ordinal) || k.ToString().StartsWith("pwa-", StringComparison.Ordinal));
    }

    [Fact]
    public void S1_retirement_preserves_results_and_native_builds_without_the_PowerShell_harness()
    {
        var s1 = Path.Combine(Root, "spikes", "s1-console-injection");
        Assert.Empty(Directory.EnumerateFiles(s1, "*.ps1", SearchOption.AllDirectories));
        Assert.True(File.Exists(Path.Combine(s1, "RESULTS.md")));
        Assert.True(File.Exists(Path.Combine(s1, "Injector", "Injector.csproj")));

        var steps = ((YamlSequenceNode)((YamlMappingNode)Jobs("full.yml")["spikes"])["steps"]).Children
            .OfType<YamlMappingNode>().Where(s => s.Children.ContainsKey("run")).ToList();
        Assert.DoesNotContain(steps, s => Scalar(s, "run").Contains("Parser]::ParseFile", StringComparison.Ordinal));
        var build = steps.Single(s => Scalar(s, "name") == "Build spike projects");
        Assert.Contains("Get-ChildItem spikes -Recurse -Filter *.csproj", Scalar(build, "run"), StringComparison.Ordinal);
        Assert.Contains("dotnet build $p.FullName", Scalar(build, "run"), StringComparison.Ordinal);
        Assert.Contains("if ($LASTEXITCODE) { exit $LASTEXITCODE }", Scalar(build, "run"), StringComparison.Ordinal);
    }

    [Fact]
    public void Full_yml_runs_after_a_finished_ci_run_on_main_or_by_hand_and_never_for_a_pull_request_or_a_push()
    {
        var on = (YamlMappingNode)Load(".github/workflows/full.yml")["on"];
        var run = (YamlMappingNode)on["workflow_run"];
        var dispatch = on["workflow_dispatch"];

        Assert.Equal(["workflow_dispatch", "workflow_run"], on.Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
        Assert.Equal(["CI"], ((YamlSequenceNode)run["workflows"]).Children.Select(c => c.ToString()));
        Assert.Equal(["completed"], ((YamlSequenceNode)run["types"]).Children.Select(c => c.ToString()));
        Assert.Equal(["main"], ((YamlSequenceNode)run["branches"]).Children.Select(c => c.ToString()));
        // a run by hand names no commit: its one input is the apt-fallback boolean (see A_run_by_hand_takes_no_commit_input_and_the_one_boolean_never_reaches_a_checkout)
        Assert.Equal(["force-apt-fallback"], ((YamlMappingNode)((YamlMappingNode)dispatch)["inputs"]).Children.Keys.Select(k => k.ToString()));
    }

    [Theory]
    [InlineData("workflow_run", "success", "push", "main", "x", true)]
    [InlineData("workflow_run", "failure", "push", "main", "x", true)]
    [InlineData("workflow_run", "success", "push", "main", "", false)]
    [InlineData("workflow_run", "failure", "push", "main", "", false)]
    [InlineData("workflow_run", "cancelled", "push", "main", "x", false)]
    [InlineData("workflow_run", "timed_out", "push", "main", "x", false)]
    [InlineData("workflow_run", "success", "pull_request", "main", "x", false)]
    [InlineData("workflow_run", "success", "push", "feature", "x", false)]
    [InlineData("workflow_dispatch", null, null, null, "x", true)]
    public void The_trigger_job_says_ok_only_for_a_push_run_of_ci_on_main_whose_commit_step_named_a_commit_or_a_run_by_hand(string eventName, string? conclusion, string? runEvent, string? branch, string tested, bool ok)
    {
        var job = (YamlMappingNode)Jobs("full.yml")["trigger"];
        var output = Scalar(job["outputs"], "ok");

        var value = MergeRuleTests.IfExpression.Value(Expression(output), new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName,
            ["github.event.workflow_run.conclusion"] = conclusion,
            ["github.event.workflow_run.event"] = runEvent,
            ["github.event.workflow_run.head_branch"] = branch,
            ["steps.commit.outputs.tested"] = tested,
            ["steps.newer.outputs.newest"] = "true",
        });

        Assert.Equal(ok, value is true || value is string s && s == "true");
    }

    [Fact]
    public void Every_other_job_waits_for_the_trigger_and_runs_only_when_it_says_ok_and_each_checkout_is_the_commit_ci_passed_on()
    {
        var jobs = Jobs("full.yml");
        foreach (var (id, job) in jobs.Children.Where(j => j.Key.ToString() is not ("trigger" or "full-gate")))
        {
            var needs = ((YamlMappingNode)job)["needs"];
            Assert.Equal(["trigger"], needs is YamlSequenceNode many ? many.Children.Select(c => c.ToString()) : [needs.ToString()]);
            Assert.Equal("needs.trigger.outputs.ok == 'true'", Expression(Scalar(job, "if")));
        }
        foreach (var (id, job) in jobs.Children)
            foreach (var step in ((YamlSequenceNode)((YamlMappingNode)job)["steps"]).Children.OfType<YamlMappingNode>()
                .Where(s => s.Children.ContainsKey("uses") && Scalar(s, "uses").StartsWith("actions/checkout@", StringComparison.Ordinal)))
            {
                var with = (YamlMappingNode)step["with"];
                Assert.True(Scalar(with, "ref") == Sha, $"{id}'s checkout isn't the commit the FAST run passed on");
                Assert.Equal("false", Scalar(with, "persist-credentials"));
            }
    }

    [Fact]
    public void Each_main_push_run_has_its_own_group_so_no_FULL_run_cancels_another_commits_and_a_run_by_hand_has_a_group_per_commit()
    {
        var concurrency = (YamlMappingNode)Load(".github/workflows/full.yml")["concurrency"];
        object? Value(string key, Dictionary<string, string?> context) => MergeRuleTests.IfExpression.Value(Expression(Scalar(concurrency, key)), context);
        Dictionary<string, string?> Push(string source, string runId) => new() { ["github.event_name"] = "workflow_run", ["github.event.workflow_run.event"] = "push", ["github.event.workflow_run.id"] = source, ["github.run_id"] = runId };

        var daily = new Dictionary<string, string?> { ["github.event_name"] = "workflow_run", ["github.event.workflow_run.event"] = "schedule", ["github.run_id"] = "77" };
        var hand = new Dictionary<string, string?> { ["github.event_name"] = "workflow_dispatch", ["github.sha"] = "abc123" };

        // Main's CI runs finish out of order: an older run's late FULL run and the newer run's never share a group, and nothing cancels.
        Assert.Equal("full-main-105", Value("group", Push("105", "900")));
        Assert.Equal("full-main-103", Value("group", Push("103", "901")));
        Assert.Equal(false, Value("cancel-in-progress", Push("103", "901")));
        Assert.Equal("full-run-77", Value("group", daily));
        Assert.Equal("full-abc123", Value("group", hand));
        Assert.Equal(true, Value("cancel-in-progress", hand));
    }

    // #2567: a CI completion that wasn't a push skips every job, so the run ends skipped and never shadows the commit's real FULL run.
    [Theory]
    [InlineData("workflow_run", "push", true)]
    [InlineData("workflow_run", "schedule", false)]
    [InlineData("workflow_run", "workflow_dispatch", false)]
    [InlineData("workflow_dispatch", "", true)]
    public void A_CI_completion_that_was_not_a_push_skips_the_trigger_and_the_gate(string eventName, string upstream, bool runs)
    {
        var jobs = Jobs("full.yml");
        var context = new Dictionary<string, string?> { ["github.event_name"] = eventName, ["github.event.workflow_run.event"] = upstream };

        var trigger = MergeRuleTests.IfExpression.Evaluate(Expression(Scalar(jobs["trigger"], "if")), context);
        context["needs.trigger.result"] = trigger ? "success" : "skipped";
        var gate = MergeRuleTests.IfExpression.Evaluate(Expression(Scalar(jobs["full-gate"], "if")), context);

        Assert.Equal(runs, trigger);
        Assert.Equal(runs, gate);
    }

    [Fact]
    public void The_merge_rule_waits_only_on_jobs_ci_yml_has()
    {
        var ciJobs = Jobs("ci.yml").Children.Keys.Select(k => k.ToString()).ToHashSet(StringComparer.Ordinal);
        var green = (YamlMappingNode)Load("quality/merge-rule.yml")["main_green"];

        var missing = ((YamlSequenceNode)green["jobs"]).Children.Select(j => j.ToString()).Where(j => !ciJobs.Contains(j.Split(" (")[0]));

        Assert.Empty(missing);
    }

    /// <summary>
    /// CodeQL's cache-poisoning alerts on #4254: FULL runs in the default branch's context and checks out a commit to test. Only the trigger job reads the
    /// event's commit: it reads the CI run itself through the API (by number), refuses anything but 40 lowercase hex, and every other job checks out that
    /// output, so no checkout or cache step takes a commit straight from the event.
    /// </summary>
    [Fact]
    public void Only_the_trigger_reads_the_events_commit_and_hands_on_a_verified_one_that_every_checkout_uses()
    {
        var text = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "full.yml")).Replace("\r\n", "\n");
        var trigger = (YamlMappingNode)Jobs("full.yml")["trigger"];
        var step = ((YamlSequenceNode)trigger["steps"]).Children.OfType<YamlMappingNode>().Single(s => s.Children.ContainsKey("id") && Scalar(s, "id") == "commit");
        var script = Scalar(step, "run");

        Assert.Equal("${{ steps.commit.outputs.tested }}", Scalar(trigger["outputs"], "tested"));
        Assert.Equal("${{ steps.commit.outputs.ci-run-id }}", Scalar(trigger["outputs"], "ci-run-id"));
        Assert.Equal("${{ steps.commit.outputs.ci-run-number }}", Scalar(trigger["outputs"], "ci-run-number"));
        Assert.Equal("read", Scalar(trigger["permissions"], "actions"));
        foreach (var part in new[] { "gh api \"repos/$REPO/actions/runs/$RUN_ID/attempts/$ATTEMPT\"", "head_branch", "^[1-9][0-9]*$", "^[0-9a-f]{40}$", "echo \"tested=$sha\"" })
            Assert.Contains(part, script, StringComparison.Ordinal);
        // The event's commit only names the run (run-name, which release-full-run reads as the tested commit), never a checkout.
        Assert.DoesNotContain("github.event.workflow_run.head_sha", text.Replace("run-name: Full ${{ github.event.workflow_run.head_sha || github.sha }}", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void Pwa_ui_runs_the_nine_legs_whose_names_are_the_ones_Pages_waits_for_and_none_of_it_is_for_a_pull_request()
    {
        var job = (YamlMappingNode)Jobs("full.yml")["pwa-ui"];
        var include = (YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)job["strategy"])["matrix"])["include"];
        var legs = include.Children.Select(l => $"pwa-ui ({Scalar(l, "name")})").Order(StringComparer.Ordinal).ToArray();
        var pages = System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(Root, "quality", "pages-jobs.json")))!
            .Where(n => n.StartsWith("pwa-ui", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(pages, legs);
        Assert.Equal(["chromium", "chromium", "chromium", "webkit", "webkit", "webkit", "webkit", "webkit", "webkit"], include.Children.Select(l => Scalar(l, "project")).Order(StringComparer.Ordinal));
        // Each leg's name is its project and shard, and each browser's shards are 1/N to N/N.
        foreach (var leg in include.Children)
            Assert.Equal($"{Scalar(leg, "project")} {Scalar(leg, "shard")}", Scalar(leg, "name"));
        foreach (var browser in include.Children.GroupBy(l => Scalar(l, "project")))
            Assert.Equal(Enumerable.Range(1, browser.Count()).Select(i => $"{i}/{browser.Count()}"), browser.Select(l => Scalar(l, "shard")));
        Assert.DoesNotContain("pull_request'", File.ReadAllText(Path.Combine(Root, ".github", "workflows", "full.yml")).Replace("pull_request_target", "", StringComparison.Ordinal)
            .Split('\n').Where(l => !l.TrimStart().StartsWith('#')).Aggregate("", (a, l) => a + l));
    }

    // The trigger's commit step, run for real under bash with a stub gh, as CriticalReleaseTests does for ci.yml's guard.
    static (int Code, string Output, string Log) RunCommitStep(string eventName, string refSha, string? runLine = null, bool ghFails = false, string id = "commit", string runId = "4242", string? jobs = null, bool jobsFail = false, string attempt = "1")
    {
        var bash = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe") : "/bin/bash";
        var step = ((YamlSequenceNode)((YamlMappingNode)Jobs("full.yml")["trigger"])["steps"]).Children.OfType<YamlMappingNode>()
            .Single(s => s.Children.ContainsKey("id") && Scalar(s, "id") == id);
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"trigger-{Guid.NewGuid():N}")).FullName;
        // The jobs read gets its own reply (one name<TAB>conclusion line per job, as its --jq prints them); every other read gets GH_RUN.
        var script = "gh() { echo \"gh $*\" >> \"$GH_LOG\"; [ -z \"$GH_FAILS\" ] || return 1; case \"$*\" in *'/jobs?'*) [ -z \"$GH_JOBS_FAIL\" ] || return 1; printf '%s\\n' \"$GH_JOBS\";; *) printf '%s\\n' \"$GH_RUN\";; esac; }\n"
            + "set -eo pipefail\n" + Scalar(step, "run");
        var start = new System.Diagnostics.ProcessStartInfo(bash, ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (key, value) in new[] { ("EVENT", eventName), ("RUN_ID", eventName == "workflow_run" ? runId : ""), ("ATTEMPT", eventName == "workflow_run" ? attempt : ""), ("REF_SHA", refSha), ("REPO", "danswett/agent-bridge"), ("GH_TOKEN", "x"),
                     ("GH_LOG", Path.Combine(dir, "gh.log")), ("GH_RUN", runLine ?? ""), ("GH_FAILS", ghFails ? "1" : ""), ("GH_JOBS", jobs ?? ""), ("GH_JOBS_FAIL", jobsFail ? "1" : ""),
                     ("WAIVED", step.Children.TryGetValue("env", out var env) && ((YamlMappingNode)env).Children.ContainsKey("WAIVED") ? Scalar(env, "WAIVED") : ""),
                     ("GITHUB_OUTPUT", Path.Combine(dir, "out")), ("GITHUB_STEP_SUMMARY", Path.Combine(dir, "summary")) })
            start.Environment[key] = value;
        using var p = System.Diagnostics.Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        var outFile = Path.Combine(dir, "out"); var log = Path.Combine(dir, "gh.log"); var summary = Path.Combine(dir, "summary");
        return (p.ExitCode, output + (File.Exists(outFile) ? File.ReadAllText(outFile) : "") + (File.Exists(summary) ? File.ReadAllText(summary) : ""), File.Exists(log) ? File.ReadAllText(log) : "");
    }

    static readonly string Tip = new('c', 40), RunSha = new('a', 40);

    // Main's CI runs overlap and finish out of order. A sustained-merge timeline (a merge every 10 minutes, FAST 18): each completion is
    // tested when it is the newest green push run so far, so FULL never starves, and an older run finishing late is never tested.
    [Fact, Trait("Category", "Process")]
    public void Only_the_newest_green_push_run_is_tested_so_a_sustained_merge_timeline_never_starves_and_a_late_older_run_never_runs()
    {
        var trigger = (YamlMappingNode)Jobs("full.yml")["trigger"];
        var completions = new[] { 101, 102, 103, 105, 104, 106, 107, 109, 108, 110 };
        var tested = new List<int>();
        var newest = 0;
        foreach (var run in completions)
        {
            newest = Math.Max(newest, run);
            var (code, output, log) = RunCommitStep("workflow_run", "", newest.ToString(), id: "newer", runId: run.ToString());
            Assert.Equal(0, code);
            Assert.Contains("ci.yml/runs?branch=main&event=push&status=success&per_page=1", log, StringComparison.Ordinal);
            var context = new Dictionary<string, string?> { ["github.event_name"] = "workflow_run", ["github.event.workflow_run.conclusion"] = "success",
                ["github.event.workflow_run.event"] = "push", ["github.event.workflow_run.head_branch"] = "main", ["steps.commit.outputs.tested"] = RunSha,
                ["steps.newer.outputs.newest"] = output.Contains("newest=true", StringComparison.Ordinal) ? "true" : "false" };
            if (MergeRuleTests.IfExpression.Evaluate(Expression(Scalar(trigger["outputs"], "ok")), context)) tested.Add(run);
        }
        Assert.Equal([101, 102, 103, 105, 106, 107, 109, 110], tested);
        // An unreadable or malformed answer tests anyway.
        Assert.Contains("newest=true", RunCommitStep("workflow_run", "", ghFails: true, id: "newer", runId: "104").Output, StringComparison.Ordinal);
        Assert.Contains("newest=true", RunCommitStep("workflow_run", "", "null", id: "newer", runId: "104").Output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_run_name_carries_the_commit_under_test_for_a_FAST_completion_and_for_a_run_by_hand()
    {
        var name = Load(".github/workflows/full.yml")["run-name"].ToString();
        string Name(Dictionary<string, string?> context) => "Full " + MergeRuleTests.IfExpression.Value(Expression(name["Full ".Length..]), context);
        Assert.Equal("Full " + RunSha, Name(new() { ["github.event.workflow_run.head_sha"] = RunSha, ["github.sha"] = Tip }));
        Assert.Equal("Full " + Tip, Name(new() { ["github.sha"] = Tip }));
    }

    static string FastRun(string sha, string branch = "main", string evt = "push", string conclusion = "success") =>
        string.Join('\t', sha, branch, evt, "4242", "9876", conclusion, "completed", ".github/workflows/ci.yml", "danswett/agent-bridge");

    static string JobLines(params (string Name, string Conclusion)[] jobs) => string.Join('\n', jobs.Select(j => $"{j.Name}\t{j.Conclusion}"));

    static readonly (string, string)[] GreenGates = [("plan", "success"), ("quality-gate", "success"), ("app (win-x64)", "success"), ("app-gate", "success"), ("publish", "skipped")];

    // A red FAST push run is tested only when its red is the Arm64 waiver's alone and both its gates passed, read at its latest attempt.
    [Theory, Trait("Category", "Process")]
    [InlineData("app-installer (win-arm64)", "failure", true)]
    [InlineData("app (win-arm64)", "failure", true)]
    [InlineData("product (windows-11-arm)", "failure", true)]
    [InlineData("app-installer (win-arm64)", "timed_out", false)]
    [InlineData("app-installer (win-arm64)", "cancelled", false)]
    [InlineData("app-installer (win-x64)", "failure", false)]
    [InlineData("product (windows-latest, 7/9)", "failure", false)]
    [InlineData("app-pack (win-arm64)", "failure", false)]
    [InlineData("App-installer (win-arm64)", "failure", false)]
    [InlineData("app-installer (win-arm64)", "in_progress", false)]
    public void A_red_FAST_push_run_is_tested_only_when_its_red_is_the_Arm64_waivers_alone(string job, string conclusion, bool tested)
    {
        var jobs = JobLines([.. GreenGates, (job, conclusion)]);
        var result = RunCommitStep("workflow_run", Tip, FastRun(RunSha, conclusion: "failure"), jobs: jobs);

        Assert.Equal(0, result.Code);
        Assert.Contains("repos/danswett/agent-bridge/actions/runs/4242/attempts/1", result.Log, StringComparison.Ordinal);
        Assert.Contains("repos/danswett/agent-bridge/actions/runs/4242/attempts/1/jobs?per_page=100", result.Log, StringComparison.Ordinal);
        Assert.Equal(tested, result.Output.Contains($"tested={RunSha}", StringComparison.Ordinal));
        Assert.Equal(tested, result.Output.Contains("ci-run-number=9876", StringComparison.Ordinal));
        if (!tested) Assert.Contains("Not tested:", result.Output, StringComparison.Ordinal);
    }

    [Theory, Trait("Category", "Process")]
    [InlineData("quality-gate", "failure")]
    [InlineData("app-gate", "failure")]
    [InlineData("quality-gate", "skipped")]
    [InlineData("app-gate", "absent")]
    [InlineData("unreadable", "")]
    public void A_red_FAST_push_run_whose_gates_did_not_both_pass_or_whose_jobs_cannot_be_read_is_not_tested(string gate, string conclusion)
    {
        var jobs = GreenGates.Where(j => j.Item1 != gate || conclusion != "absent").Select(j => j.Item1 == gate ? (j.Item1, conclusion) : j)
            .Append(("app-installer (win-arm64)", "failure")).ToArray();
        var result = RunCommitStep("workflow_run", Tip, FastRun(RunSha, conclusion: "failure"), jobs: JobLines(jobs), jobsFail: gate == "unreadable");

        Assert.Equal(0, result.Code);
        Assert.DoesNotContain("tested=", result.Output, StringComparison.Ordinal);
        Assert.Contains("Not tested:", result.Output, StringComparison.Ordinal);
    }

    [Fact, Trait("Category", "Process")]
    public void A_green_FAST_push_run_reads_no_jobs_and_a_dispatch_still_needs_a_green_one()
    {
        var green = RunCommitStep("workflow_run", Tip, FastRun(RunSha), jobs: JobLines(("quality-gate", "failure")));
        var redByHand = RunCommitStep("workflow_dispatch", Tip, FastRun(Tip, conclusion: "failure"), jobs: JobLines(GreenGates));

        Assert.Contains($"tested={RunSha}", green.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("/jobs?", green.Log, StringComparison.Ordinal);
        Assert.NotEqual(0, redByHand.Code);
        Assert.DoesNotContain("tested=", redByHand.Output, StringComparison.Ordinal);
    }

    [Fact, Trait("Category", "Process")]
    public void Both_reads_bind_to_the_attempt_that_completed_so_a_flake_re_run_already_running_cannot_change_them()
    {
        var second = RunCommitStep("workflow_run", Tip, FastRun(RunSha, conclusion: "failure"), jobs: JobLines([.. GreenGates, ("app-installer (win-arm64)", "failure")]), attempt: "2");
        var none = RunCommitStep("workflow_run", Tip, FastRun(RunSha), attempt: "");

        Assert.Contains($"tested={RunSha}", second.Output, StringComparison.Ordinal);
        Assert.Contains("actions/runs/4242/attempts/2 ", second.Log, StringComparison.Ordinal);
        Assert.Contains("actions/runs/4242/attempts/2/jobs?per_page=100", second.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("filter=latest", second.Log, StringComparison.Ordinal);
        Assert.NotEqual(0, none.Code);
        Assert.DoesNotContain("tested=", none.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_trigger_waives_exactly_the_merge_rules_Arm64_jobs()
    {
        var step = ((YamlSequenceNode)((YamlMappingNode)Jobs("full.yml")["trigger"])["steps"]).Children.OfType<YamlMappingNode>()
            .Single(s => s.Children.ContainsKey("id") && Scalar(s, "id") == "commit");
        var waiver = ((YamlSequenceNode)((YamlMappingNode)Load("quality/merge-rule.yml")["arm64_waiver"])["jobs"]).Children.Select(j => j.ToString());

        Assert.Equal(waiver.Order(StringComparer.Ordinal), Scalar(step["env"], "WAIVED").Split(';').Order(StringComparer.Ordinal));
    }

    [Theory, Trait("Category", "Process")]
    [InlineData("cancelled")]
    [InlineData("skipped")]
    [InlineData("timed_out")]
    public void An_unsuccessful_upstream_FAST_run_reaches_the_FULL_gate_as_no_work_without_reading_evidence(string conclusion)
    {
        var jobs = Jobs("full.yml");
        var trigger = (YamlMappingNode)jobs["trigger"];
        var context = new Dictionary<string, string?>
        {
            ["github.event_name"] = "workflow_run",
            ["github.event.workflow_run.conclusion"] = conclusion,
            ["github.event.workflow_run.event"] = "push",
            ["github.event.workflow_run.head_branch"] = "main",
        };
        bool Value(string expression) => MergeRuleTests.IfExpression.Evaluate(Expression(expression), context);
        var commit = ((YamlSequenceNode)trigger["steps"]).Children.OfType<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "commit");
        var validation = !commit.Children.TryGetValue("if", out var guard) || Value(guard.ToString())
            ? RunCommitStep("workflow_run", Tip, ghFails: true) : (Code: 0, Output: "", Log: "");
        var ok = Value(Scalar(trigger["outputs"], "ok"));
        context["needs.trigger.outputs.ok"] = ok ? "true" : "false";
        var work = jobs.Children.Where(j => j.Key.ToString() is not ("trigger" or "full-gate")).ToList();
        Assert.All(work, j => Assert.False(Value(Scalar(j.Value, "if"))));
        var gate = RunFullGate(validation.Code == 0 ? "success" : "failure", ok,
            string.Join('\n', work.Select(j => $"{j.Key}: skipped")));

        Assert.Equal(0, validation.Code);
        Assert.Empty(validation.Log);
        Assert.DoesNotContain("tested=", validation.Output, StringComparison.Ordinal);
        Assert.Equal(0, gate.Code);
        Assert.Contains("nothing to test", gate.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("::error::", gate.Output, StringComparison.Ordinal);
    }

    [Theory, Trait("Category", "Process")]
    [InlineData("success", true, "", 0)]
    [InlineData("success", true, "pwa-ui: skipped", 1)]
    [InlineData("success", true, "spikes: failure", 1)]
    [InlineData("failure", false, "", 1)]
    public void The_FULL_gate_still_requires_a_successful_trigger_and_every_selected_job(
        string triggerResult, bool ok, string badJobs, int expectedCode)
    {
        var result = RunFullGate(triggerResult, ok, badJobs);

        Assert.Equal(expectedCode, result.Code);
        Assert.DoesNotContain("nothing to test", result.Summary, StringComparison.Ordinal);
    }

    static (int Code, string Output, string Summary) RunFullGate(string triggerResult, bool ok, string badJobs)
    {
        var step = Assert.Single(((YamlSequenceNode)((YamlMappingNode)Jobs("full.yml")["full-gate"])["steps"]).Children);
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"full-gate-{Guid.NewGuid():N}")).FullName;
        try
        {
            var summary = Path.Combine(directory, "summary");
            // Fake jq answers only the gate's three queries; no GitHub or external jq is needed.
            var script = """
                jq() {
                  cat > /dev/null
                  case "$*" in
                    '-r .trigger.result') printf '%s\n' "$TRIGGER_RESULT" ;;
                    '-r .trigger.outputs.ok') printf '%s\n' "$TRIGGER_OK" ;;
                    '-r to_entries[] | select(.key != "trigger" and .value.result != "success") | "\(.key): \(.value.result)"')
                      printf '%s\n' "$BAD_JOBS" ;;
                    *) echo "unexpected jq query: $*" >&2; return 1 ;;
                  esac
                }
                """ + "\n" + Scalar(step, "run");
            var bash = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe") : "/bin/bash";
            var start = new System.Diagnostics.ProcessStartInfo(bash, ["--noprofile", "--norc", "-e", "-o", "pipefail", "-c", script])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var (key, value) in new[] { ("NEEDS", "{}"), ("TRIGGER_RESULT", triggerResult), ("TRIGGER_OK", ok ? "true" : "false"),
                         ("BAD_JOBS", badJobs), ("GITHUB_STEP_SUMMARY", summary) })
                start.Environment[key] = value;
            using var process = System.Diagnostics.Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            return (process.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult(),
                File.Exists(summary) ? File.ReadAllText(summary) : "");
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory, Trait("Category", "Process")]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(9)]
    public void The_trigger_refuses_empty_FAST_columns_instead_of_collapsing_them_into_valid_evidence(int field)
    {
        var fields = FastRun(RunSha).Split('\t').ToList();
        fields.Insert(field, "");

        var result = RunCommitStep("workflow_run", Tip, string.Join('\t', fields));

        Assert.NotEqual(0, result.Code);
        Assert.DoesNotContain("tested=", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("ci-run-number=", result.Output, StringComparison.Ordinal);
    }

    /// <summary>
    /// CodeQL followed the by-hand sha INPUT through the trigger job into every checkout and, seeing cache restores and npm ci in the same privileged job, raised cache-poisoning
    /// alerts on #4254. A static analyser cannot see an on-main check, so no input names a commit at all: a run by hand tests the tip of the ref it was dispatched on, and a
    /// workflow_run's commit comes only from the API read of the CI run, for a push to main. Every checkout uses the trigger's output and nothing else.
    /// </summary>
    [Fact]
    public void A_run_by_hand_takes_no_input_and_no_checkout_derives_from_one()
    {
        var text = string.Join("\n", File.ReadAllLines(Path.Combine(Root, ".github", "workflows", "full.yml")).Where(l => !l.TrimStart().StartsWith('#')));
        var trigger = (YamlMappingNode)Jobs("full.yml")["trigger"];
        var step = ((YamlSequenceNode)trigger["steps"]).Children.OfType<YamlMappingNode>().Single(s => s.Children.ContainsKey("id") && Scalar(s, "id") == "commit");
        var on = (YamlMappingNode)Load(".github/workflows/full.yml")["on"];

        Assert.False(on["workflow_dispatch"] is YamlMappingNode m && m.Children.ContainsKey("inputs") && ((YamlMappingNode)m["inputs"]).Children.ContainsKey("sha"));
        Assert.DoesNotContain("inputs.sha", text, StringComparison.Ordinal);
        Assert.DoesNotContain("inputs.", Scalar(step, "run") + string.Join("", ((YamlMappingNode)step["env"]).Children.Select(c => c.Value.ToString())), StringComparison.Ordinal);
        Assert.Equal("${{ github.sha }}", Scalar(step["env"], "REF_SHA"));
        foreach (var job in ((YamlMappingNode)Load(".github/workflows/full.yml")["jobs"]).Children.Where(j => j.Key.ToString() != "trigger"))
            foreach (var checkout in ((YamlSequenceNode)((YamlMappingNode)job.Value)["steps"]).Children.OfType<YamlMappingNode>()
                         .Where(s => s.Children.ContainsKey("uses") && Scalar(s, "uses").StartsWith("actions/checkout@", StringComparison.Ordinal)))
                Assert.Equal("${{ needs.trigger.outputs.tested }}", Scalar(checkout["with"], "ref"));
    }

    /// <summary>
    /// The by-hand proof that pwa-ui's WebKit legs fall back to Canonical (quality/README.md section 4.7) needs ONE input: a boolean. It names no commit or ref, so nothing a person types can
    /// reach a checkout (the CodeQL alerts on #4254 followed a sha input). It is read in exactly two places, neither a checkout: the trigger's guard step (an env flag) and pwa-ui's action input.
    /// </summary>
    [Fact]
    public void A_run_by_hand_takes_no_commit_input_and_the_one_boolean_never_reaches_a_checkout()
    {
        var inputs = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)Load(".github/workflows/full.yml")["on"])["workflow_dispatch"])["inputs"];
        var jobs = (YamlMappingNode)Load(".github/workflows/full.yml")["jobs"];
        var text = string.Join("\n", File.ReadAllLines(Path.Combine(Root, ".github", "workflows", "full.yml")).Where(l => !l.TrimStart().StartsWith('#')));

        Assert.Equal(["force-apt-fallback"], inputs.Children.Keys.Select(k => k.ToString()));
        Assert.Equal(["boolean", "false"], [Scalar(inputs["force-apt-fallback"], "type"), Scalar(inputs["force-apt-fallback"], "default")]);
        Assert.DoesNotContain("inputs.sha", text, StringComparison.Ordinal);
        // every use of an input is that boolean
        Assert.All(System.Text.RegularExpressions.Regex.Matches(text, @"inputs\.[A-Za-z0-9_-]+").Select(m => m.Value), v => Assert.Equal("inputs.force-apt-fallback", v));
        foreach (var (name, job) in jobs.Children.Select(j => (j.Key.ToString(), (YamlMappingNode)j.Value)))
            foreach (var step in ((YamlSequenceNode)job["steps"]).Children.OfType<YamlMappingNode>())
            {
                var stepText = string.Concat(step.Children.Select(c => c.Value.ToString() + " "));
                if (step.Children.ContainsKey("uses") && Scalar(step, "uses").StartsWith("actions/checkout@", StringComparison.Ordinal))
                    Assert.DoesNotContain("inputs.", step["with"].ToString() + stepText, StringComparison.Ordinal);
                if (name == "trigger" && step.Children.ContainsKey("id") && Scalar(step, "id") == "commit")
                    Assert.DoesNotContain("inputs.", stepText, StringComparison.Ordinal);
            }
        // the only places it is read: an env flag of the trigger's guard step, and the restore action's input in pwa-ui
        var users = jobs.Children.SelectMany(j => ((YamlSequenceNode)((YamlMappingNode)j.Value)["steps"]).Children.OfType<YamlMappingNode>()
            .Where(s => s.ToString()!.Contains("inputs.force-apt-fallback", StringComparison.Ordinal)).Select(s => (Job: j.Key.ToString(), Step: s))).ToList();
        Assert.Equal(["pwa-ui", "trigger"], users.Select(u => u.Job).Order(StringComparer.Ordinal));
        Assert.Equal("${{ inputs.force-apt-fallback }}", Scalar(users.Single(u => u.Job == "trigger").Step["env"], "FORCE"));
        var ui = users.Single(u => u.Job == "pwa-ui").Step;
        Assert.Equal("./.github/actions/playwright-system-packages", Scalar(ui, "uses"));
        Assert.Equal("${{ github.event_name == 'workflow_dispatch' && inputs.force-apt-fallback }}", Scalar(ui["with"], "force-apt-fallback"));
    }

    // The guard step, run for real under bash with a stub gh: a run by hand without the flag is on main; with it, on a branch at a commit that is neither main's head nor an open pull request's.
    // With fastRun, the trigger's commit step runs after it, as in the job, and the stub answers its FAST lookup with that line (empty: no such run, as the API's jq select gives).
    static (int Code, string Output) RunGuard(string force, string refName, string sha, string mainHead, string openPrHeads = "", bool mainFails = false, bool pullsFail = false, string? fastRun = null)
    {
        var bash = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe") : "/bin/bash";
        var steps = ((YamlSequenceNode)((YamlMappingNode)Jobs("full.yml")["trigger"])["steps"]).Children.OfType<YamlMappingNode>().ToList();
        var guard = steps.Single(s => s.Children.ContainsKey("name") && Scalar(s, "name").StartsWith("A run by hand is", StringComparison.Ordinal));
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"guard-{Guid.NewGuid():N}")).FullName;
        // A failed request exits nonzero with no output, the way gh does, so a missing `|| fail` would let an empty answer through.
        var stub = "gh() { case \"$*\" in *git/ref/heads/main*) [ -z \"$MAIN_FAILS\" ] || return 1; echo \"$MAIN\";; *pulls*) [ -z \"$PULLS_FAIL\" ] || return 1; if [ -n \"$PR_HEADS\" ]; then printf '%s\\n' \"$PR_HEADS\"; fi;;"
            + " *ci.yml/runs*) if [ -n \"$FAST\" ]; then printf '%s\\n' \"$FAST\"; fi;; esac; }\n";
        var script = fastRun is null ? stub + Scalar(guard, "run")
            : stub + "(\n" + Scalar(guard, "run") + "\n) || exit $?\n(\n" + Scalar(steps.Single(s => s.Children.ContainsKey("id") && Scalar(s, "id") == "commit"), "run") + "\n)";
        var start = new System.Diagnostics.ProcessStartInfo(bash, ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (key, value) in new[] { ("FORCE", force), ("REF", refName), ("SHA", sha), ("REPO", "danswett/agent-bridge"), ("GH_TOKEN", "x"), ("MAIN", mainHead), ("PR_HEADS", openPrHeads),
                     ("MAIN_FAILS", mainFails ? "1" : ""), ("PULLS_FAIL", pullsFail ? "1" : ""), ("FAST", fastRun ?? ""), ("RUNNER_TEMP", dir),
                     ("EVENT", "workflow_dispatch"), ("REF_SHA", sha), ("GITHUB_OUTPUT", Path.Combine(dir, "out")), ("GITHUB_STEP_SUMMARY", Path.Combine(dir, "summary")) })
            start.Environment[key] = value;
        using var p = System.Diagnostics.Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        var outFile = Path.Combine(dir, "out");
        return (p.ExitCode, output + (File.Exists(outFile) ? File.ReadAllText(outFile) : ""));
    }

    [Theory, Trait("Category", "Process")]
    [InlineData("false", "refs/heads/main", "own", true)]                 // a normal run by hand: on main
    [InlineData("false", "refs/heads/topic", "own", false)]               // not for a branch without the flag
    [InlineData("", "refs/heads/topic", "own", false)]
    [InlineData("true", "refs/heads/main", "own", false)]                 // the proof never on main
    [InlineData("true", "refs/tags/v1", "own", false)]                    // nor on a tag
    [InlineData("true", "refs/heads/topic", "own", true)]                 // a branch at a commit that is neither main's head nor an open pull request's
    [InlineData("true", "refs/heads/topic", "main", false)]               // not at main's head
    [InlineData("true", "refs/heads/topic", "pr", false)]                 // an open pull request's head would stand in for its own run
    public void A_run_by_hand_is_on_main_or_a_fallback_proof_on_a_branch_off_mains_head_and_every_open_pull_requests(string force, string refName, string commit, bool accepted)
    {
        string own = new('c', 40), main = new('a', 40), pr = new('b', 40);
        var sha = commit switch { "main" => main, "pr" => pr, _ => own };

        var (code, output) = RunGuard(force, refName, sha, main, pr);

        Assert.True(accepted == (code == 0), output);
    }

    [Fact, Trait("Category", "Process")]
    public void The_guard_refuses_a_proof_when_it_cannot_read_main_or_the_open_pull_requests()
    {
        string sha = new('c', 40), main = new('a', 40);
        // a request that succeeds with malformed data
        Assert.NotEqual(0, RunGuard("true", "refs/heads/topic", sha, "").Code);
        Assert.NotEqual(0, RunGuard("true", "refs/heads/topic", sha, main, "not-a-sha").Code);
        // a request that fails, with no output: an empty list of open pull requests would otherwise admit any commit
        Assert.NotEqual(0, RunGuard("true", "refs/heads/topic", sha, main, mainFails: true).Code);
        Assert.NotEqual(0, RunGuard("true", "refs/heads/topic", sha, main, pullsFail: true).Code);
    }

    /// <summary>
    /// The proof's path through both trigger steps together (quality/README.md section 4.7): the guard keeps it off main's head and every open pull request's, and the commit step still
    /// tests only a commit with a successful FAST push run on main at that exact commit. So the proof runs on a throwaway branch at an older main commit that has one; a branch's own new
    /// commit passes the guard but never reaches pwa-ui.
    /// </summary>
    [Fact, Trait("Category", "Process")]
    public void A_fallback_proof_reaches_the_jobs_only_at_an_older_main_commit_with_a_successful_FAST_push_run()
    {
        string older = new('d', 40), main = new('a', 40), pr = new('b', 40), fresh = new('c', 40);

        var proof = RunGuard("true", "refs/heads/proof", older, main, pr, fastRun: FastRun(older));
        var freshGuardOnly = RunGuard("true", "refs/heads/proof", fresh, main, pr);
        var freshCommit = RunGuard("true", "refs/heads/proof", fresh, main, pr, fastRun: "");
        var atMainHead = RunGuard("true", "refs/heads/proof", main, main, pr, fastRun: FastRun(main));
        var atPrHead = RunGuard("true", "refs/heads/proof", pr, main, pr, fastRun: FastRun(pr));

        Assert.Equal(0, proof.Code);
        Assert.Contains($"tested={older}", proof.Output, StringComparison.Ordinal);
        Assert.Equal(0, freshGuardOnly.Code);
        Assert.All(new[] { freshCommit, atMainHead, atPrHead }, r => { Assert.NotEqual(0, r.Code); Assert.DoesNotContain("tested=", r.Output, StringComparison.Ordinal); });
    }

    [Theory, Trait("Category", "Process")]
    [InlineData("", true)]
    [InlineData("\n", false)]
    [InlineData("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\neeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", true)]
    [InlineData("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\ndddddddddddddddddddddddddddddddddddddddd", false)]
    public void A_fallback_proof_allows_no_open_pull_requests_but_refuses_malformed_or_matching_heads(string openPrHeads, bool accepted)
    {
        string older = new('d', 40), main = new('a', 40);
        var proof = RunGuard("true", "refs/heads/proof", older, main, openPrHeads, fastRun: FastRun(older));

        Assert.True(accepted == (proof.Code == 0), proof.Output);
        if (accepted) Assert.Contains($"tested={older}", proof.Output, StringComparison.Ordinal);
        else Assert.DoesNotContain("tested=", proof.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_trigger_takes_a_workflow_runs_commit_only_from_the_API_read_of_a_push_to_main_and_a_run_by_hand_the_tip_it_runs_on()
    {
        var push = RunCommitStep("workflow_run", Tip, FastRun(RunSha));
        var elsewhere = RunCommitStep("workflow_run", Tip, FastRun(RunSha, branch: "topic"));
        var pull = RunCommitStep("workflow_run", Tip, FastRun(RunSha, evt: "pull_request"));
        var garbage = RunCommitStep("workflow_run", Tip, FastRun("not-a-sha"));
        var unreadable = RunCommitStep("workflow_run", Tip, ghFails: true);
        var byHand = RunCommitStep("workflow_dispatch", Tip, FastRun(Tip));
        var badTip = RunCommitStep("workflow_dispatch", "main");

        Assert.Equal(0, push.Code);
        Assert.Contains($"tested={RunSha}", push.Output, StringComparison.Ordinal);
        Assert.All(new[] { elsewhere, pull, garbage, unreadable }, r => { Assert.NotEqual(0, r.Code); Assert.DoesNotContain("tested=", r.Output, StringComparison.Ordinal); });
        Assert.Equal(0, byHand.Code);
        Assert.Contains($"tested={Tip}", byHand.Output, StringComparison.Ordinal);
        Assert.Contains($"head_sha={Tip}&branch=main&event=push&status=success", byHand.Log, StringComparison.Ordinal);
        foreach (var result in new[] { push, byHand })
        {
            Assert.Contains("ci-run-id=4242", result.Output, StringComparison.Ordinal);
            Assert.Contains("ci-run-number=9876", result.Output, StringComparison.Ordinal);
        }
        Assert.NotEqual(0, badTip.Code);
    }

    [Theory]
    [InlineData(3, "0")]
    [InlineData(3, "other")]
    [InlineData(3, "4243")]
    [InlineData(4, "0")]
    [InlineData(4, "not-a-number")]
    [InlineData(5, "cancelled")]
    [InlineData(5, "skipped")]
    [InlineData(6, "in_progress")]
    [InlineData(7, ".github/workflows/full.yml")]
    [InlineData(8, "fork/agent-bridge")]
    public void The_trigger_refuses_FAST_metadata_that_cannot_bind_a_completed_successful_main_build(int field, string value)
    {
        var fields = FastRun(RunSha).Split('\t');
        fields[field] = value;
        var result = RunCommitStep("workflow_run", Tip, string.Join('\t', fields));

        Assert.NotEqual(0, result.Code);
        Assert.DoesNotContain("tested=", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("ci-run-number=", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dispatch_requires_successful_FAST_evidence_for_its_exact_commit_and_never_substitutes_a_branch_tip()
    {
        var missing = RunCommitStep("workflow_dispatch", Tip);
        var otherCommit = RunCommitStep("workflow_dispatch", Tip, FastRun(RunSha));
        var unreadable = RunCommitStep("workflow_dispatch", Tip, ghFails: true);

        foreach (var result in new[] { missing, otherCommit, unreadable })
        {
            Assert.NotEqual(0, result.Code);
            Assert.DoesNotContain("tested=", result.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("ci-run-number=", result.Output, StringComparison.Ordinal);
        }
    }
    /// <summary>
    /// full.yml runs from a workflow_run, in the default branch's context, and checks out a commit to test. A cache written there could be poisoned by that code
    /// (CodeQL's cache-poisoning alerts on #4254), and CodeQL cannot see through an input that gates a save. So FULL has no save at all: it uses only the system-packages
    /// action, which restores and never writes a cache, and never the separate save action, which only ci.yml calls (one per restore call, after it).
    /// </summary>
    [Fact]
    public void Full_yml_never_writes_a_cache_it_uses_only_the_restore_only_package_action_and_never_the_save_action()
    {
        var text = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "full.yml"));
        IEnumerable<YamlMappingNode> StepsOf(string file) => ((YamlMappingNode)Load($".github/workflows/{file}")["jobs"]).Children.Values
            .SelectMany(j => ((YamlSequenceNode)((YamlMappingNode)j)["steps"]).Children.OfType<YamlMappingNode>());
        bool Uses(YamlMappingNode s, string action) => s.Children.ContainsKey("uses") && Scalar(s, "uses") == action;
        const string Restore = "./.github/actions/playwright-system-packages", Save = "./.github/actions/playwright-system-packages-save";

        Assert.DoesNotContain("actions/cache/save", text, StringComparison.Ordinal);
        Assert.DoesNotContain("actions/cache@", text, StringComparison.Ordinal);
        Assert.DoesNotContain("playwright-system-packages-save", text, StringComparison.Ordinal);
        Assert.All(StepsOf("full.yml").Where(s => s.Children.ContainsKey("uses") && Scalar(s, "uses").StartsWith(Restore, StringComparison.Ordinal)), s => Assert.Equal(Restore, Scalar(s, "uses")));
        Assert.Contains(StepsOf("full.yml"), s => Uses(s, Restore));
        // The restore action holds no cache write and takes no save input; the save action holds only the save.
        var restoreText = File.ReadAllText(Path.Combine(Root, ".github", "actions", "playwright-system-packages", "action.yml"));
        Assert.DoesNotContain("actions/cache/save", restoreText, StringComparison.Ordinal);
        Assert.DoesNotContain("actions/cache@", restoreText, StringComparison.Ordinal);
        Assert.False(((YamlMappingNode)Load(".github/actions/playwright-system-packages/action.yml")["inputs"]).Children.ContainsKey("save"));
        var saveSteps = ((YamlSequenceNode)((YamlMappingNode)Load(".github/actions/playwright-system-packages-save/action.yml")["runs"])["steps"]).Children.OfType<YamlMappingNode>().ToList();
        Assert.Single(saveSteps);
        Assert.StartsWith("actions/cache/save@", Scalar(saveSteps[0], "uses"), StringComparison.Ordinal);
        // ci.yml saves once per restore call, right after it, even when a later step failed, and only when the archives are ready.
        var ci = StepsOf("ci.yml").ToList();
        var saves = ci.Where(s => Uses(s, Save)).ToList();
        Assert.Equal(ci.Count(s => Uses(s, Restore)), saves.Count);
        Assert.All(saves, s => Assert.Equal("always() && steps.system-packages.outputs.cache-ready == 'true'", Scalar(s, "if")));

        // P2: every local action full.yml reaches, through any depth of composites, writes no cache either, so a later `uses: ./.github/actions/install-trivy` is read too, not only
        // the one named above. An action this cannot read (no action.yml, no composite steps) fails: what it writes would be unknown.
        static bool WritesCache(YamlMappingNode s)
        {
            if (!s.Children.ContainsKey("uses")) return false;
            var uses = Scalar(s, "uses");
            return uses.StartsWith("actions/cache@", StringComparison.Ordinal) || uses.StartsWith("actions/cache/save@", StringComparison.Ordinal)
                || (uses.StartsWith("actions/setup-", StringComparison.Ordinal) && s.Children.TryGetValue("with", out var with) && with is YamlMappingNode m && m.Children.ContainsKey("cache"));
        }
        static bool IsLocal(YamlMappingNode s) => s.Children.ContainsKey("uses") && Scalar(s, "uses").StartsWith("./", StringComparison.Ordinal);
        Assert.All(StepsOf("full.yml"), s => Assert.False(WritesCache(s), "a full.yml step writes a cache"));
        var queue = new Queue<string>(StepsOf("full.yml").Where(IsLocal).Select(s => Scalar(s, "uses")));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var local = queue.Dequeue();
            if (!seen.Add(local)) continue;
            var file = Path.Combine(Root, local[2..].Replace('/', Path.DirectorySeparatorChar), "action.yml");
            Assert.True(File.Exists(file), $"{local} has no action.yml to read, so what it writes is unknown");
            var stream = new YamlStream();
            stream.Load(new StringReader(File.ReadAllText(file)));
            var runs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["runs"];
            Assert.True(runs.Children.ContainsKey("steps"), $"{local} is not a composite action this can read through");
            foreach (var step in ((YamlSequenceNode)runs["steps"]).Children.OfType<YamlMappingNode>())
            {
                Assert.False(WritesCache(step), $"{local} writes a cache, and full.yml reaches it");
                if (IsLocal(step)) queue.Enqueue(Scalar(step, "uses"));
            }
        }
        Assert.Contains("./.github/actions/playwright-system-packages", seen);
    }

    /// <summary>
    /// P3 (Q10): ci.yml's save step is gated on the restore action's cache-ready OUTPUT, and a real warm run only shows it skipped. So the chain that makes it true on a cold run is
    /// pinned: download.sh writes cache-ready=true to GITHUB_OUTPUT, the step that runs it has the id the action maps, the action's cache-ready output is that step's, and every
    /// ci.yml save step reads that output through the id of the restore step right before it.
    /// </summary>
    [Fact]
    public void The_save_step_reads_the_restore_actions_cache_ready_output_through_ids_that_exist()
    {
        var action = Load(".github/actions/playwright-system-packages/action.yml");
        var steps = ((YamlSequenceNode)((YamlMappingNode)action["runs"])["steps"]).Children.OfType<YamlMappingNode>().ToList();
        var download = File.ReadAllText(Path.Combine(Root, ".github", "actions", "playwright-system-packages", "download.sh"));

        Assert.Contains("cache-ready=true' >> \"$GITHUB_OUTPUT\"", download, StringComparison.Ordinal);
        Assert.Contains(steps, s => s.Children.ContainsKey("id") && Scalar(s, "id") == "packages" && Scalar(s, "run").Contains("download.sh", StringComparison.Ordinal));
        Assert.Equal("${{ steps.packages.outputs.cache-ready }}", Scalar(((YamlMappingNode)action["outputs"])["cache-ready"], "value"));
        Assert.Equal("${{ steps.debs.outputs.cache-primary-key }}", Scalar(((YamlMappingNode)action["outputs"])["cache-key"], "value"));
        var ci = ((YamlMappingNode)Load(".github/workflows/ci.yml")["jobs"]).Children.Values
            .Select(j => ((YamlSequenceNode)((YamlMappingNode)j)["steps"]).Children.OfType<YamlMappingNode>().ToList()).ToList();
        foreach (var job in ci)
            for (var i = 0; i < job.Count; i++)
                if (job[i].Children.ContainsKey("uses") && Scalar(job[i], "uses") == "./.github/actions/playwright-system-packages-save")
                {
                    var restore = job[i - 1];
                    Assert.Equal("./.github/actions/playwright-system-packages", Scalar(restore, "uses"));
                    Assert.Equal("system-packages", Scalar(restore, "id"));
                    Assert.Equal("${{ steps.system-packages.outputs.cache-key }}", Scalar(job[i]["with"], "key"));
                }
    }
}

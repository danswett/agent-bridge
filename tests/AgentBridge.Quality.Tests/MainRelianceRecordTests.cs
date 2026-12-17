using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// A main run records, in its plan job, the base it diffs from and the in-flight parent run it relied on (#2454, item A of the Linux proposal).
// The judges (merge rule, main_green, the train selector) read this record to count a run green only when what it relied on is green too.
// A run relies on its first parent only while that parent's run is still going and the published release is that parent; else "relied-parent=none".
[Trait("Category", "Process")]
public class MainRelianceRecordTests
{
    // The real whole-ring step, run in a small repository with a stubbed gh. Commits: c0, c1, c2, c3 = HEAD; releaseAt is tagged v0.1.1.
    // passed: the shas of main's passed CI runs, newest first (run ids 1000, 1001, ...). relied: for a passed run's sha, the plan-base record its
    // plan job annotated ("none" or a parent sha; absent = no record). broken: shas whose annotations cannot be read. created: when a passed sha's
    // run was created (absent = before main recorded plan-base). noPlan: shas whose run lists no plan job. passedUnreadable: the passed list fails.
    // coalesce: AB_CI_COALESCE. parentStarted: what the first parent's run's jobs read answers (its product shards out of the queue; "fail" fails it).
    static async Task<(string Stdout, string[] Commits, int ExitCode, string Stderr)> RunStep(string passedAt, Func<string[], string>? passed = null, string eventName = "push", bool failRevParse = false,
        Func<string[], Dictionary<string, string>>? relied = null, Func<string[], string>? broken = null, string parentRuns = "", int releaseAt = 2, bool parentUnreadable = false,
        Func<string[], Dictionary<string, string>>? created = null, Func<string[], string>? noPlan = null, bool passedUnreadable = false,
        string coalesce = "", string parentStarted = "")
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var folder = Fixture.ScratchFolder();
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
            var steps = (YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"])["plan"])["steps"];
            var whole = steps.Children.Cast<YamlMappingNode>().Single(step =>
                step.Children.TryGetValue(new YamlScalarNode("id"), out var id) && id.ToString() == "whole-ring");

            ChangedFiles.Git(folder, "init", "-q", "-b", "main");
            var commits = new List<string>();
            foreach (var name in new[] { "c0", "c1", "c2", "c3" })
            {
                File.WriteAllText(Path.Combine(folder, name + ".txt"), name);
                ChangedFiles.Git(folder, "add", "--", name + ".txt");
                ChangedFiles.Git(folder, "-c", "user.name=quality", "-c", "user.email=quality@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", name);
                commits.Add(ChangedFiles.Git(folder, "rev-parse", "HEAD").Trim());
                if (name == "c" + releaseAt) { ChangedFiles.Git(folder, "tag", "v0.1.1"); }
            }

            var start = new ProcessStartInfo("pwsh") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["CI_PLAN_TEST_WHOLE"] = whole["run"].ToString();
            start.Environment["CI_PLAN_TEST_PASSED"] = passed is null ? passedAt : passed([.. commits]);
            start.Environment["CI_PLAN_TEST_RELIED"] = relied is null ? "" : string.Join(",", relied([.. commits]).Select(r => $"{r.Key}={r.Value}"));
            start.Environment["CI_PLAN_TEST_BROKEN"] = broken is null ? "" : broken([.. commits]);
            start.Environment["CI_PLAN_TEST_CREATED"] = created is null ? "" : string.Join(",", created([.. commits]).Select(r => $"{r.Key}={r.Value}"));
            start.Environment["CI_PLAN_TEST_NOPLAN"] = noPlan is null ? "" : noPlan([.. commits]);
            start.Environment["CI_PLAN_TEST_PARENT"] = parentRuns;
            start.Environment["CI_PLAN_TEST_PARENT_FAILS"] = parentUnreadable ? "1" : "";
            start.Environment["CI_PLAN_TEST_PASSED_FAILS"] = passedUnreadable ? "1" : "";
            start.Environment["CI_PLAN_TEST_PARENT_STARTED"] = parentStarted;
            start.Environment["COALESCE"] = coalesce;
            start.Environment["EVENT"] = eventName;
            start.Environment["CI_PLAN_TEST_FAIL_REVPARSE"] = failRevParse ? "1" : "0";
            start.Environment["DRAFT"] = "false";
            start.Environment["REPO"] = "o/r";
            start.Environment["SHA"] = commits[3];
            start.Environment["GITHUB_OUTPUT"] = Path.Combine(folder, "outputs");
            start.Environment["GITHUB_STEP_SUMMARY"] = Path.Combine(folder, "summary");
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                         """
                         $ErrorActionPreference = 'Stop'
                         # The record's own rev-parse of the base fails (every other git call is the real git), as git diff of the same base already ran before it.
                         if ($env:CI_PLAN_TEST_FAIL_REVPARSE -eq '1') {
                             $global:realGit = (Get-Command git -CommandType Application | Select-Object -First 1).Source
                             function global:git {
                                 if ($args[0] -eq 'rev-parse' -and "$($args[1])" -notlike '*^{commit}') { $global:LASTEXITCODE = 1; return }
                                 & $global:realGit @args
                             }
                         }
                         $stubPassed = @($env:CI_PLAN_TEST_PASSED -split ',' | Where-Object { $_ })
                         $stubRelied = @{}
                         foreach ($pair in ($env:CI_PLAN_TEST_RELIED -split ',' | Where-Object { $_ })) { $k, $v = $pair -split '=', 2; $stubRelied[$k] = $v }
                         $stubCreated = @{}
                         foreach ($pair in ($env:CI_PLAN_TEST_CREATED -split ',' | Where-Object { $_ })) { $k, $v = $pair -split '=', 2; $stubCreated[$k] = $v }
                         function global:gh {
                             $global:LASTEXITCODE = 0
                             if ($args[1] -like '*head_sha=*') {
                                 if ($env:CI_PLAN_TEST_PARENT_FAILS) { $global:LASTEXITCODE = 1; return }
                                 $parentId = 5000
                                 foreach ($row in ($env:CI_PLAN_TEST_PARENT -split ',' | Where-Object { $_ })) {
                                     $status, $age = $row -split ':'
                                     "$status`t$([datetime]::UtcNow.AddMinutes(-[int]$age).ToString('yyyy-MM-ddTHH:mm:ssZ'))`t$parentId"
                                     $parentId++
                                 }
                             }
                             elseif ($args[1] -match '/actions/runs/(5\d{3})/jobs\?') {
                                 if ($env:CI_PLAN_TEST_PARENT_STARTED -eq 'fail') { $global:LASTEXITCODE = 1; return }
                                 if ($env:CI_PLAN_TEST_PARENT_STARTED) { $env:CI_PLAN_TEST_PARENT_STARTED -split "`n" }
                             }
                             elseif ($args[1] -like '*actions/workflows/*') {
                                 if ($env:CI_PLAN_TEST_PASSED_FAILS) { $global:LASTEXITCODE = 1; return }
                                 for ($i = 0; $i -lt $stubPassed.Count; $i++) {
                                     $at = if ($stubCreated.ContainsKey($stubPassed[$i])) { $stubCreated[$stubPassed[$i]] } else { '2026-11-01T00:00:00Z' }
                                     "$(1000 + $i)`t$($stubPassed[$i])`t$at"
                                 }
                             }
                             elseif ($args[1] -match '/actions/runs/(\d+)/jobs\?') {
                                 $id = $Matches[1]
                                 if ($env:CI_PLAN_TEST_NOPLAN -split ',' -notcontains $stubPassed[[int]$id - 1000]) { $id }
                             }
                             elseif ($args[1] -match '/check-runs/(\d+)/annotations\?') {
                                 $stubSha = $stubPassed[[int]$Matches[1] - 1000]
                                 if ($env:CI_PLAN_TEST_BROKEN -split ',' -contains $stubSha) { $global:LASTEXITCODE = 1; return }
                                 if ($stubRelied.ContainsKey($stubSha)) { "base=$('a' * 40) relied-parent=$($stubRelied[$stubSha])" }
                             }
                             elseif ($args[1] -like '*releases?*') { 'v0.1.1' }
                             else { throw "Unexpected offline gh call: $($args -join ' ')" }
                         }
                         & ([scriptblock]::Create($env:CI_PLAN_TEST_WHOLE))
                         if (Test-Path $env:GITHUB_STEP_SUMMARY) { Get-Content $env:GITHUB_STEP_SUMMARY }
                         """ })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var error = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (!failRevParse) { Assert.True(process.ExitCode == 0, (await error) + (await stdout)); }
            return (await stdout, [.. commits], process.ExitCode, await error);
        }
        finally
        {
            Fixture.Delete(folder);
        }
    }

    [Fact]
    public async Task A_main_push_records_the_base_it_diffs_from_and_that_it_relied_on_no_parent()
    {
        var (stdout, commits, _, _) = await RunStep("", shas => shas[1]);

        Assert.Contains($"::notice title=plan-base::base={commits[1]} relied-parent=none", stdout, StringComparison.Ordinal);
    }

    // Item A, planner side: a passed run is a base only if every in-flight parent it relied on, back to a run that relied on none, passed too
    // (it is among the passed runs). Otherwise the parent's change was never tested, so the next run's diff carries it forward.
    static readonly string Gone = new('f', 40);

    static async Task<string> BaseOf(Func<string[], string> passed, Func<string[], Dictionary<string, string>>? relied = null, Func<string[], string>? broken = null,
        string parentRuns = "", int releaseAt = 2, bool parentUnreadable = false, Func<string[], Dictionary<string, string>>? created = null, Func<string[], string>? noPlan = null)
    {
        var (stdout, commits, _, _) = await RunStep("", passed, relied: relied, broken: broken, parentRuns: parentRuns, releaseAt: releaseAt, parentUnreadable: parentUnreadable,
            created: created, noPlan: noPlan);
        var line = stdout.Split('\n').Single(l => l.Contains("::notice title=plan-base::", StringComparison.Ordinal));
        var found = commits.Select((sha, i) => (sha, i)).FirstOrDefault(c => line.Contains($"base={c.sha}", StringComparison.Ordinal));
        return found.sha is null ? line : $"c{found.i}";
    }

    [Fact]
    public async Task A_passed_run_that_relied_on_a_passed_parent_is_a_base()
        => Assert.Equal("c2", await BaseOf(c => $"{c[2]},{c[1]}", c => new() { [c[2]] = c[1], [c[1]] = "none" }));

    [Fact]
    public async Task A_passed_run_whose_parent_did_not_pass_is_not_a_base_the_next_older_one_is()
        => Assert.Equal("c1", await BaseOf(c => $"{c[2]},{c[1]}", c => new() { [c[2]] = Gone, [c[1]] = "none" }));

    [Fact]
    public async Task A_failure_further_back_the_chain_is_not_covered_either()
        => Assert.Equal("c0", await BaseOf(c => $"{c[2]},{c[1]},{c[0]}", c => new() { [c[2]] = c[1], [c[1]] = Gone, [c[0]] = "none" }));

    [Fact]
    public async Task A_reliance_loop_is_not_a_base()
        => Assert.Equal("c0", await BaseOf(c => $"{c[2]},{c[1]},{c[0]}", c => new() { [c[2]] = c[1], [c[1]] = c[2], [c[0]] = "none" }));

    [Fact]
    public async Task A_passed_run_whose_record_is_not_in_the_shape_is_not_a_base()
        => Assert.Equal("c1", await BaseOf(c => $"{c[2]},{c[1]}", c => new() { [c[2]] = "not-a-sha", [c[1]] = "none" }));

    // A missing record means "relied on nothing" only for a run from before main recorded one. From then on its annotation may not have landed,
    // and the run may have relied on a parent that never passed (#4615).
    [Theory]
    [InlineData("2026-11-24T18:34:47Z", "c1")]
    [InlineData("2026-11-24T18:34:48Z", "c0")]
    [InlineData("2026-12-01T00:00:00Z", "c0")]
    [InlineData("", "c0")]
    [InlineData("yesterday", "c0")]
    public async Task A_passed_run_with_no_plan_record_is_a_base_only_if_it_is_from_before_main_recorded_one(string at, string expected)
        => Assert.Equal(expected, await BaseOf(c => $"{c[1]},{c[0]}", c => new() { [c[0]] = "none" }, created: c => new() { [c[1]] = at }));

    [Theory]
    [InlineData("2026-11-24T18:34:47Z", "c1")]
    [InlineData("2026-11-24T18:34:48Z", "c0")]
    public async Task A_passed_run_with_no_plan_job_is_held_to_the_same_cutoff(string at, string expected)
        => Assert.Equal(expected, await BaseOf(c => $"{c[1]},{c[0]}", c => new() { [c[0]] = "none" }, created: c => new() { [c[1]] = at }, noPlan: c => c[1]));

    [Fact]
    public async Task A_relied_parent_that_lost_its_record_leaves_its_child_unproven()
        => Assert.Equal("c0", await BaseOf(c => $"{c[2]},{c[1]},{c[0]}", c => new() { [c[2]] = c[1], [c[0]] = "none" },
            created: c => new() { [c[1]] = "2026-11-25T00:00:00Z" }));

    [Fact]
    public void The_planner_and_the_merge_rule_stop_trusting_a_missing_record_from_the_same_moment()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var rule = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(root, "quality", "merge-rule.yml")), "reliance_record_from: \"([^\"]+)\"");

        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        Assert.True(rule.Success, "quality/merge-rule.yml names no main_green.reliance_record_from");
        Assert.Contains($"[datetimeoffset]'{rule.Groups[1].Value}'", workflow, StringComparison.Ordinal);
        // The stubbed gh ignores --jq, so the column the cutoff reads is asserted here.
        Assert.Contains("--jq '.workflow_runs[] | [.id, .head_sha, .created_at] | @tsv'", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_passed_run_whose_record_cannot_be_read_is_not_a_base_so_more_is_tested_not_less()
        => Assert.Equal("c1", await BaseOf(c => $"{c[2]},{c[1]}", c => new() { [c[1]] = "none" }, c => c[2]));
    // Item A, the shortcut: while the first parent's run is going and the release is that parent, this run tests only its own diff (base = the
    // parent) and records it as relied on. Anything else takes the base it would without the shortcut: a failed parent carries its change on.
    static async Task<(string Base, string Relied)> Shortcut(string parentRuns, int releaseAt = 2, bool parentUnreadable = false,
        Func<string[], string>? passed = null, string coalesce = "", string parentStarted = "")
    {
        var (stdout, commits, _, _) = await RunStep("", passed ?? (c => $"{c[1]},{c[0]}"), parentRuns: parentRuns, releaseAt: releaseAt, parentUnreadable: parentUnreadable,
            coalesce: coalesce, parentStarted: parentStarted);
        var line = stdout.Split('\n').Single(l => l.Contains("::notice title=plan-base::", StringComparison.Ordinal));
        var baseSha = commits.Select((sha, i) => (sha, i)).First(c => line.Contains($"base={c.sha}", StringComparison.Ordinal));
        var relied = line.Contains("relied-parent=none", StringComparison.Ordinal) ? "none"
            : commits.Select((sha, i) => (sha, i)).First(c => line.Contains($"relied-parent={c.sha}", StringComparison.Ordinal)).i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ($"c{baseSha.i}", relied);
    }

    [Theory]
    [InlineData("in_progress:10")]
    public async Task A_first_parent_still_running_is_relied_on_so_this_run_tests_only_its_own_diff(string parentRuns)
        => Assert.Equal(("c2", "2"), await Shortcut(parentRuns));

    [Theory]
    [InlineData("queued:3")]
    [InlineData("waiting:40")]
    [InlineData("pending:3")]
    [InlineData("requested:3")]
    [InlineData("in_progress:180")]
    [InlineData("completed:10")]
    [InlineData("completed:600")]
    [InlineData("")]
    public async Task A_first_parent_not_running_within_the_cap_is_not_relied_on_the_passed_base_stands(string parentRuns)
        => Assert.Equal(("c1", "none"), await Shortcut(parentRuns));

    [Fact]
    public async Task A_first_parent_that_is_running_again_after_an_earlier_run_is_relied_on()
        => Assert.Equal(("c2", "2"), await Shortcut("completed:90,in_progress:5"));

    // AB_CI_COALESCE (#7673): a later run may cancel a parent whose product shards are all still queued, so the parent is relied on only once one
    // has left the queue. No shard out, or a jobs read that fails or answers anything but a count, takes the passed base (which covers the
    // parent's change). Without the flag a running parent is relied on whatever its shards are doing.
    [Theory]
    [InlineData("true", "1", "c2", "2")]
    [InlineData("true", "3", "c2", "2")]
    [InlineData("true", "0", "c1", "none")]
    [InlineData("true", "", "c1", "none")]
    [InlineData("true", "fail", "c1", "none")]
    [InlineData("true", "1\n2", "c1", "none")]
    [InlineData("", "0", "c2", "2")]
    [InlineData("false", "fail", "c2", "2")]
    public async Task With_coalescing_a_running_parent_is_relied_on_only_once_one_of_its_product_shards_has_started(
        string coalesce, string started, string expectedBase, string expectedRelied)
        => Assert.Equal((expectedBase, expectedRelied), await Shortcut("in_progress:10", coalesce: coalesce, parentStarted: started));

    [Fact]
    public async Task With_coalescing_a_queued_parent_with_its_shards_started_is_still_not_relied_on()
        => Assert.Equal(("c1", "none"), await Shortcut("queued:3", coalesce: "true", parentStarted: "1"));

    [Fact]
    public async Task First_parent_runs_that_cannot_be_read_fall_back_to_the_passed_base()
        => Assert.Equal(("c1", "none"), await Shortcut("in_progress:10", parentUnreadable: true));

    [Theory]
    [InlineData(2, "relying on the running first parent, published v0.1.1")]
    [InlineData(0, "covering passed CI and published v0.1.1")]
    public async Task The_run_summary_says_what_the_base_rests_on(int releaseAt, string said)
        => Assert.Contains(said, (await RunStep("", c => $"{c[1]},{c[0]}", parentRuns: "in_progress:10", releaseAt: releaseAt)).Stdout, StringComparison.Ordinal);

    // Release debt is untouched: the parent replaces the base only when the published release is that parent. Otherwise the base is the one a run
    // without the shortcut takes (the older of the passed base and the release), so a change a release carries with no pass behind it stays in.
    [Fact]
    public async Task A_release_older_than_the_parent_keeps_the_release_base_and_the_run_relies_on_nothing()
        => Assert.Equal(("c0", "none"), await Shortcut("in_progress:10", releaseAt: 0));

    [Fact]
    public async Task A_release_between_the_passed_base_and_the_running_parent_keeps_the_passed_base()
        => Assert.Equal(("c0", "none"), await Shortcut("in_progress:10", releaseAt: 1, passed: c => c[0]));

    [Fact]
    public async Task A_release_after_the_running_parent_keeps_the_passed_base()
        => Assert.Equal(("c1", "none"), await Shortcut("in_progress:10", releaseAt: 3));

    // The parent replaces only a base that was proven: with the passed list unreadable, or nothing covered in it, the whole ring runs.
    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    public async Task With_no_proven_passed_base_a_running_parent_does_not_narrow_the_whole_ring(int releaseAt, bool unreadable)
    {
        var (stdout, commits, _, _) = await RunStep("", parentRuns: "in_progress:10", releaseAt: releaseAt, passedUnreadable: unreadable);

        Assert.Contains("the whole ring includes app packaging", stdout, StringComparison.Ordinal);
        Assert.Contains($"::notice title=plan-base::base={commits[2]} relied-parent=none", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_main_push_with_no_proven_base_records_the_first_parent_as_a_base_it_does_not_vouch_for()
    {
        // No passed run readable at all: the whole ring runs over HEAD^1; the record still says what the diff was taken from.
        var (stdout, commits, _, _) = await RunStep("");

        Assert.Contains($"::notice title=plan-base::base={commits[2]} relied-parent=none", stdout, StringComparison.Ordinal);
    }

    // The record is the push's alone: a pull request's run has no main base to record, and it must not print one.
    [Fact]
    public async Task A_pull_request_records_no_base()
    {
        var (stdout, _, _, _) = await RunStep("", eventName: "pull_request");

        Assert.DoesNotContain("plan-base", stdout, StringComparison.Ordinal);
    }

    // A base git cannot resolve must stop the step: a record with an empty base would look like a diff that was taken from somewhere.
    [Fact]
    public async Task A_base_that_cannot_be_resolved_fails_the_step_and_records_nothing()
    {
        var (stdout, _, exitCode, stderr) = await RunStep("", failRevParse: true);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("git rev-parse", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("plan-base", stdout, StringComparison.Ordinal);
    }
}

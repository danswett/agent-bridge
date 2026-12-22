using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>
/// auto-arm.yml (owner, Dec 11): arms, or merges a head already clean, only on a clean arm-check; with MERGE_STEP on it
/// is the merge step and never arms. Dormant until AUTO_ARM_ENABLED is true. It holds a write token only in the job that
/// acts, minted after main's build, for same-repository pull requests only, and never checks out or runs a pull request's code.
/// </summary>
public class AutoArmWorkflowTests
{
    static string Root => ChangedFiles.RepoRoot(AppContext.BaseDirectory);

    static string Raw => File.ReadAllText(Path.Combine(Root, ".github", "workflows", "auto-arm.yml"));

    static YamlMappingNode Load(string file)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(Root, ".github", "workflows", file))));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static YamlMappingNode Jobs => (YamlMappingNode)Load("auto-arm.yml")["jobs"];

    static string Scalar(YamlNode node, string key) => ((YamlScalarNode)((YamlMappingNode)node)[key]).Value!;

    static IEnumerable<(string Job, YamlMappingNode Step)> Steps(YamlMappingNode jobs) => jobs.Children
        .SelectMany(j => ((YamlSequenceNode)((YamlMappingNode)j.Value)["steps"]).Children.Cast<YamlMappingNode>().Select(s => (j.Key.ToString(), s)));

    static bool Uses(YamlMappingNode step, string action) => step.Children.ContainsKey("uses") && Scalar(step, "uses").StartsWith(action + "@", StringComparison.Ordinal);

    [Fact]
    public void Every_job_runs_only_when_AUTO_ARM_ENABLED_is_true()
    {
        Assert.NotEmpty(Jobs.Children);
        foreach (var job in Jobs.Children.Values)
        {
            var condition = Scalar(job, "if");
            // With every parenthesised group taken out, nothing may be or-ed beside the switch.
            var top = condition;
            while (Regex.IsMatch(top, @"\([^()]*\)")) top = Regex.Replace(top, @"\([^()]*\)", "_");
            Assert.StartsWith("vars.AUTO_ARM_ENABLED == 'true'", condition, StringComparison.Ordinal);
            Assert.DoesNotContain("||", top, StringComparison.Ordinal);
        }
    }

    // Engineering, Dec 17: this job may name the merge-step environment (the automation App's key) only because it never
    // checks out, fetches or runs a pull request's code. Its three actions are pinned, its one checkout is main's, no git or
    // gh command brings a pull request's tree in, and no expression is written into a script (pull-request data arrives as
    // environment text and through the API), so nothing a pull request controls runs beside the key.
    [Fact]
    public void Nothing_of_a_pull_requests_is_checked_out_fetched_or_written_into_a_script()
    {
        var steps = Steps(Jobs).Select(s => s.Step).ToList();

        Assert.All(steps.Where(s => s.Children.ContainsKey("uses")), s => Assert.Matches(@"\Aactions/(checkout|cache|setup-dotnet|create-github-app-token)@[0-9a-f]{40}\z", Scalar(s, "uses")));
        var checkout = (YamlMappingNode)Assert.Single(steps, s => Uses(s, "actions/checkout"))["with"];
        Assert.Equal(["persist-credentials", "ref"], checkout.Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
        Assert.Equal("${{ github.event.repository.default_branch }}", Scalar(checkout, "ref"));
        Assert.DoesNotMatch(@"github\.head_ref|pull_request\.head\.(sha|ref|label)|refs/pull|\bgh pr (checkout|diff)|\bgit (fetch|checkout|clone|pull|switch|worktree|apply)\b|\b(curl|wget)\b", Raw);
        var scripts = steps.Where(s => s.Children.ContainsKey("run")).Select(s => Scalar(s, "run")).ToList();
        Assert.Equal(3, scripts.Count);
        Assert.All(scripts, script => Assert.DoesNotContain("${{", script, StringComparison.Ordinal));
        Assert.All(steps, s => Assert.False(s.Children.ContainsKey("working-directory") || s.Children.ContainsKey("shell")));
    }

    [Fact]
    public void It_checks_out_main_only_and_never_a_pull_requests_ref()
    {
        var checkouts = Steps(Jobs).Where(s => Uses(s.Step, "actions/checkout")).ToList();

        Assert.NotEmpty(checkouts);
        Assert.All(checkouts, c => Assert.Equal("${{ github.event.repository.default_branch }}", Scalar(c.Step["with"], "ref")));
        Assert.All(checkouts, c => Assert.Equal("false", Scalar(c.Step["with"], "persist-credentials")));
        Assert.DoesNotMatch(@"head\.(sha|ref)|head_sha|head_branch|merge_commit_sha|refs/pull", Raw);
    }

    [Fact]
    public void Top_level_permissions_are_empty_and_the_token_is_the_apps_with_contents_and_pull_requests_write_in_the_arm_job_only()
    {
        Assert.Empty(((YamlMappingNode)Load("auto-arm.yml")["permissions"]).Children);
        var mint = Assert.Single(Steps(Jobs), s => Uses(s.Step, "actions/create-github-app-token"));
        Assert.Equal("arm", mint.Job);
        var with = (YamlMappingNode)mint.Step["with"];
        Assert.Equal(["app-id", "permission-contents", "permission-pull-requests", "private-key"], with.Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
        Assert.Equal("6005029", Scalar(with, "app-id"));
        Assert.Equal("write", Scalar(with, "permission-contents"));
        Assert.Equal("write", Scalar(with, "permission-pull-requests"));
        // The job's own GITHUB_TOKEN only reads main; the token reaches gh as GH_TOKEN and nowhere else.
        Assert.Equal(["contents: read"], ((YamlMappingNode)Jobs["arm"]["permissions"]).Children.Select(p => $"{p.Key}: {p.Value}"));
        Assert.Single(Regex.Matches(Raw, @"steps\.app\.outputs\.token"));
        Assert.Contains("GH_TOKEN: ${{ steps.app.outputs.token }}", Raw, StringComparison.Ordinal);
    }

    [Fact]
    public void The_app_token_action_is_pinned_as_ci_yml_pins_it()
    {
        var pin = Assert.Single(Steps((YamlMappingNode)Load("ci.yml")["jobs"]).Where(s => Uses(s.Step, "actions/create-github-app-token"))
            .Select(s => Scalar(s.Step, "uses")).Distinct());

        Assert.Equal(pin, Scalar(Assert.Single(Steps(Jobs), s => Uses(s.Step, "actions/create-github-app-token")).Step, "uses"));
    }

    [Fact]
    public void A_forks_pull_request_is_refused_before_any_step_and_the_token_is_minted_after_the_build()
    {
        var job = Jobs["arm"];
        Assert.Contains("(github.event_name != 'pull_request_target' || github.event.pull_request.head.repo.full_name == github.repository)",
            Scalar(job, "if"), StringComparison.Ordinal);
        Assert.False(((YamlMappingNode)job).Children.ContainsKey("needs"));
        var steps = Steps(Jobs).Select(s => s.Step).ToList();
        var build = steps.FindIndex(s => s.Children.ContainsKey("run") && Scalar(s, "run").Contains("dotnet publish", StringComparison.Ordinal));
        Assert.All(steps.Where(s => s.Children.ContainsKey("run")), s => Assert.StartsWith("set -euo pipefail\n", Scalar(s, "run").ReplaceLineEndings("\n"), StringComparison.Ordinal));
        Assert.InRange(build, 0, steps.FindIndex(s => Uses(s, "actions/create-github-app-token")) - 1);
        // A sweep lists same-repository pull requests only; arm-check refuses a fork as well.
        Assert.Contains("select(.isCrossRepository | not)", Raw, StringComparison.Ordinal);
    }

    [Fact]
    public void It_merges_or_arms_only_with_the_exact_head_and_disarms()
    {
        Assert.Contains("enablePullRequestAutoMerge(input: {pullRequestId: $id, mergeMethod: SQUASH, expectedHeadOid: $head})", Raw, StringComparison.Ordinal);
        Assert.Contains("disablePullRequestAutoMerge(input: {pullRequestId: $id})", Raw, StringComparison.Ordinal);
        Assert.Contains("s/^arm: yes head=\\([0-9a-f]\\{40\\}\\)$/\\1/p", Raw, StringComparison.Ordinal);
        Assert.Equal("mergePullRequest(input: {pullRequestId: $id, mergeMethod: SQUASH, expectedHeadOid: $head})",
            Assert.Single(Regex.Matches(Raw, @"mergePullRequest\([^)]*\)")).Value);
        // No REST merge endpoint; the rules file the step reads its status poster from (quality/merge-rule.yml) is not one.
        Assert.DoesNotMatch(@"gh pr merge|/merge(?![\w-])|pulls/[^ ]*/merge", Raw);
        var arm = Assert.Single(Jobs.Children.Values.Cast<YamlMappingNode>());
        Assert.Equal("false", Scalar(arm["concurrency"], "cancel-in-progress"));
        Assert.Contains("github.event.pull_request.number", Scalar(arm["concurrency"], "group"), StringComparison.Ordinal);
    }

    [Fact]
    public void It_judges_every_change_that_can_arm_or_disarm_and_sweeps_after_the_merge_rule()
    {
        var on = (YamlMappingNode)Load("auto-arm.yml")["on"];
        Assert.Equal(["converted_to_draft", "labeled", "opened", "ready_for_review", "reopened", "synchronize", "unlabeled"],
            ((YamlSequenceNode)on["pull_request_target"]["types"]).Children.Select(t => t.ToString()).Order(StringComparer.Ordinal));
        Assert.Equal(["Merge rule"], ((YamlSequenceNode)on["workflow_run"]["workflows"]).Children.Select(t => t.ToString()));
        Assert.Equal(["pull_request_target", "schedule", "workflow_dispatch", "workflow_run"], on.Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
        // Auto arm waits on merge-rule, so merge-rule leaves out its runs from main's copy, by file.
        Assert.Contains(".github/workflows/auto-arm.yml", MergeRuleConfig.Load(Path.Combine(Root, "quality", "merge-rule.yml")).IgnoreWorkflowPaths);
        Assert.Equal("Auto arm", Scalar(Load("auto-arm.yml"), "name"));
    }

    // CI congestion (Dec 18): only an armed pull request's own event starts a job (to disarm it; an unarmed one arms on the
    // sweep after its Merge rule run), and only a Merge rule run that passed or failed, so may have posted a verdict, sweeps.
    [Theory]
    [InlineData("pull_request_target", "{}", "", true)]
    [InlineData("pull_request_target", null, "", false)]
    [InlineData("workflow_run", null, "success", true)]
    [InlineData("workflow_run", null, "failure", true)]
    [InlineData("workflow_run", null, "skipped", false)]
    [InlineData("workflow_run", null, "cancelled", false)]
    [InlineData("schedule", null, "", true)]
    [InlineData("workflow_dispatch", null, "", true)]
    public void Only_an_armed_pull_requests_event_or_a_merge_rule_run_that_judged_starts_a_job(string name, string? autoMerge, string conclusion, bool runs)
    {
        var context = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["vars.AUTO_ARM_ENABLED"] = "true", ["github.event_name"] = name,
            ["github.event.pull_request.auto_merge"] = autoMerge, ["github.event.workflow_run.conclusion"] = conclusion,
            ["github.event.pull_request.head.repo.full_name"] = "danswett/agent-bridge", ["github.repository"] = "danswett/agent-bridge" };

        Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(Scalar(Jobs["arm"], "if"), context));
    }

    // Main's built evaluator, as merge-rule.yml caches it (same key, path and build), so a hit builds nothing.
    [Fact]
    public void It_restores_merge_rules_built_evaluator_and_builds_only_on_a_miss()
    {
        var steps = ((YamlSequenceNode)Jobs["arm"]["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var cache = Assert.Single(steps, s => Uses(s, "actions/cache"));
        var key = Assert.Single(File.ReadLines(Path.Combine(Root, ".github", "workflows", "merge-rule.yml")).Select(l => l.Trim())
            .Where(l => l.StartsWith("key: merge-rule-evaluator-", StringComparison.Ordinal)).Distinct());
        Assert.Equal(key, "key: " + Scalar(cache["with"], "key"));
        Assert.Equal("${{ runner.temp }}/merge-rule-evaluator", Scalar(cache["with"], "path"));
        Assert.All(steps.Skip(steps.IndexOf(cache) + 1).TakeWhile(s => !Uses(s, "actions/create-github-app-token")),
            s => Assert.Equal("steps.evaluator.outputs.cache-hit != 'true'", Scalar(s, "if")));
        Assert.Contains("-o \"$RUNNER_TEMP/merge-rule-evaluator\"", Raw, StringComparison.Ordinal);
        Assert.Contains("\"$RUNNER_TEMP/merge-rule-evaluator/agent-bridge-quality\" arm-check", Raw, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet build", Raw, StringComparison.Ordinal);
    }

    // The snapshot query must ask for every field arm-check's clear fixture carries, or a clean pull
    // request could never arm; and for the node id and auto-merge state the workflow acts on.
    [Fact]
    public void The_snapshot_query_asks_for_every_field_arm_check_reads()
    {
        Assert.Contains("query=@quality/auto-arm-snapshot.graphql", Raw, StringComparison.Ordinal);
        var query = File.ReadAllText(Path.Combine(Root, "quality", "auto-arm-snapshot.graphql"));
        var words = Regex.Matches(Regex.Replace(query, "(?m)#.*$", ""), @"\b[A-Za-z_]\w*\b").Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "tests", "AgentBridge.Quality.Tests", "Fixtures", "arm-check-clear.json")));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
                foreach (var p in e.EnumerateObject()) { keys.Add(p.Name); Walk(p.Value); }
            else if (e.ValueKind == JsonValueKind.Array)
                foreach (var item in e.EnumerateArray()) Walk(item);
        }
        Walk(fixture.RootElement);

        var missing = keys.Append("id").Append("autoMergeRequest").Append("history").Append("reviews").Where(k => !words.Contains(k)).ToList();
        Assert.True(missing.Count == 0, "the query lacks: " + string.Join(", ", missing));
        Assert.Matches(@"history: commits\(first: 100\) \{ totalCount", query);
    }

    const string Oid = "1234567890abcdef1234567890abcdef12345678";
    const string CleanRefusal = "GraphQL: Pull request Pull request is in clean status (enablePullRequestAutoMerge)";
    const string StackedRefusal = "gh: Auto-merge is not supported for stacked pull requests.";
    const string UnstableRefusal = "gh: Pull request Pull request is in unstable status";

    [Theory]
    [InlineData("false", "CLEAN", true, "", "", "merge", true, "#7 merged at " + Oid)]
    [InlineData("false", "BLOCKED", true, "", "", "enable", true, "#7 armed at " + Oid)]
    [InlineData("false", "UNKNOWN", true, CleanRefusal, "", "enable merge", true, "#7 merged at " + Oid)]
    [InlineData("false", "UNSTABLE", true, "", "", "merge", true, "#7 merged at " + Oid)]
    [InlineData("false", "UNKNOWN", true, UnstableRefusal, "", "enable merge", true, "#7 merged at " + Oid)]
    [InlineData("true", "UNSTABLE", false, "", "", "disable", true, "disarmed at " + Oid)]
    [InlineData("false", "BLOCKED", true, "GraphQL: Resource not accessible by integration", "", "enable", false, "could not be armed")]
    [InlineData("false", "BLOCKED", true, StackedRefusal, "", "enable", true, "#7 not armed at " + Oid + ": GitHub does not auto-merge a stacked pull request")]
    [InlineData("true", "BLOCKED", true, "", "", "", true, "")]
    [InlineData("false", "CLEAN", true, "", "GraphQL: Head branch was modified", "merge", true, "::warning::#7 not merged at " + Oid)]
    [InlineData("true", "CLEAN", false, "", "", "disable", true, "disarmed at " + Oid)]
    [InlineData("false", "CLEAN", false, "", "", "", true, "")]
    public void It_merges_a_clean_head_arms_any_other_and_never_merges_without_arm_checks_yes(
        string armed, string state, bool yes, string enableError, string mergeError, string calls, bool succeeds, string logged)
    {
        var step = Steps(Jobs).Single(s => s.Step.Children.ContainsKey("name") && Scalar(s.Step, "name").StartsWith("Merge, arm or disarm", StringComparison.Ordinal)).Step;
        var script = Scalar(step, "run").ReplaceLineEndings("\n");
        const string Stub = """
            exec 3>&1
            gh() {
              local m e=""
              case "$*" in *'mergePullRequest('*) m=merge e=$MERGE_ERR ;; *enablePullRequestAutoMerge*) m=enable e=$ENABLE_ERR ;; *) m=disable ;; esac
              echo "CALL $m $(tr '\n' ' ' <<< "$*")" >&3
              [ -z "$e" ] || { echo "$e" >&2; return 1; }
            }

            """;
        var start = Bash();
        var input = ((Stub + script[..script.IndexOf("arm_one() {", StringComparison.Ordinal)]
            + $"act 7 PR_x {armed} {state} {(yes ? 0 : 1)} \"$VERDICT\" {Oid}").ReplaceLineEndings("\n"));
        foreach (var (key, value) in new Dictionary<string, string> { ["GITHUB_REPOSITORY"] = "danswett/agent-bridge", ["ENABLE_ERR"] = enableError,
            ["MERGE_ERR"] = mergeError, ["VERDICT"] = yes ? $"arm: yes head={Oid}" : "arm: no reason=hold label 'hold'" })
            start.Environment[key] = value;
        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        var made = output.Split('\n').Where(l => l.StartsWith("CALL ", StringComparison.Ordinal)).ToList();
        Assert.Equal(calls, string.Join(" ", made.Select(l => l.Split(' ')[1])));
        Assert.All(made.Where(l => l.Split(' ')[1] is "merge" or "enable"), l => Assert.Contains($"-f head={Oid} ", l, StringComparison.Ordinal));
        Assert.All(made.Where(l => l.Split(' ')[1] == "merge"), l => Assert.Contains("mergePullRequest(input: {pullRequestId: $id, mergeMethod: SQUASH, expectedHeadOid: $head})", l, StringComparison.Ordinal));
        Assert.Equal(succeeds, process.ExitCode == 0);
        Assert.Contains(logged, output, StringComparison.Ordinal);
    }

    const string Main = "abcdefabcdefabcdefabcdefabcdefabcdefabcd";
    const string Generation = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    // Who posted main's checkpoint, as the final read returns it: the rules' status_poster (pinned to the file below).
    const string Poster = "agent-bridge-merge-rule";
    const string Judged = Main + " SUCCESS " + Generation + " " + Poster;

    // Barrier slice 4 (Engineering, Dec 14): with MERGE_STEP on, GitHub's auto-merge never merges (it would on a success main
    // has since left): any armed pull request is disarmed, and this step merges, pinned to the head, only on arm-check's yes
    // (a success tagged with main's current generation), all requirements met, and main still the commit the snapshot judged.
    [Theory]
    [InlineData("false", "CLEAN", true, Judged, "", "ref merge", true, "#7 merged at " + Oid + " on main " + Main)]
    [InlineData("false", "UNSTABLE", true, Judged, "", "ref merge", true, "#7 merged at " + Oid)]
    [InlineData("false", "CLEAN", true, Main + " PENDING " + Generation + " " + Poster, "", "ref merge", true, "#7 merged at " + Oid)]
    [InlineData("true", "CLEAN", true, Judged, "", "disable ref merge", true, "#7 disarmed at " + Oid + ": the merge step merges")]
    [InlineData("false", "CLEAN", true, "fedcbafedcbafedcbafedcbafedcbafedcbafedc SUCCESS " + Generation + " " + Poster, "", "ref", true, "main or its generation moved")]
    // The same commit, judged again on newer CI evidence: a new generation, so the old success no longer merges.
    [InlineData("false", "CLEAN", true, Main + " SUCCESS fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210 " + Poster, "", "ref", true, "main or its generation moved")]
    [InlineData("false", "CLEAN", true, Main + " FAILURE " + Generation + " " + Poster, "", "ref", true, "main or its generation moved")]
    // Review, Dec 17. Arm-check said yes on the poster's generation; the evaluator then recorded a newer one on main, and
    // another status writer posted the old one back under the same context. Its checkpoint is not the poster's: no merge.
    [InlineData("false", "CLEAN", true, Main + " PENDING " + Generation + " some-other-app", "", "ref", true, "main's checkpoint was not posted by " + Poster)]
    [InlineData("false", "CLEAN", true, Main + " SUCCESS " + Generation + " github-actions", "", "ref", true, "main's checkpoint was not posted by " + Poster)]
    [InlineData("false", "CLEAN", true, Main + " SUCCESS " + Generation + " ", "", "ref", true, "main's checkpoint was not posted by " + Poster)]
    [InlineData("false", "CLEAN", true, Main + " SUCCESS " + Generation, "", "ref", true, "main or its generation moved")]
    [InlineData("false", "CLEAN", true, Main + " SUCCESS " + Generation + " " + Poster + "x", "", "ref", true, "main's checkpoint was not posted by " + Poster)]
    [InlineData("false", "BLOCKED", true, Judged, "", "", true, "#7 waiting at " + Oid + ": BLOCKED")]
    [InlineData("true", "BLOCKED", true, Judged, "", "disable", true, "disarmed")]
    [InlineData("false", "CLEAN", false, Judged, "", "", true, "")]
    [InlineData("true", "CLEAN", false, Judged, "", "disable", true, "disarmed")]
    [InlineData("false", "CLEAN", true, "unreadable", "", "ref", false, "main unreadable")]
    [InlineData("false", "CLEAN", true, Judged, "none", "", false, "the snapshot names no main commit or generation")]
    public void With_the_merge_step_on_it_merges_itself_only_on_mains_judged_commit_and_never_arms(
        string armed, string state, bool yes, string mainNow, string snapshotMain, string calls, bool succeeds, string logged)
    {
        var step = Steps(Jobs).Single(s => s.Step.Children.ContainsKey("name") && Scalar(s.Step, "name").StartsWith("Merge, arm or disarm", StringComparison.Ordinal)).Step;
        Assert.Equal("${{ vars.MERGE_STEP == 'on' && 'on' || 'off' }}", Scalar((YamlMappingNode)step.Children[new YamlScalarNode("env")], "MERGE_STEP"));
        var script = Scalar(step, "run").ReplaceLineEndings("\n");
        const string Stub = """
            exec 3>&1
            gh() {
              local m e=""
              case "$*" in *'mergePullRequest('*) m=merge ;; *enablePullRequestAutoMerge*) m=enable ;; *refs/heads/main*) m=ref ;; *) m=disable ;; esac
              echo "CALL $m $(tr '\n' ' ' <<< "$*")" >&3
              if [ "$m" = ref ]; then [ "$MAIN_NOW" = unreadable ] && return 1; echo "$MAIN_NOW"; fi
              return 0
            }

            """;
        var start = Bash();
        var input = ((Stub + script[..script.IndexOf("arm_one() {", StringComparison.Ordinal)]
            + $"owner=danswett name=agent-bridge; act 7 PR_x {armed} {state} {(yes ? 0 : 1)} \"$VERDICT\" {Oid} \"$SNAPSHOT_MAIN\" \"$SNAPSHOT_GENERATION\"").ReplaceLineEndings("\n"));
        foreach (var (key, value) in new Dictionary<string, string> { ["GITHUB_REPOSITORY"] = "danswett/agent-bridge", ["MERGE_STEP"] = "on",
            ["GITHUB_STEP_SUMMARY"] = "", ["MAIN_NOW"] = mainNow, ["SNAPSHOT_MAIN"] = snapshotMain == "none" ? "" : snapshotMain.Length > 0 ? snapshotMain : Main,
            ["SNAPSHOT_GENERATION"] = snapshotMain == "none" ? "" : Generation,
            ["VERDICT"] = yes ? $"arm: yes head={Oid}" : "arm: no reason=merge-rule success on x was judged against generation a, not main's current b" })
            start.Environment[key] = value;
        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        var made = output.Split('\n').Where(l => l.StartsWith("CALL ", StringComparison.Ordinal)).ToList();
        Assert.Equal(calls, string.Join(" ", made.Select(l => l.Split(' ')[1])));
        Assert.DoesNotContain(made, l => l.Split(' ')[1] == "enable");
        Assert.All(made.Where(l => l.Split(' ')[1] == "merge"), l => Assert.Contains($"-f head={Oid} ", l, StringComparison.Ordinal));
        Assert.Equal(succeeds, process.ExitCode == 0);
        Assert.Contains(logged, output, StringComparison.Ordinal);
    }

    const string Moved = "fedcbafedcbafedcbafedcbafedcbafedcbafedc";

    // The final read asks for the checkpoint's creator and the script compares it with the one name main's rules give
    // arm-check, read from the same file by the step itself; a second name written into the workflow could drift from it.
    [Fact]
    public void The_final_read_names_the_checkpoints_poster_and_the_step_takes_that_name_from_mains_rules()
    {
        Assert.Equal(Poster, MergeRuleConfig.Load(Path.Combine(Root, "quality", "merge-rule.yml")).StatusPoster);
        Assert.DoesNotContain(Poster, Raw, StringComparison.Ordinal);
        Assert.Contains("""context(name: "merge-rule-generation") { state description creator { login } }""", Raw, StringComparison.Ordinal);
        Assert.Contains("""(.status.context.description // ""), (.status.context.creator.login // "")] | join(" ")""", Raw, StringComparison.Ordinal);
    }

    [Fact]
    public void With_the_merge_step_on_a_checkpoint_from_another_writer_is_named_in_the_summary_and_never_merged()
    {
        var (calls, succeeded, output) = Act("on", "false", "CLEAN", $"arm: yes head={Oid}", mainNow: Main + " PENDING " + Generation + " some-other-app");

        Assert.Equal(("ref", true), (calls, succeeded));
        Assert.Contains($"::warning::#7 not merged at {Oid}: main's checkpoint was not posted by {Poster}", output, StringComparison.Ordinal);
        Assert.Contains($"SUMMARY - #7 is green by the merge rule but was not merged at {Oid}: main's merge-rule-generation checkpoint was not posted by {Poster}\n", output, StringComparison.Ordinal);
    }

    // Bash reading the script on standard input: Git for Windows' bash.exe launcher cuts a -c script at about 8,000 characters.
    static System.Diagnostics.ProcessStartInfo Bash() => new(OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe") : "bash", "-s")
        { RedirectStandardOutput = true, RedirectStandardInput = true, WorkingDirectory = Root };

    // act() once, as arm_one calls it (the snapshot's main and generation included), against a gh that records each call
    // and fails the kinds named in failing. A null mergeStep leaves it unset. Its own job summary's lines follow the log, marked SUMMARY.
    static (string Calls, bool Succeeded, string Output) Act(string? mergeStep, string armed, string state, string verdict,
        string mainNow = Judged, string failing = "", string error = "GraphQL: refused", string snapshotOid = Oid, string queue = "", string? command = null, string topState = "")
    {
        var step = Steps(Jobs).Single(s => s.Step.Children.ContainsKey("name") && Scalar(s.Step, "name").StartsWith("Merge, arm or disarm", StringComparison.Ordinal)).Step;
        var script = Scalar(step, "run").ReplaceLineEndings("\n");
        const string Stub = """
            exec 3>&1
            gh() {
              local m
              case "$*" in *'mergeQueueEntry { id }'*) m=top ;; *'mergePullRequest('*) m=merge ;; *enqueuePullRequest*) m=enqueue ;; *dequeuePullRequest*) m=dequeue ;; *enablePullRequestAutoMerge*) m=enable ;; *refs/heads/main*) m=ref ;; *) m=disable ;; esac
              echo "CALL $m $(tr '\n' ' ' <<< "$*")" >&3
              case " $ACT_FAILING " in *" $m "*) echo "$ACT_ERROR" >&2; return 1 ;; esac
              [ "$m" != ref ] || echo "$MAIN_NOW"
              [ "$m" != top ] || echo "$TOP_STATE"
            }

            """;
        var start = Bash();
        var input = ((Stub + script[..script.IndexOf("arm_one() {", StringComparison.Ordinal)]
            + "owner=danswett name=agent-bridge; " + (command ?? $"act 7 PR_x {armed} {state} {(verdict.StartsWith("arm: yes", StringComparison.Ordinal) ? 0 : 1)} \"$VERDICT\" {snapshotOid} {Main} {Generation} {queue}")).ReplaceLineEndings("\n"));
        var summary = Path.GetTempFileName();
        foreach (var (key, value) in new Dictionary<string, string> { ["GITHUB_REPOSITORY"] = "danswett/agent-bridge", ["MAIN_NOW"] = mainNow,
            ["ACT_FAILING"] = failing, ["ACT_ERROR"] = error, ["TOP_STATE"] = topState, ["VERDICT"] = verdict, ["GITHUB_STEP_SUMMARY"] = summary.Replace('\\', '/') })
            start.Environment[key] = value;
        start.Environment.Remove("MERGE_STEP");
        if (mergeStep is not null) start.Environment["MERGE_STEP"] = mergeStep;
        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        output += string.Concat(File.ReadAllLines(summary).Select(l => $"SUMMARY {l}\n"));
        File.Delete(summary);
        return (string.Join(" ", output.Split('\n').Where(l => l.StartsWith("CALL ", StringComparison.Ordinal)).Select(l => l.Split(' ')[1])), process.ExitCode == 0, output);
    }

    // #8282 slice 3: with main's merge queue on, GitHub merges. A yes enqueues a head that meets every requirement or arms
    // any other (GitHub enqueues it once green); a no takes the pull request out of the queue and disarms it. Never a merge.
    [Theory]
    [InlineData("false", "CLEAN", "arm: yes", "on", "enqueue")]
    [InlineData("false", "UNSTABLE", "arm: yes", "on", "enqueue")]
    [InlineData("false", "BLOCKED", "arm: yes", "on", "enable")]
    [InlineData("true", "CLEAN", "arm: yes", "queued", "")]
    [InlineData("true", "BLOCKED", "arm: no", "queued", "dequeue disable")]
    [InlineData("false", "CLEAN", "arm: no", "queued", "dequeue")]
    [InlineData("true", "CLEAN", "arm: no", "on", "disable")]
    public void With_the_merge_queue_on_a_yes_enqueues_or_arms_a_no_dequeues_and_nothing_merges(string armed, string state, string verdict, string queue, string calls)
    {
        var (made, succeeded, output) = Act(null, armed, state, verdict == "arm: yes" ? $"arm: yes head={Oid}" : verdict, queue: queue);
        Assert.True(succeeded, output);
        Assert.Equal(calls, made);
        if (made.Contains("enqueue", StringComparison.Ordinal)) Assert.Contains($"#7 enqueued at {Oid}", output, StringComparison.Ordinal);
    }

    // arm_one hands act the queue as the snapshot reads it: queued for a pull request in main's queue, on while main has one.
    [Fact]
    public void The_snapshot_reads_mains_merge_queue_and_the_entry_and_arm_one_hands_them_to_act()
    {
        var query = File.ReadAllText(Path.Combine(Root, "quality", "auto-arm-snapshot.graphql"));
        Assert.Contains("mergeQueue(branch: \"main\") { id }", query, StringComparison.Ordinal);
        Assert.Contains("mergeQueueEntry { state }", query, StringComparison.Ordinal);
        Assert.Contains("""if .data.repository.pullRequest.mergeQueueEntry != null then "queued" elif .data.repository.mergeQueue != null then "on" else "" end""", Raw, StringComparison.Ordinal);
    }

    // #8282 slice 3: with the queue on, arm_one reads the pull request's stacks for arm-check (ArmCheckTests judges them) and
    // a layer (exit 3) returns before act: nothing enqueued, dequeued or disarmed. An unread stack fails with no mutation.
    [Fact]
    public void With_the_queue_on_arm_one_hands_arm_check_the_stacks_and_leaves_a_layer_alone()
    {
        var raw = Raw.ReplaceLineEndings("\n");
        var read = raw.IndexOf("""gh api "repos/$GITHUB_REPOSITORY/stacks?pull_request=$pr" > stacks.json || { echo "::warning::#$pr not judged: its native stacks could not be read"; return 1; }""", StringComparison.Ordinal);
        Assert.True(raw.IndexOf("""if [ -n "$queue" ]; then""", StringComparison.Ordinal) is var gate and > 0 && gate < read);
        Assert.Contains("stacks=(--stacks-json stacks.json)", raw, StringComparison.Ordinal);
        var check = raw.IndexOf("""arm-check --pr-json snap.json --repo . "${stacks[@]}") || rc=$?""", StringComparison.Ordinal);
        var layer = raw.IndexOf("""[ "$rc" -ne 3 ] || { echo "#$pr is a layer of a native stack: its top enqueues it"; return 0; }""", StringComparison.Ordinal);
        Assert.True(read > 0 && read < check && check < layer && layer < raw.IndexOf("act \"$pr\" \"$id\"", StringComparison.Ordinal), "read, check, layer, act");
    }

    // Engineering, slice 3 GO: a layer that fails arm-check (exit 4) takes its top out of the queue and disarms it, nothing
    // else; an unreadable top fails the step with no mutation. arm_one calls off_top on exit 4, before act.
    [Theory]
    [InlineData("PR_t true true", "top dequeue disable", true)]
    [InlineData("PR_t true false", "top dequeue", true)]
    [InlineData("PR_t false false", "top", true)]
    [InlineData("", "top", false)]
    public void A_layer_failing_arm_check_dequeues_and_disarms_its_top_and_nothing_else(string top, string calls, bool ok)
    {
        var (made, succeeded, output) = Act(null, "false", "CLEAN", "", command: "off_top 7002 7", topState: top);
        Assert.Equal((calls, ok), (made, succeeded));
        if (calls.Contains("dequeue", StringComparison.Ordinal)) Assert.Contains("#7002 dequeued: its layer #7 fails arm-check", output, StringComparison.Ordinal);
        var raw = Raw.ReplaceLineEndings("\n");
        var four = raw.IndexOf("[ \"$rc\" -ne 4 ] || { off_top \"$(sed -n 's/^arm: layer top=", StringComparison.Ordinal);
        Assert.True(raw.IndexOf("[ \"$rc\" -ne 3 ]", StringComparison.Ordinal) < four && four < raw.IndexOf("act \"$pr\"", four, StringComparison.Ordinal), "rc 3, then rc 4, then act");
    }

    // Engineering, slice 3 GO: the enqueue is pinned to the head arm-check judged, so a head moved since the snapshot is never
    // enqueued (GitHub refuses the stale expectedHeadOid) and that refusal does nothing else: no arm, no merge.
    [Fact]
    public void With_the_merge_queue_on_a_head_moved_after_the_snapshot_is_never_enqueued()
    {
        var (made, succeeded, output) = Act(null, "false", "CLEAN", $"arm: yes head={Oid}", failing: "enqueue", error: "GraphQL: expected head oid does not match", queue: "on");
        Assert.Equal(("enqueue", false), (made, succeeded));
        Assert.Contains($"head={Oid}", output.Split('\n').Single(l => l.StartsWith("CALL enqueue", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains("expectedHeadOid: $head", Raw, StringComparison.Ordinal);
    }

    // Engineering, slice 3 GO: with no merge queue, today's auto-merge is unchanged (a ready yes merges, else arms; a no
    // disarms), no queue call is made, and auto-arm never cancels or re-runs CI.
    [Theory]
    [InlineData("false", "CLEAN", true, "merge")]
    [InlineData("false", "BLOCKED", true, "enable")]
    [InlineData("true", "CLEAN", false, "disable")]
    [InlineData("false", "CLEAN", false, "")]
    public void With_no_merge_queue_auto_merge_is_unchanged_and_ci_is_never_cancelled_or_rerun(string armed, string state, bool yes, string calls)
    {
        var (made, succeeded, output) = Act(null, armed, state, yes ? $"arm: yes head={Oid}" : "arm: no reason=draft");
        Assert.True(succeeded, output);
        Assert.Equal(calls, made);
        Assert.DoesNotMatch(@"run (cancel|rerun)|/(cancel|rerun)|cancelWorkflowRun|rerequest", Raw);
    }

    // With the queue on, a refused enqueue or dequeue fails the step (the next run judges again); it never falls back to a merge.
    [Theory]
    [InlineData("CLEAN", "arm: yes", "on", "enqueue", "enqueue")]
    [InlineData("CLEAN", "arm: no", "queued", "dequeue", "dequeue")]
    public void With_the_merge_queue_on_a_refused_enqueue_or_dequeue_fails_and_never_merges(string state, string verdict, string queue, string failing, string calls)
    {
        var (made, succeeded, _) = Act(null, "false", state, verdict == "arm: yes" ? $"arm: yes head={Oid}" : verdict, failing: failing, queue: queue);
        Assert.False(succeeded);
        Assert.Equal(calls, made);
    }

    // The step's merge is one attempt. GitHub refusing it (the head moved since arm-check judged it, a conflict, an outage)
    // is a warning: no second merge, no arming, and the next Merge rule run or sweep judges the pull request again.
    [Theory]
    [InlineData("GraphQL: Head branch was modified. Review and try the merge again. (mergePullRequest)")]
    [InlineData("GraphQL: Pull Request is not mergeable (mergePullRequest)")]
    [InlineData("HTTP 502: Bad Gateway")]
    public void With_the_merge_step_on_a_refused_merge_is_a_warning_and_is_never_retried_or_armed(string refusal)
    {
        var (calls, succeeded, output) = Act("on", "false", "CLEAN", $"arm: yes head={Oid}", failing: "merge", error: refusal);

        Assert.Equal("ref merge", calls);
        Assert.True(succeeded);
        Assert.Contains($"::warning::#7 not merged at {Oid}: {refusal}", output, StringComparison.Ordinal);
        Assert.DoesNotContain("#7 merged", output, StringComparison.Ordinal);
        Assert.Contains($"SUMMARY - #7 is green by the merge rule but was not merged at {Oid}: GitHub refused the merge: {refusal}\n", output, StringComparison.Ordinal);
    }

    // Nothing arms under the merge step, so a green pull request GitHub won't merge waits on a person: each run names it in
    // the job summary, a conflict as a warning too. UNKNOWN (GitHub still computing) and a refusal by the rule are not that.
    [Theory]
    [InlineData("DIRTY", true, true, true)]
    [InlineData("BLOCKED", true, false, true)]
    [InlineData("UNKNOWN", true, false, false)]
    [InlineData("DIRTY", false, false, false)]
    [InlineData("CLEAN", true, false, false)]
    public void With_the_merge_step_on_a_green_pull_request_that_cannot_merge_is_named_each_run(string state, bool yes, bool warned, bool named)
    {
        var (calls, succeeded, output) = Act("on", "false", state, yes ? $"arm: yes head={Oid}" : "arm: no reason=hold label 'hold'");

        Assert.Equal((state == "CLEAN" ? "ref merge" : "", true), (calls, succeeded));
        Assert.Equal(warned, output.Contains($"::warning::#7 not merged at {Oid}: it conflicts with main (DIRTY)\n", StringComparison.Ordinal));
        Assert.Equal(named ? new[] { $"SUMMARY - #7 is green by the merge rule but was not merged at {Oid}: GitHub's merge state is {state}" } : [],
            output.Split('\n').Where(l => l.StartsWith("SUMMARY ", StringComparison.Ordinal)).ToArray());
    }

    // One definition of "the merge step is on", vars.MERGE_STEP == 'on', read nowhere else in either workflow: the script is
    // handed its result, so no spelling brings merge-rule's head locks back while this workflow still arms. Expressions
    // compare ignoring case and can't do otherwise, so ON is on in all four places; a space or `true` is on in none.
    [Theory]
    [InlineData("on", true)]
    [InlineData("ON", true)]
    [InlineData("On", true)]
    [InlineData(" on", false)]
    [InlineData("on ", false)]
    [InlineData("true", false)]
    [InlineData("off", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Every_spelling_of_MERGE_STEP_turns_the_merge_step_and_the_head_lock_on_together_or_neither(string? spelling, bool on)
    {
        var mergeRule = (YamlMappingNode)Load("merge-rule.yml")["jobs"]["evaluate"];
        // Read twice here (this job's own switch, and what its script is handed) and four times there (the head lock's two, the merge job, the carry job).
        foreach (var (text, reads) in new[] { (Raw, 2), (File.ReadAllText(Path.Combine(Root, ".github", "workflows", "merge-rule.yml")), 4) })
            Assert.Equal((reads, reads), (Regex.Matches(text, @"vars\.MERGE_STEP == 'on'").Count, Regex.Matches(text, @"vars\.MERGE_STEP\b").Count));
        var github = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["vars.MERGE_STEP"] = spelling, ["vars.AUTO_ARM_ENABLED"] = "true",
            ["github.event_name"] = "status", ["github.event.sha"] = "head-a", ["github.event.pull_request.number"] = "7" };
        string Value(YamlNode node, string key) => (string)MergeRuleTests.IfExpression.Value(Scalar(node, key).Trim()[3..^2], github)!;
        var steps = Steps((YamlMappingNode)Load("merge-rule.yml")["jobs"]).Concat(Steps(Jobs)).Where(s => s.Step.Children.ContainsKey("env")).Select(s => s.Step["env"]).ToList();

        var handed = Value(steps.Single(e => ((YamlMappingNode)e).Children.ContainsKey("MERGE_STEP")), "MERGE_STEP");
        Assert.Equal(on ? "on" : "off", handed);
        Assert.Equal(on ? "ref merge" : "merge", Act(handed, "false", "CLEAN", $"arm: yes head={Oid}").Calls);
        Assert.Equal(!on, MergeRuleTests.IfExpression.Evaluate(Scalar(Jobs["arm"], "if"), github));
        Assert.Equal(on ? "merge-rule-head-head-a" : "merge-rule-writer-v2", Value(mergeRule["concurrency"], "group"));
        Assert.Equal(on ? "head-a" : "", Value(steps.Single(e => ((YamlMappingNode)e).Children.ContainsKey("LOCKED_HEAD")), "LOCKED_HEAD"));
    }

    // The merge is pinned to the head arm-check judged, whatever head the snapshot's other fields name, so a head that
    // moved after the verdict is GitHub's to refuse (expectedHeadOid), never merged unjudged.
    [Fact]
    public void With_the_merge_step_on_the_merge_names_the_head_arm_check_judged()
    {
        var (calls, _, output) = Act("on", "false", "CLEAN", $"arm: yes head={Oid}", snapshotOid: Moved);

        Assert.Equal("ref merge", calls);
        var merge = Assert.Single(output.Split('\n'), l => l.StartsWith("CALL merge ", StringComparison.Ordinal));
        Assert.Contains($"-f head={Oid} ", merge, StringComparison.Ordinal);
        Assert.DoesNotContain(Moved, merge, StringComparison.Ordinal);
    }

    // An armed pull request the step can't disarm could still be merged by GitHub's auto-merge on a stale success: the step
    // fails loudly and merges nothing. Nor does an unreadable main fall back to merging or arming.
    [Theory]
    [InlineData("true", "disable", "disable")]
    [InlineData("false", "ref", "ref")]
    public void With_the_merge_step_on_a_failed_disarm_or_read_of_main_fails_the_step_and_merges_nothing(string armed, string failing, string calls)
    {
        var (made, succeeded, _) = Act("on", armed, "CLEAN", $"arm: yes head={Oid}", failing: failing);

        Assert.Equal(calls, made);
        Assert.False(succeeded);
    }

    // Only pull requests into main trigger it (the event's branch filter); a sweep lists every base, but without the queue
    // arm_one acts on main's only, and arm-check refuses any other base (ArmCheckTests, Guard0): on that refusal the step
    // calls nothing, so a stacked layer is never merged.
    [Fact]
    public void With_the_merge_step_on_a_pull_request_not_into_main_is_never_merged()
    {
        var on = (YamlMappingNode)Load("auto-arm.yml")["on"];
        Assert.Equal(["main"], ((YamlSequenceNode)on["pull_request_target"]["branches"]).Children.Select(b => b.ToString()));
        Assert.Contains("pullRequests(states: OPEN, first: 50, after: $endCursor,", Raw, StringComparison.Ordinal);
        Assert.Contains("elif [ \"$(jq -r .data.repository.pullRequest.baseRefName snap.json)\" != main ]; then\n              return 0", Raw.ReplaceLineEndings("\n"), StringComparison.Ordinal);

        var (calls, succeeded, output) = Act("on", "false", "CLEAN", "arm: no reason=base lane/layer-1 is not main");

        Assert.Equal("", calls);
        Assert.True(succeeded);
        Assert.DoesNotContain("merged", output, StringComparison.Ordinal);
    }

    // A sweep reads every page of open pull requests into main, not the oldest 50: gh follows endCursor only with --paginate.
    [Fact]
    public void A_sweep_reads_every_page_of_open_pull_requests() =>
        Assert.Matches(@"prs=\$\(gh api graphql --paginate [^\n]*\$endCursor: String\)[^\n]*\n[^\n]*after: \$endCursor,[^\n]*pageInfo \{ hasNextPage endCursor \}", Raw.ReplaceLineEndings("\n"));

    // The kill switch: MERGE_STEP unset, empty or anything but `on` is the arming before slice 4, whatever main is now. It
    // never reads main again, a CLEAN head is merged at once, any other is armed, and a refusal disarms.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("off")]
    [InlineData("true")]
    [InlineData("on ")]
    public void Without_the_merge_step_it_arms_as_before_and_never_reads_main_again(string? mergeStep)
    {
        var moved = Moved + " SUCCESS " + Generation;
        var clean = Act(mergeStep, "false", "CLEAN", $"arm: yes head={Oid}", moved);
        Assert.Equal(("merge", true), (clean.Calls, clean.Succeeded));
        Assert.Contains($"#7 merged at {Oid}\n", clean.Output, StringComparison.Ordinal);
        var blocked = Act(mergeStep, "false", "BLOCKED", $"arm: yes head={Oid}", moved);
        Assert.Equal(("enable", true), (blocked.Calls, blocked.Succeeded));
        Assert.Contains($"#7 armed at {Oid}", blocked.Output, StringComparison.Ordinal);
        var kept = Act(mergeStep, "true", "BLOCKED", $"arm: yes head={Oid}", moved);
        Assert.Equal(("", true), (kept.Calls, kept.Succeeded));
        var refused = Act(mergeStep, "true", "CLEAN", "arm: no reason=hold label 'hold'", moved);
        Assert.Equal(("disable", true), (refused.Calls, refused.Succeeded));
        Assert.Contains($"#7 disarmed at {Oid}\n", refused.Output, StringComparison.Ordinal);
    }

    // The one merge-step group is merge-rule.yml's merge job's now (MergeStepTests), and this job never runs while the step is on:
    // whatever the variable says, each pull request and the sweep keep their own group here, never merge-step, never cancelled.
    [Theory]
    [InlineData("on", "7", null, "auto-arm-7")]
    [InlineData("on", null, "9", "auto-arm-9")]
    [InlineData("on", null, null, "auto-arm-sweep")]
    [InlineData(null, "7", null, "auto-arm-7")]
    [InlineData("off", "7", null, "auto-arm-7")]
    [InlineData(null, null, "9", "auto-arm-9")]
    [InlineData("off", null, null, "auto-arm-sweep")]
    public void Each_pull_request_and_the_sweep_keep_their_own_group_whatever_the_merge_step_is(string? mergeStep, string? number, string? input, string group)
    {
        var concurrency = Assert.Single(Jobs.Children.Values.Cast<YamlMappingNode>())["concurrency"];
        var expression = Scalar(concurrency, "group").Trim();
        var github = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            { ["vars.MERGE_STEP"] = mergeStep, ["github.event.pull_request.number"] = number, ["inputs.pr"] = input };

        Assert.Equal(group, "auto-arm-" + MergeRuleTests.IfExpression.Value(expression["auto-arm-${{".Length..^2], github));
        Assert.Equal("false", Scalar(concurrency, "cancel-in-progress"));
        // The workflow, and so main's merges, has no second job or group that could merge beside this one.
        Assert.False(((YamlMappingNode)Load("auto-arm.yml")).Children.ContainsKey("concurrency"));
    }
}

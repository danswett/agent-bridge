using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// merge-rule.yml's merge job (barrier slice 4, moved from auto-arm.yml) and its boundary. Engineering's ruling: "the merge
// App's key lives only in the merge-rule environment, restricted to main with required reviewers or a branch policy. The
// evaluate job never holds it, and the merge job runs no repo code (no checkout of PR content)."
public sealed class MergeJobWorkflowTests
{
    const string Key = "AB_CI_AUTOMATION_APP_PRIVATE_KEY", MergeEnvironment = "merge-step";
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);

    static YamlMappingNode Workflow(string file)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(Root, ".github", "workflows", file))));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static string Text(YamlNode node)
    {
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(node)).Save(writer, assignAnchors: false);
        return writer.ToString();
    }

    static string Scalar(YamlNode node, string key) => ((YamlScalarNode)((YamlMappingNode)node)[key]).Value!;

    // The boundary, line by line: the merge job alone holds the merge key, from the merge-rule environment, on main's code only.
    [Fact]
    public void The_merge_job_holds_the_key_in_the_merge_rule_environment_and_puts_only_mains_code_on_disk()
    {
        var jobs = (YamlMappingNode)Workflow("merge-rule.yml")["jobs"];
        var (evaluate, merge) = ((YamlMappingNode)jobs["evaluate"], (YamlMappingNode)jobs["merge"]);
        var steps = ((YamlSequenceNode)merge["steps"]).Cast<YamlMappingNode>().ToList();
        string Uses(YamlMappingNode step) => step.Children.ContainsKey("uses") ? Scalar(step, "uses") : "";

        // The evaluate job never holds the merge key or the merging App, and its own App gains no write but statuses.
        Assert.DoesNotMatch(Key + "|6005029|permission-(contents|pull-requests): write", Text(evaluate));
        Assert.Equal(["backstop", "evaluate", "merge", "carry"], jobs.Children.Keys.Select(k => k.ToString()));
        Assert.Equal(("evaluate", "merge-step-v1", MergeEnvironment, "ubuntu-latest", "5"),
            (Scalar(merge, "needs"), Scalar(merge, "name"), Scalar(merge, "environment"), Scalar(merge, "runs-on"), Scalar(merge, "timeout-minutes")));
        // Reads for the recompute (Fable's handover, "Recomputation"): main's CI evidence with the job's own token; no write.
        Assert.Equal(["actions: read", "checks: read", "contents: read", "statuses: read"], ((YamlMappingNode)merge["permissions"]).Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal));
        // A Dependabot-triggered run gets no environment secret: as for evaluate, its failed mint doesn't turn the run red.
        Assert.Equal(("${{ github.actor == 'dependabot[bot]' }}", Scalar(evaluate, "continue-on-error")), (Scalar(merge, "continue-on-error"), Scalar(merge, "continue-on-error")));
        Assert.Equal(("merge-step", "false"), (Scalar(merge["concurrency"], "group"), Scalar(merge["concurrency"], "cancel-in-progress")));
        // No pull request ref, event field or input in the job's steps: one checkout, of main's quality/, with no credential kept. Its
        // condition reads three fields of a status event (the carried checkpoint), and its one merge is handed on as outputs.
        Assert.DoesNotMatch(@"github\.event|github\.head_ref|github\.ref|inputs\.|head_sha|head_branch|refs/pull|pull_request", Text(merge["steps"]));
        Assert.Equal(["github.event.context", "github.event.target_url", "github.event_name"], Regex.Matches(Scalar(merge, "if"), @"github\.[\w.]+").Select(m => m.Value).Order(StringComparer.Ordinal));
        Assert.Equal(["commit", "generation", "main", "pr"], ((YamlMappingNode)merge["outputs"]).Children.Select(o => { Assert.Equal($"${{{{ steps.merge.outputs.{o.Key} }}}}", o.Value.ToString()); return o.Key.ToString(); }).Order(StringComparer.Ordinal));
        var checkout = Assert.Single(steps, s => Uses(s).StartsWith("actions/checkout@", StringComparison.Ordinal));
        Assert.Equal(["persist-credentials: false", "ref: main", "sparse-checkout: quality"], ((YamlMappingNode)checkout["with"]).Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal));
        // The evaluator is the cache entry evaluate keys on main's commit and rules, restored and never saved here; a miss builds main as evaluate does.
        YamlMappingNode Step(YamlMappingNode job, string name) => ((YamlSequenceNode)job["steps"]).Cast<YamlMappingNode>().Single(s => s.Children.ContainsKey("name") && Scalar(s, "name") == name);
        var restore = Step(merge, "Restore main's built evaluator");
        Assert.StartsWith("actions/cache/restore@", Uses(restore), StringComparison.Ordinal);
        Assert.DoesNotContain(steps, s => Uses(s).StartsWith("actions/cache@", StringComparison.Ordinal) || Uses(s).StartsWith("actions/cache/save@", StringComparison.Ordinal));
        Assert.Equal(Text(Step(evaluate, "Restore main's built evaluator")["with"]), Text(restore["with"]));
        Assert.Equal(Scalar(Step(evaluate, "Build main's evaluator"), "run"), Scalar(Step(merge, "Build main's evaluator"), "run"));
        Assert.Equal(Scalar(Step(evaluate, "Main's commit, which the evaluator and its rules are pinned to"), "run"), Scalar(Step(merge, "Main's commit, which the evaluator and its rules are pinned to"), "run"));
        // The automation App's token: this key, contents and pull requests write only, minted after every build step, given to the one step.
        var mint = Assert.Single(steps, s => Uses(s).StartsWith("actions/create-github-app-token@", StringComparison.Ordinal));
        Assert.Equal(["app-id: 6005029", "permission-contents: write", "permission-pull-requests: write", "private-key: ${{ secrets." + Key + " }}"],
            ((YamlMappingNode)mint["with"]).Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal));
        Assert.Equal(steps.Count - 3, steps.IndexOf(mint));
        // Two steps are given the token, in this order: the landing train's one step, then the merge step.
        Assert.Equal(2, Regex.Matches(Text(merge), @"steps\.app\.outputs\.token").Count);
        var train = steps[^2];
        Assert.Equal(("One step of the landing train", "(vars.LANDING_TRAIN == 'shadow' || vars.LANDING_TRAIN == 'on') && vars.AB_LANDING_TRAIN_LOGIN != ''", "true"),
            (Scalar(train, "name"), Scalar(train, "if"), Scalar(train, "continue-on-error")));
        // The merge step's own environment but its refresh switches (the train never refreshes a branch), and three of the
        // train's: the bot login ci.yml knows a candidate by, the mode
        // (anything but on is shadow, which merges nothing) and the batch size. It writes no output: no checkpoint is carried for it.
        Assert.Equal(((YamlMappingNode)steps[^1]["env"]).Children.Select(p => $"{p.Key}: {p.Value}").Where(e => !e.StartsWith("FRESHNESS_REFRESH", StringComparison.Ordinal) && !e.StartsWith("MERGE_STEP_HOLD", StringComparison.Ordinal))
                .Concat(["TRAIN_LOGIN: ${{ vars.AB_LANDING_TRAIN_LOGIN }}", "TRAIN_MODE: ${{ vars.LANDING_TRAIN == 'on' && 'on' || 'shadow' }}", "TRAIN_MAX: ${{ vars.LANDING_TRAIN_MAX || '8' }}"]).Order(StringComparer.Ordinal),
            ((YamlMappingNode)train["env"]).Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal));
        Assert.Matches(@"^""\$RUNNER_TEMP/merge-rule-evaluator/agent-bridge-quality"" landing-train --repository ""\$GITHUB_REPOSITORY"" --repo \. --login ""\$TRAIN_LOGIN"" --mode ""\$TRAIN_MODE"" --max ""\$TRAIN_MAX"" --summary ""\$GITHUB_STEP_SUMMARY""$",
            Regex.Replace(Scalar(train, "run").Trim(), @"\s+", " "));
        Assert.False(train.Children.ContainsKey("id"));
        // With the train on the merge step merges nothing (MergeStepTests): one ordinary merge would move main under an open
        // candidate, or land a head a candidate run rejected. The hold reads the two variables, never the train's step, so
        // a train step that fails or is skipped lets no merge through; shadow and off hold nothing. The step always runs.
        Assert.Equal(("${{ vars.LANDING_TRAIN == 'on' && vars.AB_LANDING_TRAIN_LOGIN != '' && 'the landing train is on and lands pull requests into main' || '' }}", false),
            (Scalar(steps[^1]["env"], "MERGE_STEP_HOLD"), steps[^1].Children.ContainsKey("if")));
        Assert.Equal("${{ steps.app.outputs.token }}", Scalar(steps[^1]["env"], "GH_TOKEN"));
        // The recompute reads with the job's GITHUB_TOKEN, never the App's, under evaluate's switches, so it hashes main's evidence as evaluate does.
        var judge = Step(evaluate, "Judge and post merge-rule");
        Assert.Equal(new[] { "AB_CI_RELEASE_TRAIN", "CODEX_WAIVER", "FRESHNESS_MAX_AGE_HOURS", "FRESHNESS_RULE", "MERGE_RULE_STACK_TOPS" }
            .Select(name => $"{name}: {Scalar(judge["env"], name)}").Concat(["FRESHNESS_REFRESH: ${{ vars.FRESHNESS_REFRESH }}", "FRESHNESS_REFRESH_MAX: ${{ vars.FRESHNESS_REFRESH_MAX }}",
                "GH_TOKEN: ${{ steps.app.outputs.token }}", "MERGE_STEP_READ_TOKEN: ${{ github.token }}",
                "MERGE_STEP_HOLD: " + Scalar(steps[^1]["env"], "MERGE_STEP_HOLD")]).Order(StringComparer.Ordinal),
            ((YamlMappingNode)steps[^1]["env"]).Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal));
        // exec, so the runner's cancel signal reaches merge-step itself, which starts no close and reopens one it began (review, Dec 19).
        Assert.Matches(@"^exec ""\$RUNNER_TEMP/merge-rule-evaluator/agent-bridge-quality"" merge-step --repository ""\$GITHUB_REPOSITORY"" --repo \. --summary ""\$GITHUB_STEP_SUMMARY"" --output ""\$GITHUB_OUTPUT""$", Scalar(steps[^1], "run").Trim());
        // Every job that reads the key anywhere reads it from the merge-rule environment, auto-arm.yml's arming included; ci.yml's
        // runner-pool reads it with no environment today (the owner's move of the key is in the pull request's description).
        var arm = ((YamlMappingNode)Workflow("auto-arm.yml")["jobs"])["arm"];
        Assert.Contains(Key, Text(arm), StringComparison.Ordinal);
        Assert.Equal(MergeEnvironment, Scalar(arm, "environment"));
        // The first step refuses an environment GitHub created unprotected when the job first named it, or one without the key.
        Assert.Equal(("The merge environment deploys from main only and holds the key", "${{ github.token }}", "${{ secrets." + Key + " != '' }}"),
            (Scalar(steps[0], "name"), Scalar(steps[0]["env"], "GH_TOKEN"), Scalar(steps[0]["env"], "HAS_KEY")));
        Assert.Contains($"repos/$GITHUB_REPOSITORY/environments/{MergeEnvironment}/deployment-branch-policies", Scalar(steps[0], "run"), StringComparison.Ordinal);
        Assert.Contains("""[ "$branches" = main ] && [ "$HAS_KEY" = true ] || {""", Scalar(steps[0], "run"), StringComparison.Ordinal);
    }

    // "No job may hold both 'can merge' and 'can post merge-rule'" (Engineering, Dec 17). The carry job: after a merge the merge job
    // reports, in the judge's environment on main's quality/ only, with the merge-rule App's token alone (statuses write, and the three
    // reads the evaluator makes of main's CI and the commit), waiting in the global writer's own group so no sweep writes meanwhile.
    [Theory]
    [InlineData("on", "cccc", false, true)]
    [InlineData("ON", "cccc", false, true)]
    [InlineData("on", "", false, false)]
    [InlineData("on", null, false, false)]
    [InlineData("on", "cccc", true, false)]
    [InlineData(null, "cccc", false, false)]
    [InlineData("off", "cccc", false, false)]
    public void The_carry_job_runs_only_after_a_merge_and_holds_only_the_status_posters_token_under_the_global_writers_lock(string? mergeStep, string? commit, bool cancelled, bool runs)
    {
        var jobs = (YamlMappingNode)Workflow("merge-rule.yml")["jobs"];
        var (evaluate, carry) = ((YamlMappingNode)jobs["evaluate"], (YamlMappingNode)jobs["carry"]);
        var steps = ((YamlSequenceNode)carry["steps"]).Cast<YamlMappingNode>().ToList();
        string Uses(YamlMappingNode step) => step.Children.ContainsKey("uses") ? Scalar(step, "uses") : "";
        YamlMappingNode Step(YamlMappingNode job, string name) => ((YamlSequenceNode)job["steps"]).Cast<YamlMappingNode>().Single(s => s.Children.ContainsKey("name") && Scalar(s, "name") == name);
        IEnumerable<string> Pairs(YamlNode node) => ((YamlMappingNode)node).Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal);
        var github = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["vars.MERGE_STEP"] = mergeStep, ["needs.merge.outputs.commit"] = commit,
            ["cancelled"] = cancelled ? "true" : "false", ["github.event_name"] = "schedule" };

        Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(Scalar(carry, "if"), github));
        Assert.Equal(("merge", "merge-carry-v1", "merge-rule", "ubuntu-latest", "5", Scalar(evaluate, "continue-on-error")),
            (Scalar(carry, "needs"), Scalar(carry, "name"), Scalar(carry, "environment"), Scalar(carry, "runs-on"), Scalar(carry, "timeout-minutes"), Scalar(carry, "continue-on-error")));
        Assert.Equal(["contents: read"], Pairs(carry["permissions"]));
        // The global writer's group, exactly: what evaluate's expression gives a sweep, never a head's, queued and never cancelled.
        Assert.Equal(["cancel-in-progress: false", "group: " + MergeRuleTests.IfExpression.Value(Scalar(evaluate["concurrency"], "group").Trim()[3..^2], github), "queue: max"], Pairs(carry["concurrency"]));
        // Read from both jobs and never written here: main renamed the group on Dec 17 (#8341) and a merge left this job in the old one.
        Assert.StartsWith("group: merge-rule-writer", Pairs(carry["concurrency"]).ElementAt(1), StringComparison.Ordinal);
        // Main's quality/ only, the evaluator evaluate caches (restored, never saved; a miss builds main), and no pull request ref.
        Assert.DoesNotMatch(@"github\.event|github\.head_ref|github\.ref|inputs\.|head_sha|head_branch|refs/pull|pull_request", Text(carry));
        Assert.Equal(["persist-credentials: false", "ref: main", "sparse-checkout: quality"], Pairs(Assert.Single(steps, s => Uses(s).StartsWith("actions/checkout@", StringComparison.Ordinal))["with"]));
        Assert.StartsWith("actions/cache/restore@", Uses(Step(carry, "Restore main's built evaluator")), StringComparison.Ordinal);
        Assert.DoesNotContain(steps, s => Uses(s).StartsWith("actions/cache@", StringComparison.Ordinal) || Uses(s).StartsWith("actions/cache/save@", StringComparison.Ordinal));
        Assert.Equal(Text(Step(evaluate, "Restore main's built evaluator")["with"]), Text(Step(carry, "Restore main's built evaluator")["with"]));
        Assert.Equal(Scalar(Step(evaluate, "Build main's evaluator"), "run"), Scalar(Step(carry, "Build main's evaluator"), "run"));
        // One token, the status poster's: statuses write and three reads, each one evaluate's own mint asks for too, and no other write.
        var mint = Assert.Single(steps, s => Uses(s).StartsWith("actions/create-github-app-token@", StringComparison.Ordinal));
        Assert.Equal(["client-id: ${{ vars.MERGE_RULE_APP_CLIENT_ID }}", "permission-actions: read", "permission-checks: read", "permission-contents: read", "permission-statuses: write",
            "private-key: ${{ secrets.MERGE_RULE_APP_KEY }}"], Pairs(mint["with"]));
        Assert.Subset(Pairs(Step(evaluate, "Mint the merge-rule App's token")["with"]).ToHashSet(), Pairs(mint["with"]).Where(p => p.StartsWith("permission", StringComparison.Ordinal)).ToHashSet());
        Assert.Equal(steps.Count - 2, steps.IndexOf(mint));
        // The step: that token to read and to post, main's CI read as evaluate reads it, and the merge job's outputs as plain arguments.
        var judge = Step(evaluate, "Judge and post merge-rule");
        Assert.Equal(["AB_CI_RELEASE_TRAIN: " + Scalar(judge["env"], "AB_CI_RELEASE_TRAIN"), "CODEX_WAIVER: " + Scalar(judge["env"], "CODEX_WAIVER"), "COMMIT: ${{ needs.merge.outputs.commit }}",
            "GENERATION: ${{ needs.merge.outputs.generation }}", "GH_TOKEN: ${{ steps.poster.outputs.token }}", "MAIN: ${{ needs.merge.outputs.main }}",
            "MERGE_RULE_POST_TOKEN: ${{ steps.poster.outputs.token }}", "PR: ${{ needs.merge.outputs.pr }}", "TARGET_URL: " + Scalar(judge["env"], "TARGET_URL")], Pairs(steps[^1]["env"]));
        Assert.Matches(@"^""\$RUNNER_TEMP/merge-rule-evaluator/agent-bridge-quality"" merge-rule --sha ""\$COMMIT"" --carry ""\$MAIN,\$PR,\$GENERATION"" --post --slug ""\$GITHUB_REPOSITORY"" --target-url ""\$TARGET_URL"" --summary ""\$GITHUB_STEP_SUMMARY""$", Scalar(steps[^1], "run").Trim());
    }

    // What starts the next merge: the carried checkpoint is a status event Merge rule judges nothing for, and the merge job alone runs on it.
    [Theory]
    [InlineData("status", "merge-rule-generation", "https://github.com/o/r/actions/runs/1?carried-from=abc&pr=7&generation=0123", "skipped", true)]
    [InlineData("status", "merge-rule-generation", "https://github.com/o/r/actions/runs/1", "skipped", false)]
    [InlineData("status", "merge-rule", "https://github.com/o/r/actions/runs/1?carried-from=abc", "skipped", false)]
    [InlineData("schedule", "merge-rule-generation", "https://github.com/o/r/actions/runs/1?carried-from=abc", "skipped", false)]
    [InlineData("status", "independent-review", null, "success", true)]
    public void A_carried_checkpoint_starts_the_next_merge_job_and_no_judgement(string eventName, string context, string? url, string evaluate, bool runs)
    {
        var jobs = (YamlMappingNode)Workflow("merge-rule.yml")["jobs"];
        var github = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["vars.MERGE_STEP"] = "on", ["vars.AUTO_ARM_ENABLED"] = "true", ["needs.evaluate.result"] = evaluate,
            ["cancelled"] = "false", ["github.event_name"] = eventName, ["github.event.context"] = context, ["github.event.target_url"] = url, ["github.event.state"] = "pending" };

        Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(Scalar(jobs["merge"], "if"), github));
        if (eventName == "status") Assert.Equal(context != "merge-rule-generation" && context != "merge-rule", MergeRuleTests.IfExpression.Evaluate(Scalar(jobs["evaluate"], "if"), github));
        github["vars.MERGE_STEP"] = null;
        Assert.False(MergeRuleTests.IfExpression.Evaluate(Scalar(jobs["merge"], "if"), github));
    }

    // One environment per power, since an environment's secrets reach every job that names it: merge-rule is the judge's (the
    // merge-rule App's key, to post statuses) and merge-step is for merging (the automation App's key). No job names both, no
    // job in one refers to the other's key or App, and no other workflow names the merge environment.
    [Fact]
    public void The_judges_environment_and_the_merge_environment_are_separate_and_only_the_two_merging_jobs_name_the_second()
    {
        var named = new List<(string Job, string Environment, string Text)>();
        foreach (var file in Directory.GetFiles(Path.Combine(Root, ".github", "workflows"), "*.yml"))
            foreach (var job in ((YamlMappingNode)Workflow(Path.GetFileName(file))["jobs"]).Children)
                if (((YamlMappingNode)job.Value).Children.TryGetValue("environment", out var environment))
                    named.Add(($"{Path.GetFileName(file)}:{job.Key}", environment is YamlScalarNode scalar ? scalar.Value! : Scalar(environment, "name"), Text(job.Value)));

        Assert.Equal(["auto-arm.yml:arm", "merge-rule.yml:merge"], named.Where(n => n.Environment == MergeEnvironment).Select(n => n.Job).Order(StringComparer.Ordinal));
        Assert.Contains("merge-rule.yml:evaluate", named.Where(n => n.Environment == "merge-rule").Select(n => n.Job));
        Assert.All(named.Where(n => n.Environment == MergeEnvironment), n => Assert.DoesNotMatch("MERGE_RULE_APP_KEY|MERGE_RULE_APP_CLIENT_ID|permission-statuses", n.Text));
        Assert.All(named.Where(n => n.Environment == "merge-rule"), n => Assert.DoesNotMatch(Key + "|6005029|permission-(contents|pull-requests): write", n.Text));
        Assert.Contains("OWNER PRECONDITION, before this lands: create the environment merge-step, deploying from main only as merge-rule", File.ReadAllText(Path.Combine(Root, ".github", "workflows", "merge-rule.yml")), StringComparison.Ordinal);
    }

    // Exactly one of the two acts: with MERGE_STEP on (the one expression, so in any case) the merge job runs after a judgement
    // that passed or failed and auto-arm.yml's job never runs, so it cannot merge or arm; with it off, the reverse.
    [Theory]
    [InlineData("on", "true", "success", false, true)]
    [InlineData("ON", "true", "failure", false, true)]
    [InlineData("on", "true", "skipped", false, false)]
    [InlineData("on", "true", "cancelled", false, false)]
    [InlineData("on", "true", "success", true, false)]
    [InlineData("on", null, "success", false, false)]
    [InlineData(null, "true", "success", false, false)]
    [InlineData("off", "true", "success", false, false)]
    [InlineData(" on", "true", "success", false, false)]
    [InlineData("true", "true", "success", false, false)]
    public void The_merge_job_runs_only_with_the_merge_step_on_and_then_auto_arm_never_does(string? mergeStep, string? enabled, string evaluate, bool cancelled, bool runs)
    {
        var github = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["vars.MERGE_STEP"] = mergeStep, ["vars.AUTO_ARM_ENABLED"] = enabled,
            ["needs.evaluate.result"] = evaluate, ["cancelled"] = cancelled ? "true" : "false", ["github.event_name"] = "schedule" };
        var merge = Scalar(((YamlMappingNode)Workflow("merge-rule.yml")["jobs"])["merge"], "if");
        var arm = Scalar(((YamlMappingNode)Workflow("auto-arm.yml")["jobs"])["arm"], "if");

        Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(merge, github));
        var on = string.Equals(mergeStep, "on", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(enabled == "true" && !on, MergeRuleTests.IfExpression.Evaluate(arm, github));
        Assert.Contains("vars.MERGE_STEP == 'on' && vars.AUTO_ARM_ENABLED == 'true'", merge, StringComparison.Ordinal);
        Assert.Contains("!(vars.MERGE_STEP == 'on')", arm, StringComparison.Ordinal);
    }
}

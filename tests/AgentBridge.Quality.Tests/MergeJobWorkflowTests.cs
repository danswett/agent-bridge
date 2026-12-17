using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// merge-rule.yml's merge job (barrier slice 4, moved from auto-arm.yml) and its boundary. Engineering's ruling: "the merge
// App's key lives only in the merge-rule environment, restricted to main with required reviewers or a branch policy. The
// evaluate job never holds it, and the merge job runs no repo code (no checkout of PR content)."
public sealed class MergeJobWorkflowTests
{
    const string Key = "AB_CI_AUTOMATION_APP_PRIVATE_KEY";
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
        Assert.Equal(["backstop", "evaluate", "merge"], jobs.Children.Keys.Select(k => k.ToString()));
        Assert.Equal(("evaluate", "merge-step-v1", "merge-rule", "ubuntu-latest", "5"),
            (Scalar(merge, "needs"), Scalar(merge, "name"), Scalar(merge, "environment"), Scalar(merge, "runs-on"), Scalar(merge, "timeout-minutes")));
        Assert.Equal(["contents: read"], ((YamlMappingNode)merge["permissions"]).Children.Select(p => $"{p.Key}: {p.Value}"));
        Assert.Equal(("merge-step", "false"), (Scalar(merge["concurrency"], "group"), Scalar(merge["concurrency"], "cancel-in-progress")));
        // No pull request ref, event field or input anywhere in the job: one checkout, of main's quality/, with no credential kept.
        Assert.DoesNotMatch(@"github\.event|github\.head_ref|github\.ref|inputs\.|head_sha|head_branch|refs/pull|pull_request", Text(merge));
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
        var mints = steps.Where(s => Uses(s).StartsWith("actions/create-github-app-token@", StringComparison.Ordinal)).ToList();
        var (mint, poster) = (mints[0], Assert.Single(mints.Skip(1)));
        Assert.Equal(["app-id: 6005029", "permission-contents: write", "permission-pull-requests: write", "private-key: ${{ secrets." + Key + " }}"],
            ((YamlMappingNode)mint["with"]).Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal));
        // The merge-rule App's token, for the carried checkpoint (S-A): statuses write and nothing else; evaluate's asks what it did.
        Assert.Equal(["client-id: ${{ vars.MERGE_RULE_APP_CLIENT_ID }}", "permission-statuses: write", "private-key: ${{ secrets.MERGE_RULE_APP_KEY }}"],
            ((YamlMappingNode)poster["with"]).Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal));
        var judge = Step(evaluate, "Judge and post merge-rule");
        Assert.Equal(["client-id", "permission-actions: read", "permission-checks: read", "permission-contents: read", "permission-pull-requests: read", "permission-statuses: write", "private-key"],
            ((YamlMappingNode)Step(evaluate, "Mint the merge-rule App's token")["with"]).Children.Select(p => p.Key.ToString().StartsWith("permission", StringComparison.Ordinal) ? $"{p.Key}: {p.Value}" : p.Key.ToString()).Order(StringComparer.Ordinal));
        Assert.Equal((steps.Count - 3, steps.Count - 2), (steps.IndexOf(mint), steps.IndexOf(poster)));
        Assert.Equal((1, 1), (Regex.Matches(Text(merge), @"steps\.app\.outputs\.token").Count, Regex.Matches(Text(merge), @"steps\.poster\.outputs\.token").Count));
        Assert.Equal(["AB_CI_RELEASE_TRAIN: " + Scalar(judge["env"], "AB_CI_RELEASE_TRAIN"), "CODEX_WAIVER: " + Scalar(judge["env"], "CODEX_WAIVER"), "GH_TOKEN: ${{ steps.app.outputs.token }}",
            "MERGE_RULE_POST_TOKEN: ${{ steps.poster.outputs.token }}", "TARGET_URL: " + Scalar(judge["env"], "TARGET_URL")],
            ((YamlMappingNode)steps[^1]["env"]).Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal));
        Assert.Matches(@"^""\$RUNNER_TEMP/merge-rule-evaluator/agent-bridge-quality"" merge-step --repository ""\$GITHUB_REPOSITORY"" --repo \. --summary ""\$GITHUB_STEP_SUMMARY"" --output ""\$GITHUB_OUTPUT"" --target-url ""\$TARGET_URL""$", Scalar(steps[^1], "run").Trim());
        // Every job that reads the key anywhere reads it from the merge-rule environment, auto-arm.yml's arming included; ci.yml's
        // runner-pool reads it with no environment today (the owner's move of the key is in the pull request's description).
        var arm = ((YamlMappingNode)Workflow("auto-arm.yml")["jobs"])["arm"];
        Assert.Contains(Key, Text(arm), StringComparison.Ordinal);
        Assert.Equal("merge-rule", Scalar(arm, "environment"));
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

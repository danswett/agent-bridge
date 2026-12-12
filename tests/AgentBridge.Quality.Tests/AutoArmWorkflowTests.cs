using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>
/// auto-arm.yml (owner, Dec 11): arms only on a clean arm-check, never merges, stays dormant until
/// AUTO_ARM_ENABLED is true, and holds a write token only in the job that arms, minted after main's
/// build, for same-repository pull requests only. It never checks out or runs a pull request's code.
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
        var build = steps.FindIndex(s => s.Children.ContainsKey("run") && Scalar(s, "run").Contains("dotnet build", StringComparison.Ordinal));
        Assert.All(steps.Where(s => s.Children.ContainsKey("run")), s => Assert.StartsWith("set -euo pipefail\n", Scalar(s, "run").ReplaceLineEndings("\n"), StringComparison.Ordinal));
        Assert.InRange(build, 0, steps.FindIndex(s => Uses(s, "actions/create-github-app-token")) - 1);
        // A sweep lists same-repository pull requests only; arm-check refuses a fork as well.
        Assert.Contains("select(.isCrossRepository | not)", Raw, StringComparison.Ordinal);
    }

    [Fact]
    public void It_arms_with_the_exact_head_and_disarms_but_never_merges()
    {
        Assert.Contains("enablePullRequestAutoMerge(input: {pullRequestId: $id, mergeMethod: SQUASH, expectedHeadOid: $head})", Raw, StringComparison.Ordinal);
        Assert.Contains("disablePullRequestAutoMerge(input: {pullRequestId: $id})", Raw, StringComparison.Ordinal);
        Assert.Contains("s/^arm: yes head=\\([0-9a-f]\\{40\\}\\)$/\\1/p", Raw, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"mergePullRequest|gh pr merge|/merge\b", Raw);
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
}

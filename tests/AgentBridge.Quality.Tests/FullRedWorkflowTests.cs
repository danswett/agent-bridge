using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>
/// full-red.yml (S2, #4104): the alert for a red FULL lane. It reads a finished Full run and opens issues, so it must act only on this repository's own
/// run of main that Full's triggers can make, never on a fork's, and must queue its runs so a burst of completions drops no alert.
/// </summary>
public class FullRedWorkflowTests
{
    static YamlMappingNode Workflow()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "full-red.yml"))));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static YamlMappingNode Report() => (YamlMappingNode)((YamlMappingNode)Workflow()["jobs"])["report"];

    [Theory]
    [InlineData("o/r", "push", "main", true)]
    [InlineData("o/r", "workflow_run", "main", true)]
    [InlineData("o/r", "workflow_dispatch", "main", true)]
    [InlineData("evil/r", "push", "main", false)]
    [InlineData("evil/r", "workflow_run", "main", false)]
    [InlineData("evil/r", "pull_request", "main", false)]
    [InlineData("o/r", "pull_request", "main", false)]
    [InlineData("o/r", "schedule", "main", false)]
    [InlineData("o/r", "push", "feature", false)]
    public void The_job_runs_only_for_this_repositorys_own_Full_run_on_main_started_by_a_push_or_by_hand(string repo, string eventName, string branch, bool runs)
    {
        var condition = ((YamlScalarNode)Report()["if"]).Value!.Trim();
        if (condition.StartsWith("${{", StringComparison.Ordinal)) condition = condition[3..^2].Trim();

        var got = MergeRuleTests.IfExpression.Evaluate(condition, new Dictionary<string, string?>
        {
            ["github.repository"] = "o/r",
            ["github.event.workflow_run.head_repository.full_name"] = repo,
            ["github.event.workflow_run.event"] = eventName,
            ["github.event.workflow_run.head_branch"] = branch,
        });

        Assert.Equal(runs, got);
    }

    [Fact]
    public void It_watches_Full_on_main_queues_its_runs_and_holds_only_the_permissions_the_alert_needs()
    {
        var on = (YamlMappingNode)Workflow()["on"];
        var run = (YamlMappingNode)on["workflow_run"];
        var concurrency = (YamlMappingNode)Report()["concurrency"];
        var permissions = (YamlMappingNode)Report()["permissions"];

        Assert.Equal(["workflow_run"], on.Children.Keys.Select(k => k.ToString()));
        Assert.Equal(["Full"], ((YamlSequenceNode)run["workflows"]).Children.Select(c => c.ToString()));
        Assert.Equal(["main"], ((YamlSequenceNode)run["branches"]).Children.Select(c => c.ToString()));
        Assert.Equal(("full-red", "max", "false"), (concurrency["group"].ToString(), concurrency["queue"].ToString(), concurrency["cancel-in-progress"].ToString()));
        Assert.Equal(["actions: read", "contents: read", "issues: write"], permissions.Children.Select(p => $"{p.Key}: {p.Value}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_native_alert_builds_from_main_and_inherits_only_the_existing_workflow_token()
    {
        var steps = ((YamlSequenceNode)Report()["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var checkout = (YamlMappingNode)steps[0]["with"];
        Assert.Equal("false", checkout["persist-credentials"].ToString());
        Assert.Contains("tools/AgentBridge.Quality", checkout["sparse-checkout"].ToString(), StringComparison.Ordinal);
        Assert.Contains("src/AgentBridge.Transport", checkout["sparse-checkout"].ToString(), StringComparison.Ordinal);
        Assert.Contains("src/AgentBridge.App.Core", checkout["sparse-checkout"].ToString(), StringComparison.Ordinal);
        Assert.Contains(steps, step => step.Children.TryGetValue("run", out var run) &&
            run.ToString() == "dotnet build tools/AgentBridge.Quality -c Release");
        var alert = steps[^1];
        Assert.Equal("dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll full-red --run-id \"$RUN_ID\" --repository \"$REPOSITORY\"", alert["run"].ToString());
        var env = (YamlMappingNode)alert["env"];
        Assert.Equal("${{ github.token }}", env["GH_TOKEN"].ToString());
        Assert.Equal(["GH_TOKEN", "REPOSITORY", "RUN_ID"], env.Children.Keys.Select(key => key.ToString()).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(steps, step => step.Children.TryGetValue("shell", out var shell) && shell.ToString() == "pwsh");
        Assert.DoesNotContain(steps, step => step.Children.TryGetValue("uses", out var uses) &&
            (uses.ToString().StartsWith("actions/cache@", StringComparison.Ordinal) || uses.ToString().StartsWith("actions/cache/save@", StringComparison.Ordinal)));
        Assert.DoesNotContain(steps, step => step.Children.TryGetValue("with", out var settings) &&
            ((YamlMappingNode)settings).Children.TryGetValue("cache", out var cache) && cache.ToString() == "true");
    }
}

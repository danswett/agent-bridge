using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class FullTriggerAdmissionTests
{
    [Theory]
    [InlineData("workflow_run", "success", "push", "main", true)]
    [InlineData("workflow_dispatch", null, null, null, true)]
    [InlineData("workflow_run", "failure", "push", "main", true)]
    [InlineData("workflow_run", "cancelled", "push", "main", false)]
    [InlineData("workflow_run", "skipped", "push", "main", false)]
    [InlineData("workflow_run", "timed_out", "push", "main", false)]
    [InlineData("workflow_run", "neutral", "push", "main", false)]
    [InlineData("workflow_run", "success", "pull_request", "main", false)]
    [InlineData("workflow_run", "success", "push", "feature", false)]
    [InlineData("schedule", null, null, null, false)]
    public void Commit_validation_runs_only_when_FULL_has_an_eligible_FAST_trigger_or_manual_dispatch(
        string eventName, string? conclusion, string? runEvent, string? branch, bool eligible)
    {
        var path = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "full.yml");
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(path)));
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var trigger = (YamlMappingNode)((YamlMappingNode)root["jobs"])["trigger"];
        var commit = ((YamlSequenceNode)trigger["steps"]).Children.OfType<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "commit");
        var context = new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName,
            ["github.event.workflow_run.conclusion"] = conclusion,
            ["github.event.workflow_run.event"] = runEvent,
            ["github.event.workflow_run.head_branch"] = branch,
            // A red run's commit step decides whether its red is the Arm64 waiver's alone (FullWorkflowTests); here it named a commit.
            ["steps.commit.outputs.tested"] = "x",
            ["steps.newer.outputs.newest"] = "true",
        };
        bool Value(string expression)
        {
            expression = expression.Trim();
            if (expression.StartsWith("${{", StringComparison.Ordinal))
                expression = expression[3..^2].Trim();
            var value = MergeRuleTests.IfExpression.Value(expression, context);
            return value is true || value is string s && s == "true";
        }

        var condition = commit.Children.TryGetValue("if", out var guard) ? guard.ToString() : "true";
        Assert.Equal(eligible, Value(condition));
        Assert.Equal(eligible, Value(((YamlMappingNode)trigger["outputs"])["ok"].ToString()));
    }
}

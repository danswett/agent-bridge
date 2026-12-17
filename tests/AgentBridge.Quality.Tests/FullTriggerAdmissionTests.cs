using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class FullTriggerAdmissionTests
{
    [Theory]
    [InlineData("push", "refs/heads/main", true)]
    [InlineData("workflow_dispatch", "refs/heads/main", true)]
    [InlineData("push", "refs/heads/feature", false)]
    [InlineData("workflow_run", "refs/heads/main", false)]
    [InlineData("pull_request", "refs/heads/main", false)]
    [InlineData("schedule", "refs/heads/main", false)]
    public void Commit_validation_always_runs_and_FULL_admits_only_a_push_to_main_or_a_manual_dispatch(string eventName, string gitRef, bool eligible)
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
            ["github.ref"] = gitRef,
            // The commit step named a commit; it refuses every other event itself (FullWorkflowTests).
            ["steps.commit.outputs.tested"] = "x",
        };
        var expression = ((YamlMappingNode)trigger["outputs"])["ok"].ToString().Trim();
        if (expression.StartsWith("${{", StringComparison.Ordinal)) expression = expression[3..^2].Trim();
        var value = MergeRuleTests.IfExpression.Value(expression, context);

        Assert.False(commit.Children.ContainsKey("if"));
        Assert.Equal(eligible, value is true || value is string s && s == "true");
    }
}
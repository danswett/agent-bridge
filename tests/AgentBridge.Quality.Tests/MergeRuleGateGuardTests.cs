using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// Guards on the committed files, not the fixtures: auto-merge relies on a hold label landing as a
// failed merge-rule on the head, which needs both the label list and the events that re-judge it.
public class MergeRuleGateGuardTests
{
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);

    [Fact]
    public void The_merge_rule_workflow_judges_a_pull_request_again_when_a_label_or_its_head_changes()
    {
        var stream = new YamlStream();
        using (var reader = new StreamReader(Path.Combine(Root, ".github", "workflows", "merge-rule.yml")))
            stream.Load(reader);
        var on = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("on")];
        var types = ((YamlSequenceNode)((YamlMappingNode)on.Children[new YamlScalarNode("pull_request_target")])
            .Children[new YamlScalarNode("types")]).Children.Select(n => ((YamlScalarNode)n).Value).ToList();

        Assert.Contains("labeled", types);
        Assert.Contains("unlabeled", types);
        Assert.Contains("synchronize", types);
    }

    [Fact]
    public void The_committed_merge_rule_holds_on_hold_and_do_not_merge()
    {
        var config = MergeRuleConfig.Load(Path.Combine(Root, "quality", "merge-rule.yml"));

        Assert.Contains("hold", config.HoldLabels);
        Assert.Contains("do-not-merge", config.HoldLabels);
    }
}

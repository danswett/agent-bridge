using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// #7462: the merge-rule writer judges with main's own evaluator and rules, never a pull request's. Each run checks out
// only main's quality/, and its self-contained evaluator is cached per main's exact commit and those rules.
public sealed class MergeRuleEvaluatorCacheTests
{
    static List<YamlMappingNode> Steps()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        var job = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"])["evaluate"];
        return ((YamlSequenceNode)job["steps"]).Cast<YamlMappingNode>().ToList();
    }

    static string? Field(YamlMappingNode node, string key) => node.Children.TryGetValue(key, out var value) ? value.ToString() : null;

    [Fact]
    public void The_evaluator_and_its_rules_are_mains_pinned_to_its_exact_commit()
    {
        var steps = Steps();
        var checkout = steps.Single(s => Field(s, "uses")?.StartsWith("actions/checkout@", StringComparison.Ordinal) == true);
        Assert.Equal("main", checkout["with"]["ref"].ToString());
        Assert.Equal("quality", checkout["with"]["sparse-checkout"].ToString());
        Assert.Equal("false", checkout["with"]["persist-credentials"].ToString());
        var main = steps.Single(s => Field(s, "id") == "main");
        Assert.Contains("git rev-parse HEAD", Field(main, "run"), StringComparison.Ordinal);
        var cache = steps.Single(s => Field(s, "id") == "evaluator");
        var key = cache["with"]["key"].ToString();
        Assert.Contains("${{ steps.main.outputs.sha }}", key, StringComparison.Ordinal);
        Assert.Contains("hashFiles('quality/merge-rule.yml', 'quality/catalog.yml')", key, StringComparison.Ordinal);
        Assert.Equal("${{ runner.temp }}/merge-rule-evaluator", cache["with"]["path"].ToString());
        Assert.True(steps.IndexOf(checkout) < steps.IndexOf(main) && steps.IndexOf(main) < steps.IndexOf(cache));
        var build = steps.Single(s => Field(s, "name") == "Build main's evaluator");
        Assert.Contains("--self-contained", Field(build, "run"), StringComparison.Ordinal);
        Assert.Contains("-o \"$RUNNER_TEMP/merge-rule-evaluator\"", Field(build, "run"), StringComparison.Ordinal);
        Assert.True(steps.IndexOf(cache) < steps.IndexOf(build));
        var judge = steps.Single(s => Field(s, "name") == "Judge and post merge-rule");
        Assert.Contains("\"$RUNNER_TEMP/merge-rule-evaluator/agent-bridge-quality\" merge-rule", Field(judge, "run"), StringComparison.Ordinal);
        Assert.DoesNotContain(".dll merge-rule", Field(judge, "run"), StringComparison.Ordinal);
    }
}

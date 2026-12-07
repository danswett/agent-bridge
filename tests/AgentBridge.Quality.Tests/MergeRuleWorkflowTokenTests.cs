using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>
/// merge-rule.yml's evaluate job reads through the merge-rule App's token, not GITHUB_TOKEN. GITHUB_TOKEN draws on the
/// repository's small Actions bucket, and a burst of evaluations exhausted it (run 47743144237: "rate limit exceeded for
/// installation"); the App's installation has its own. The token is still minted after the build and asks only for what
/// the evaluator reads, plus the one write it makes: commit statuses.
/// </summary>
public class MergeRuleWorkflowTokenTests
{
    static YamlMappingNode Job()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        return (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"])["evaluate"];
    }

    static string Scalar(YamlNode node, string key) => ((YamlScalarNode)((YamlMappingNode)node)[key]).Value!;

    static List<YamlMappingNode> Steps() => ((YamlSequenceNode)Job()["steps"]).Children.OfType<YamlMappingNode>().ToList();

    static YamlMappingNode Mint(List<YamlMappingNode> steps) => steps.Single(s => s.Children.ContainsKey("uses")
        && Scalar(s, "uses").StartsWith("actions/create-github-app-token@", StringComparison.Ordinal));

    static YamlMappingNode Named(List<YamlMappingNode> steps, string name) => steps.Single(s => s.Children.ContainsKey("name") && Scalar(s, "name") == name);

    [Fact]
    public void The_evaluator_reads_with_the_apps_token_rather_than_github_token()
    {
        var steps = Steps();
        var env = Named(steps, "Judge and post merge-rule")["env"];
        var token = "${{ steps." + Scalar(Mint(steps), "id") + ".outputs.token }}";

        Assert.Equal(token, Scalar(env, "GH_TOKEN"));
        Assert.Equal(token, Scalar(env, "MERGE_RULE_POST_TOKEN"));
    }

    [Fact]
    public void The_apps_token_asks_only_for_the_evaluators_reads_and_posting_statuses()
    {
        var with = (YamlMappingNode)Mint(Steps())["with"];
        var asked = with.Children.Keys.Select(k => k.ToString()).Where(k => k.StartsWith("permission-", StringComparison.Ordinal))
            .ToDictionary(k => k, k => Scalar(with, k));

        Assert.Equal(new Dictionary<string, string>
        {
            ["permission-actions"] = "read",
            ["permission-checks"] = "read",
            ["permission-contents"] = "read",
            ["permission-pull-requests"] = "read",
            ["permission-statuses"] = "write",
        }, asked);
    }

    [Fact]
    public void The_apps_token_is_minted_after_the_build_and_only_the_judging_step_holds_it()
    {
        var steps = Steps();
        var mint = Mint(steps);
        var token = "steps." + Scalar(mint, "id") + ".outputs.token";

        Assert.True(steps.IndexOf(Named(steps, "Build main's evaluator")) < steps.IndexOf(mint));
        Assert.True(steps.IndexOf(Named(steps, "Restore main's built evaluator")) < steps.IndexOf(mint));
        Assert.Equal([Named(steps, "Judge and post merge-rule")], steps.Where(s => s.ToString().Contains(token, StringComparison.Ordinal)));
    }
}

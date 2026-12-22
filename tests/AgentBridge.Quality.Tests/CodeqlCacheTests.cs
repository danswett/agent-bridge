using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class CodeqlCacheTests
{
    [Theory]
    [InlineData("csharp", "push", "refs/heads/main", "full")]
    [InlineData("csharp", "push", "refs/heads/feature", "restore")]
    [InlineData("csharp", "push", "refs/tags/main", "restore")]
    [InlineData("csharp", "pull_request", "refs/pull/42/merge", "restore")]
    [InlineData("csharp", "pull_request", "refs/heads/main", "restore")]
    [InlineData("csharp", "pull_request_target", "refs/heads/main", "restore")]
    [InlineData("csharp", "schedule", "refs/heads/main", "restore")]
    [InlineData("csharp", "workflow_dispatch", "refs/heads/main", "restore")]
    [InlineData("javascript-typescript", "push", "refs/heads/main", "none")]
    [InlineData("javascript-typescript", "pull_request", "refs/pull/42/merge", "none")]
    [InlineData("actions", "push", "refs/heads/main", "none")]
    [InlineData("actions", "schedule", "refs/heads/main", "none")]
    // A pull request's one job for every language it picked.
    [InlineData("csharp,javascript-typescript,actions", "pull_request", "refs/pull/42/merge", "restore")]
    [InlineData("javascript-typescript,actions", "pull_request", "refs/pull/42/merge", "none")]
    public void Only_a_main_push_populates_CSharp_dependencies_and_other_contexts_only_restore(
        string language, string eventName, string reference, string expected)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(
            ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "codeql.yml"))));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var analyze = (YamlMappingNode)((YamlMappingNode)root["jobs"])["analyze"];
        var init = Assert.Single(((YamlSequenceNode)analyze["steps"]).Children.OfType<YamlMappingNode>(),
            step => step.Children.TryGetValue("uses", out var action)
                && action.ToString().StartsWith("github/codeql-action/init@", StringComparison.Ordinal));
        var inputs = (YamlMappingNode)init["with"];
        Assert.True(inputs.Children.TryGetValue("dependency-caching", out var cache), "CodeQL must declare dependency-caching.");
        var context = new Dictionary<string, string?>
        {
            ["matrix.language"] = language,
            ["github.event_name"] = eventName,
            ["github.ref"] = reference,
        };
        var expression = cache.ToString().Replace("${{", "", StringComparison.Ordinal).Replace("}}", "", StringComparison.Ordinal);
        Assert.Equal(expected, MergeRuleTests.IfExpression.Value(expression, context));
    }
}

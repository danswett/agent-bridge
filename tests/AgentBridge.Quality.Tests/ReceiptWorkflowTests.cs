using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

[Trait("Category", "Process")]
public sealed class ReceiptWorkflowTests
{
    [Fact]
    public void CI_runs_the_native_offline_receipt_tests_after_dotnet_setup_without_swallowing_failures()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var workflow = (YamlMappingNode)yaml.Documents[0].RootNode;
        var light = (YamlMappingNode)((YamlMappingNode)workflow["jobs"])["light-dotnet"];
        var steps = ((YamlSequenceNode)light["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var run = Assert.Single(steps, s => s.Children.TryGetValue("run", out var command) &&
            command.ToString().Contains("FullyQualifiedName~ReceiptCommandTests", StringComparison.Ordinal));
        Assert.Equal("dotnet test tests/AgentBridge.Quality.Tests -c Release --filter \"FullyQualifiedName~ReceiptCommandTests|FullyQualifiedName~ReceiptWorkflowTests\"", run["run"].ToString());
        Assert.Contains("contains(fromJSON(env.SUITES), 'post-receipt')", run["if"].ToString(), StringComparison.Ordinal);
        Assert.Contains("env.WHOLE_RING == 'true'", run["if"].ToString(), StringComparison.Ordinal);
        var setup = Assert.Single(steps, s => s.Children.TryGetValue("uses", out var action) &&
            action.ToString().StartsWith("actions/setup-dotnet@", StringComparison.Ordinal) &&
            s.Children.TryGetValue("if", out var condition) && condition.ToString().Contains("'post-receipt'", StringComparison.Ordinal));
        Assert.Contains("contains(fromJSON(env.SUITES), 'full-red-script')", setup["if"].ToString(), StringComparison.Ordinal);
        Assert.Contains("contains(fromJSON(env.SUITES), 'red-minutes')", setup["if"].ToString(), StringComparison.Ordinal);
        Assert.Equal("10.0.404", ((YamlMappingNode)setup["with"])["dotnet-version"].ToString());
        Assert.True(steps.IndexOf(setup) < steps.IndexOf(run));
        Assert.DoesNotContain("pwsh", run.ToString(), StringComparison.Ordinal);
        Assert.False(run.Children.ContainsKey("continue-on-error"));
        Assert.DoesNotContain(steps, s => s.Children.TryGetValue("run", out var command) &&
            command.ToString().Contains("quality/test-post-receipt.ps1", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(root, "quality", "post-receipt.ps1")));
        Assert.False(File.Exists(Path.Combine(root, "quality", "test-post-receipt.ps1")));
    }

    [Fact]
    public void The_catalog_selects_native_receipt_parity_for_its_command_and_tests()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));
        var suite = Assert.Single(catalog.Suites, s => s.Id == "post-receipt");
        Assert.Equal("ci.yml light-dotnet", suite.Where);
        Assert.Equal("dotnet test tests/AgentBridge.Quality.Tests -c Release --filter \"FullyQualifiedName~ReceiptCommandTests|FullyQualifiedName~ReceiptWorkflowTests\"", suite.Command);
        var selector = new Selector(catalog, ProjectGraph.Load(root));
        foreach (var path in new[] { "tools/AgentBridge.Quality/ReceiptCommand.cs",
            "tests/AgentBridge.Quality.Tests/ReceiptCommandTests.cs", "tests/AgentBridge.Quality.Tests/ReceiptWorkflowTests.cs" })
            Assert.Contains("post-receipt", Fixture.Ids(selector.Select([path], ring: 0)));
        Assert.DoesNotContain(catalog.Suites, s => s.Command?.Contains("quality/test-post-receipt.ps1", StringComparison.Ordinal) == true);
    }
}

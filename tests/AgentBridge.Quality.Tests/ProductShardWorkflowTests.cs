namespace AgentBridge.Quality.Tests;

public sealed class ProductShardWorkflowTests
{
    [Theory]
    [InlineData("shard: [1, 2, 3, 4]", "shard: [1, 2, 3]")]
    [InlineData("- { os: windows-11-arm, shard: 4 }", "- { os: windows-11-arm, shard: 1 }")]
    [InlineData("needs: [plan, product]", "needs: [product]")]
    [InlineData("product-complete:\n    needs: [plan, product]\n    if: always()", "product-complete:\n    needs: [plan, product]\n    if: success()")]
    [InlineData("run: ./quality/product-shard-gate.ps1 -Results \"$env:RUNNER_TEMP/product-results\"", "run: echo skipped")]
    [InlineData("PRODUCT_OS: ${{ needs.plan.outputs.product-os }}", "PRODUCT_OS: '[\"ubuntu-latest\"]'")]
    public void Runtime_partition_and_complete_gate_cannot_silently_drop_selected_work(string from, string to)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));
        var yaml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Empty(CiPlan.Check(catalog, yaml));
        Assert.Contains(from, yaml, StringComparison.Ordinal);
        Assert.NotEmpty(CiPlan.Check(catalog, yaml.Replace(from, to, StringComparison.Ordinal)));
    }

    [Fact]
    public void Main_green_cannot_ignore_the_product_completeness_proof()
    {
        var catalog = Fixture.Catalog();
        var graph = Fixture.Graph();
        var input = new Completeness.Inputs([], new Dictionary<string, IReadOnlyList<string>> { ["ci.yml"] = ["product-complete"] }, [], MainGreenJobs: []);
        Assert.Contains(Completeness.Check(catalog, graph, input), p => p.Kind == "main-green" && p.Message.Contains("product-complete", StringComparison.Ordinal));
    }
}

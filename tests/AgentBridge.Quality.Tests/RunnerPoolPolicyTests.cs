using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class RunnerPoolPolicyTests
{
    static string Workflow() => File.ReadAllText(Path.Combine(
        ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));
    static YamlStream Parse(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream;
    }
    static YamlMappingNode Root(YamlStream stream) => (YamlMappingNode)stream.Documents[0].RootNode;
    static YamlMappingNode Jobs(YamlStream stream) => (YamlMappingNode)Root(stream)["jobs"];
    static YamlMappingNode Pool(YamlStream stream) => (YamlMappingNode)Jobs(stream)["runner-pool"];
    static YamlMappingNode Step(YamlStream stream, int index) => (YamlMappingNode)((YamlSequenceNode)Pool(stream)["steps"])[index];
    static void Set(YamlMappingNode node, string key, YamlNode value) => node.Children[new YamlScalarNode(key)] = value;
    static string Rewrite(Action<YamlStream> edit)
    {
        var stream = Parse(Workflow());
        edit(stream);
        var writer = new StringWriter();
        stream.Save(writer, assignAnchors: false);
        return writer.ToString();
    }

    [Fact]
    public void The_repository_runner_pool_preserves_isolation_and_hosted_fallback()
        => Assert.Empty(RunnerPoolPolicy.Violations(Workflow()));

    [Theory]
    [InlineData(0, "if", "true")]
    [InlineData(1, "if", "always()")]
    [InlineData(1, "continue-on-error", "false")]
    [InlineData(1, "timeout-minutes", "20")]
    [InlineData(1, "uses", "./untrusted-token-action")]
    [InlineData(2, "if", "always()")]
    [InlineData(2, "continue-on-error", "false")]
    [InlineData(2, "timeout-minutes", "20")]
    [InlineData(2, "run", "dotnet run --project tools/untrusted")]
    public void Credential_admission_token_lifetime_and_inventory_execution_are_pinned(int step, string key, string value)
    {
        var yaml = Rewrite(s => Set(Step(s, step), key, new YamlScalarNode(value)));
        Assert.Contains(RunnerPoolPolicy.Violations(yaml), p => p.Contains("runner-pool", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("busy -eq $false", "busy -eq $true")]
    [InlineData("throw 'overlapping runner pools'", "$null")]
    [InlineData("$shards = @()", "$shards = @(1, 2, 3, 4)")]
    [InlineData("@($pages | ForEach-Object { $_.runners }).Count -ne $pages[0].total_count", "$false")]
    public void Capacity_cannot_admit_busy_overlapping_or_unreadable_inventory(string before, string after)
    {
        var yaml = Rewrite(s =>
        {
            var step = Step(s, 2);
            Assert.Contains(before, step["run"].ToString(), StringComparison.Ordinal);
            Set(step, "run", new YamlScalarNode(step["run"].ToString().Replace(before, after, StringComparison.Ordinal)));
        });
        Assert.NotEmpty(RunnerPoolPolicy.Violations(yaml));
    }

    [Theory]
    [InlineData("shards")]
    [InlineData("ubuntu-product")]
    public void A_failed_inventory_step_cannot_export_self_hosted_shards(string output)
    {
        var yaml = Rewrite(s => Set((YamlMappingNode)Pool(s)["outputs"], output,
            new YamlScalarNode("${{ steps.runner-pool.outputs." + output + " }}")));
        Assert.NotEmpty(RunnerPoolPolicy.Violations(yaml));
    }

    [Fact]
    public void The_summary_cannot_skip_failures_or_receive_the_inventory_token()
    {
        Assert.NotEmpty(RunnerPoolPolicy.Violations(Rewrite(s =>
            Set(Step(s, 3), "if", new YamlScalarNode("success()")))));
        Assert.NotEmpty(RunnerPoolPolicy.Violations(Rewrite(s =>
            Set((YamlMappingNode)Step(s, 3)["env"], "GH_TOKEN",
                new YamlScalarNode("${{ steps.pool-token.outputs.token }}")))));
    }

    [Fact]
    public void Repository_code_cannot_join_the_token_job_or_receive_its_secrets()
    {
        Assert.NotEmpty(RunnerPoolPolicy.Violations(Rewrite(s =>
            ((YamlSequenceNode)Pool(s)["steps"]).Add(new YamlMappingNode { { "run", "./repository-script" } }))));
        Assert.NotEmpty(RunnerPoolPolicy.Violations(Rewrite(s =>
            Set(Pool(s), "env", new YamlMappingNode { { "INJECT", "repository-script" } }))));
        Assert.NotEmpty(RunnerPoolPolicy.Violations(Rewrite(s =>
            Set(Pool(s), "permissions", new YamlMappingNode { { "contents", "write" } }))));
        foreach (var target in new[] { "workflow", "product" })
        {
            var yaml = Rewrite(s => Set(target == "workflow" ? Root(s) : (YamlMappingNode)Jobs(s)["product"], "env",
                new YamlMappingNode { { "KEY", "${{ secrets.AB_CI_AUTOMATION_APP_PRIVATE_KEY }}" } }));
            Assert.NotEmpty(RunnerPoolPolicy.Violations(yaml));
        }
    }

    [Theory]
    [InlineData("NODE_OPTIONS", "--import=data:text/javascript,void(0)")]
    [InlineData("BASH_ENV", "./repository-script")]
    [InlineData("APP_VERSION", "${{ github.event.pull_request.title }}")]
    public void Inherited_workflow_environment_cannot_inject_code_into_the_token_job(string key, string value)
    {
        var yaml = Rewrite(s => Set((YamlMappingNode)Root(s)["env"], key, new YamlScalarNode(value)));
        Assert.Contains(RunnerPoolPolicy.Violations(yaml), p => p.Contains("workflow env", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_or_malformed_inherited_environment_is_not_a_pass(bool malformed)
    {
        var yaml = Rewrite(s =>
        {
            if (malformed) Set(Root(s), "env", new YamlScalarNode("unexpected"));
            else Root(s).Children.Remove(new YamlScalarNode("env"));
        });
        Assert.Contains(RunnerPoolPolicy.Violations(yaml), p => p.Contains("workflow env", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("jobs: {}")]
    [InlineData("jobs: [runner-pool]")]
    [InlineData("jobs: {runner-pool: {steps: [}")]
    public void An_unreadable_or_missing_pool_is_not_a_pass(string yaml)
        => Assert.NotEmpty(RunnerPoolPolicy.Violations(yaml));

    [Fact]
    public void Comments_mapping_order_and_step_display_names_do_not_change_the_contract()
    {
        var yaml = Rewrite(s => Set(Step(s, 1), "name", new YamlScalarNode("A clearer token label")));
        Assert.Empty(RunnerPoolPolicy.Violations("# formatting is not admission\n" + yaml));
    }
}

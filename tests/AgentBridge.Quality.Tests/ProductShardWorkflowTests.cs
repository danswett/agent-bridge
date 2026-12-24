using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class ProductShardWorkflowTests
{
    [Fact]
    public void Both_shard_callers_use_native_execution_with_the_same_inputs_and_propagate_failure()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var steps = (YamlSequenceNode)yaml.Documents[0].RootNode["jobs"]["product"]["steps"];
        foreach (var (name, of) in new[] { ("dotnet test, with coverage and per-test times", "--of 4"), ("Windows product tests retry only failed cases once", "--of 9 --plan quality/test-shards-windows.json") })
        {
            var step = Assert.Single(steps.Children.Cast<YamlMappingNode>(), s => s.Children.TryGetValue("name", out var n) && n.ToString() == name);
            var command = step["run"].ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Contains($"agent-bridge-quality.dll product-test-shards --target \"$env:DOTNET_TARGET\" --shard \"$env:PRODUCT_SHARD\" {of} --filter \"$env:TEST_FILTER\"", command, StringComparison.Ordinal);
            Assert.DoesNotContain("product-test-shards.ps1", command, StringComparison.Ordinal);
            Assert.EndsWith("exit $LASTEXITCODE\n", command, StringComparison.Ordinal);
        }
    }

    // The guards run first wherever the plan puts them (no shard number), right after the build, and the main steps exclude what they ran.
    [Fact]
    public void Guard_classes_run_first_by_plan_membership_and_the_main_steps_exclude_them()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var steps = ((YamlSequenceNode)yaml.Documents[0].RootNode["jobs"]["product"]["steps"]).Children.Cast<YamlMappingNode>().ToList();
        int Index(string name) => steps.FindIndex(s => s.Children.TryGetValue("name", out var n) && n.ToString() == name);
        var first = steps[Index("Guard classes first, where this shard runs them")];
        Assert.Equal("first-classes", first["id"].ToString());
        Assert.DoesNotContain("shard", first["if"].ToString(), StringComparison.Ordinal);
        var command = first["run"].ToString();
        Assert.Contains("product-test-shards --target \"$env:DOTNET_TARGET\" --shard \"$env:PRODUCT_SHARD\" @plan --filter \"$env:TEST_FILTER\" --first-classes QuarantineTests,InjectorArchitectureTests", command, StringComparison.Ordinal);
        Assert.Contains("'--of', '4', '--plan', 'quality/test-shards.json'", command, StringComparison.Ordinal);
        Assert.Contains("'--of', '9', '--plan', 'quality/test-shards-windows.json'", command, StringComparison.Ordinal);
        Assert.True(steps.FindIndex(s => s.Children.TryGetValue("run", out var r) && r.ToString().StartsWith("dotnet build AgentBridge.slnx", StringComparison.Ordinal)) < steps.IndexOf(first));
        foreach (var name in new[] { "dotnet test, with coverage and per-test times", "Windows product tests retry only failed cases once" })
        {
            var main = steps[Index(name)];
            Assert.True(Index(name) > steps.IndexOf(first));
            // #7946 Ho9ya: a guard's failure lets the rest run, but never through a cancellation.
            Assert.StartsWith("(success() || (!cancelled() && steps.first-classes.outcome == 'failure')) && ", main["if"].ToString(), StringComparison.Ordinal);
            Assert.Equal("${{ steps.first-classes.outputs.test-filter || env.TEST_FILTER }}", main["env"]["TEST_FILTER"].ToString());
        }
    }

    // Each OS's matrix legs, its --of and its plan's shard count agree: Windows back on four shards, or a plan of another size, fails here and not as a CI run.
    [Theory]
    [InlineData("ubuntu-latest", "dotnet test, with coverage and per-test times", 4)]
    [InlineData("windows-latest", "Windows product tests retry only failed cases once", 9)]
    public void Each_OS_runs_every_shard_of_its_own_plan(string os, string stepName, int expected)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var product = (YamlMappingNode)yaml.Documents[0].RootNode["jobs"]["product"];
        var matrix = (YamlMappingNode)product["strategy"]["matrix"];
        var excluded = ((YamlSequenceNode)matrix["exclude"]).Children.Cast<YamlMappingNode>()
            .Where(e => e["os"].ToString() == os).Select(e => int.Parse(e["shard"].ToString(), System.Globalization.CultureInfo.InvariantCulture));
        var legs = ((YamlSequenceNode)matrix["shard"]).Children.Select(n => int.Parse(n.ToString(), System.Globalization.CultureInfo.InvariantCulture)).Except(excluded);
        var step = Assert.Single(((YamlSequenceNode)product["steps"]).Children.Cast<YamlMappingNode>(), s => s.Children.TryGetValue("name", out var n) && n.ToString() == stepName);
        var command = step["run"].ToString();
        var of = int.Parse(System.Text.RegularExpressions.Regex.Match(command, @"--of (\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var planFile = System.Text.RegularExpressions.Regex.Match(command, @"--plan (\S+)") is { Success: true } m ? m.Groups[1].Value : "quality/test-shards.json";
        var plan = ShardPlanFile.Parse(File.ReadAllText(Path.Combine(root, planFile)));
        Assert.Equal(expected, of);
        Assert.Equal(of, plan.Shards);
        Assert.Equal(of, CiPlan.ProductShards(os));
        Assert.Equal(Enumerable.Range(1, of), legs.Order());
    }

    // While a release of main is in flight (plan's release output), AB_CI_PR_RELEASE_MAX_PARALLEL (unset 3) replaces the PR cap.
    [Theory]
    [InlineData("pull_request", null, 7)]
    [InlineData("pull_request", "4", 4)]
    [InlineData("push", null, 13)]
    [InlineData("push", "4", 13)]
    [InlineData("workflow_dispatch", null, 13)]
    [InlineData("pull_request", null, 3, "true")]
    [InlineData("pull_request", "4", 3, "true")]
    [InlineData("pull_request", "4", 2, "true", "2")]
    [InlineData("pull_request", "4", 4, "false", "2")]
    [InlineData("pull_request", "4", 4, "", "2")]
    [InlineData("push", null, 13, "true", "2")]
    [InlineData("pull_request", "4", 13, null, null, "fixes-main")]
    [InlineData("pull_request", "4", 13, "true", "2", "fixes-main")]
    [InlineData("pull_request", "4", 13, "true", "2", "hold,fixes-main")]
    [InlineData("pull_request", "4", 4, null, null, "hold")]
    public void Only_PR_runs_limit_product_parallelism_below_the_full_matrix(string eventName, string? prCap, int expected,
        string? release = null, string? releaseCap = null, string? labels = null)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"];
        var strategy = (YamlMappingNode)((YamlMappingNode)jobs["product"])["strategy"];
        var expression = strategy["max-parallel"].ToString().Replace("${{", "", StringComparison.Ordinal).Replace("}}", "", StringComparison.Ordinal)
            .Replace("github.event.pull_request.labels.*.name", "pr_labels", StringComparison.Ordinal);
        Assert.Equal(expected, Assert.IsType<int>(MergeRuleTests.IfExpression.Value(expression, new Dictionary<string, string?> { ["github.event_name"] = eventName, ["vars.AB_CI_PR_MAX_PARALLEL"] = prCap,
            ["needs.plan.outputs.release"] = release, ["vars.AB_CI_PR_RELEASE_MAX_PARALLEL"] = releaseCap, ["pr_labels"] = labels })));
        Assert.Equal("false", strategy["fail-fast"].ToString());
    }

    [Theory]
    [InlineData("ubuntu-latest", "1", "product (ubuntu-latest, 1/4)")]
    [InlineData("ubuntu-latest", "4", "product (ubuntu-latest, 4/4)")]
    [InlineData("windows-latest", "3", "product (windows-latest, 3/9)")]
    [InlineData("windows-latest", "9", "product (windows-latest, 9/9)")]
    [InlineData("windows-11-arm", "1", "product (windows-11-arm)")]
    public void Product_names_preserve_the_skipped_family_prefix_and_exact_expanded_waiver(string os, string shard, string expected)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var name = yaml.Documents[0].RootNode["jobs"]["product"]["name"].ToString();
        Assert.StartsWith("product (${{ matrix.", name, StringComparison.Ordinal);
        var expression = name["product (${{".Length..^3];
        var value = MergeRuleTests.IfExpression.Value(expression, new Dictionary<string, string?>
        {
            ["matrix.os"] = os, ["matrix.shard"] = shard,
        });
        Assert.Equal(expected, $"product ({value})");
    }

    [Theory]
    [InlineData("shard: [5, 6, 7, 8, 9, 1, 2, 3, 4]", "shard: [5, 6, 7, 8, 9, 1]")]
    [InlineData("shard: [5, 6, 7, 8, 9, 1, 2, 3, 4]", "shard: [1, 2, 3, 4, 5, 6, 7, 8, 9]")]
    [InlineData("shard: [5, 6, 7, 8, 9, 1, 2, 3, 4]\n        os: ${{ fromJSON(needs.plan.outputs.product-os) }}", "os: ${{ fromJSON(needs.plan.outputs.product-os) }}\n        shard: [5, 6, 7, 8, 9, 1, 2, 3, 4]")]
    [InlineData("- { os: ubuntu-latest, shard: 9 }", "- { os: ubuntu-latest, shard: 4 }")]
    [InlineData("- { os: windows-11-arm, shard: 4 }", "- { os: windows-11-arm, shard: 1 }")]
    [InlineData("needs: [plan, product]", "needs: [product]")]
    [InlineData("product-complete:\n    needs: [plan, product]\n    if: always()", "product-complete:\n    needs: [plan, product]\n    if: success()")]
    [InlineData("run: dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll product-shard-gate --results \"$RUNNER_TEMP/product-results\"", "run: echo skipped")]
    [InlineData("- run: dotnet build tools/AgentBridge.Quality -c Release\n", "- run: echo skipped\n")]
    [InlineData("- run: dotnet build tools/AgentBridge.Quality -c Release\n", "- if: success()\n        run: dotnet build tools/AgentBridge.Quality -c Release\n")]
    [InlineData("- run: dotnet build tools/AgentBridge.Quality -c Release\n", "- continue-on-error: true\n        run: dotnet build tools/AgentBridge.Quality -c Release\n")]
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

    [Fact]
    public void Product_evidence_includes_build_server_cleanup_failures()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"];
        var steps = ((YamlSequenceNode)((YamlMappingNode)jobs["product"])["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var record = Assert.Single(steps, s => s.Children.TryGetValue("name", out var name) && name.ToString() == "Stop build servers and record this product leg");
        Assert.Equal("always()", record["if"].ToString());
        Assert.Equal("${{ job.status }}", ((YamlMappingNode)record["env"])["PRODUCT_STATUS"].ToString());
        Assert.StartsWith("dotnet build-server shutdown", record["run"].ToString(), StringComparison.Ordinal);
        Assert.Contains("$shutdown = $LASTEXITCODE", record["run"].ToString(), StringComparison.Ordinal);
        Assert.Contains("status = $(if ($shutdown) { 'failure' } else { $env:PRODUCT_STATUS })", record["run"].ToString(), StringComparison.Ordinal);
        Assert.Contains("ConvertTo-Json | Set-Content \"$out/result.json\"", record["run"].ToString(), StringComparison.Ordinal);
        Assert.EndsWith("exit $shutdown\n", record["run"].ToString().Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
    }
}

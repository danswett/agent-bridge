using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class CiMainPathTests
{
    static string Workflow => File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));

    static YamlMappingNode Jobs(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
    }

    // #6331 R6: light is three parallel jobs, each setting up only what its checks need, and together they still run every suite light ran.
    [Theory]
    [InlineData("light-node", "actions/setup-node@", "a11y-contrast ci-gate connector-conformance design-gen mcp-server playwright-apt")]
    [InlineData("light-dotnet", "actions/setup-dotnet@", "app-installer-input full-red-script halts-upload-test lab-nightly lab-release-verify lab-scripts merge-rule-sweep post-receipt product-crash-diagnostics product-test-retry pwa-site-csp red-minutes")]
    [InlineData("light-pwa", "actions/setup-node@", "docs-links epic-dashboard-unit pwa-site-csp pwa-unit")]
    public void Light_is_split_by_setup_and_still_runs_every_light_suite(string id, string setup, string suites)
    {
        var jobs = Jobs(Workflow);
        Assert.False(jobs.Children.ContainsKey("light"));
        var job = (YamlMappingNode)jobs[id];
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToList();
        Assert.Equal("ubuntu-latest", job["runs-on"].ToString());
        Assert.Equal($"needs.plan.outputs.whole-ring == 'true' || needs.plan.outputs.{id} == 'true'", job["if"].ToString());
        var uses = steps.Where(s => s.Children.ContainsKey("uses")).Select(s => s["uses"].ToString()).ToList();
        Assert.Contains(uses, u => u.StartsWith(setup, StringComparison.Ordinal));
        Assert.DoesNotContain(uses, u => u.StartsWith(setup == "actions/setup-node@" ? "actions/setup-dotnet@" : "actions/setup-node@", StringComparison.Ordinal));
        var tested = steps.Where(s => s.Children.ContainsKey("if"))
            .SelectMany(s => System.Text.RegularExpressions.Regex.Matches(s["if"].ToString(), @"env\.SUITES\), '([^']+)'").Select(m => m.Groups[1].Value));
        Assert.Equal(suites, string.Join(' ', tested.Distinct().Order(StringComparer.Ordinal)));
    }

    static string[] Needs(YamlMappingNode job) => job["needs"] is YamlSequenceNode list
        ? list.Children.Select(n => n.ToString()).Order(StringComparer.Ordinal).ToArray()
        : [job["needs"].ToString()];

    [Fact]
    public void Published_and_installed_checks_share_one_pack_without_waiting_for_each_other()
    {
        var jobs = Jobs(Workflow);
        var pack = (YamlMappingNode)jobs["app-pack"];
        var app = (YamlMappingNode)jobs["app"];
        var installer = (YamlMappingNode)jobs["app-installer"];
        Assert.Equal(["plan"], Needs(pack));
        Assert.Equal(["app-pack", "app-shards", "plan"], Needs(app));
        Assert.Equal(["app-pack", "plan"], Needs(installer));
        Assert.Equal("!cancelled() && (needs.plan.outputs.app == 'true')", app["if"].ToString());
        var packSteps = ((YamlSequenceNode)pack["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var testSteps = ((YamlSequenceNode)app["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        Assert.DoesNotContain(packSteps, step => step.Children.TryGetValue("id", out var id) && id.ToString() == "selftest");
        var upload = Assert.Single(packSteps, step => step.Children.TryGetValue("with", out var options) && options is YamlMappingNode with &&
            with.Children.TryGetValue("name", out var name) && name.ToString() == "${{ matrix.artifact }}-publish-${{ env.APP_VERSION }}");
        Assert.False(upload.Children.ContainsKey("if"));
        foreach (var job in new[] { pack, app, installer })
            Assert.All(((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>()
                .Where(step => step.Children.TryGetValue("uses", out var uses) && uses.ToString().StartsWith("actions/upload-artifact@", StringComparison.Ordinal)),
                step => Assert.Equal("true", step["with"]["overwrite"].ToString()));
        var download = Assert.Single(testSteps, step =>
            step.Children.TryGetValue("uses", out var uses) && uses.ToString().StartsWith("actions/download-artifact@", StringComparison.Ordinal)
            && ((YamlMappingNode)step["with"]).Children.ContainsKey("name"));
        var input = (YamlMappingNode)download["with"];
        Assert.Equal("${{ matrix.artifact }}-publish-${{ env.APP_VERSION }}", input["name"].ToString());
        Assert.Equal("${{ matrix.out }}/publish", input["path"].ToString());
        Assert.False(input.Children.ContainsKey("run-id"));
        Assert.DoesNotContain(testSteps, step => step.Children.TryGetValue("run", out var run) &&
            (run.ToString().Contains("pack-app.ps1", StringComparison.Ordinal) || run.ToString().Contains("dotnet publish", StringComparison.Ordinal)));
    }

    [Fact]
    public void Published_checks_use_isolated_shadow_shards_and_compare_same_run_sanitized_evidence()
    {
        var jobs = Jobs(Workflow);
        var shards = (YamlMappingNode)jobs["app-shards"];
        Assert.Equal(["app-pack", "plan"], Needs(shards));
        Assert.Equal("!cancelled() && needs.app-pack.result == 'success' && needs.plan.outputs.app == 'true' && (vars.AB_CI_APP_SHARDS_SHADOW == 'true' || vars.AB_CI_APP_X64_SHARDED == 'true')", shards["if"].ToString());
        // Promoted (slice 6b) the shards decide app (win-x64); otherwise they stay a nonblocking shadow.
        Assert.Equal("${{ vars.AB_CI_APP_X64_SHARDED != 'true' }}", shards["continue-on-error"].ToString());
        var matrix = (YamlMappingNode)shards["strategy"]["matrix"];
        Assert.Equal(["1", "2", "3"], ((YamlSequenceNode)matrix["shard"]).Children.Select(s => s.ToString()));
        Assert.Equal(["win-x64"], ((YamlSequenceNode)matrix["runtime"]).Children.Select(s => s.ToString()));
        var leg = Assert.IsType<YamlMappingNode>(Assert.Single(((YamlSequenceNode)matrix["include"]).Children));
        Assert.Equal("windows-latest", leg["runner"].ToString());
        Assert.Equal(["win-x64"], ((YamlSequenceNode)jobs["app-shards-join"]["strategy"]["matrix"]["runtime"]).Children.Select(s => s.ToString()));
        Assert.DoesNotContain(shards.AllNodes.OfType<YamlScalarNode>(), n => n.Value!.Contains("arm64", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("${{ matrix.runner }}", shards["runs-on"].ToString());
        var steps = ((YamlSequenceNode)shards["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        Assert.All(steps, s => Assert.Contains(s["continue-on-error"].ToString(), new[] { "true", "${{ vars.AB_CI_APP_X64_SHARDED != 'true' }}" }));
        Assert.Equal("${{ vars.AB_CI_APP_X64_SHARDED != 'true' }}", steps.Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "selftest")["continue-on-error"].ToString());
        Assert.All(steps.Take(4), s => Assert.True(s.Children.ContainsKey("id")));
        var source = Assert.Single(steps, s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/download-artifact@", StringComparison.Ordinal));
        Assert.Equal("${{ matrix.artifact }}-publish-${{ env.APP_VERSION }}", source["with"]["name"].ToString());
        Assert.False(((YamlMappingNode)source["with"]).Children.ContainsKey("run-id"));
        var test = Assert.Single(steps, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "selftest");
        Assert.Equal("steps.prepared.outputs.ready == 'true'", test["if"].ToString());
        Assert.Contains("-Shard '${{ matrix.shard }}/3'", test["run"].ToString());
        Assert.DoesNotContain(steps, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "selftest-retry");
        var stage = Assert.Single(steps, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "stage-shard");
        Assert.Equal("!cancelled() && steps.selftest.outcome == 'success'", stage["if"].ToString());
        Assert.Contains("--stage-out", stage["run"].ToString());
        var upload = Assert.Single(steps, s => s.Children.TryGetValue("with", out var value) &&
            value is YamlMappingNode options && options.Children.TryGetValue("name", out var name) &&
            name.ToString() == "app-shard-${{ github.run_attempt }}-${{ matrix.runtime }}-${{ matrix.shard }}");
        Assert.Equal("steps.stage-shard.outcome == 'success'", upload["if"].ToString());
        Assert.Equal("${{ runner.temp }}/shard-${{ matrix.shard }}.json", upload["with"]["path"].ToString());
        var app = (YamlMappingNode)jobs["app"];
        Assert.Equal(["app-pack", "app-shards", "plan"], Needs(app));
        // Promoted, app (win-x64) runs no self-test of its own: it joins this attempt's three shard results on Linux.
        Assert.Equal("${{ matrix.runtime == 'win-x64' && vars.AB_CI_APP_X64_SHARDED == 'true' && 'ubuntu-latest' || matrix.runner }}", app["runs-on"].ToString());
        Assert.Equal("${{ matrix.runtime == 'win-x64' && vars.AB_CI_APP_X64_SHARDED == 'true' }}", app["env"]["SHARDED"].ToString());
        var appSteps = ((YamlSequenceNode)app["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var shardResults = Assert.Single(appSteps, s => s.Children.TryGetValue("with", out var with) && ((YamlMappingNode)with).Children.ContainsKey("pattern"));
        Assert.Equal("env.SHARDED == 'true'", shardResults["if"].ToString());
        // Every attempt's results: a re-run of app alone still finds its succeeded shards'; the join takes each shard's latest.
        Assert.Equal("app-shard-*-${{ matrix.runtime }}-*", shardResults["with"]["pattern"].ToString());
        Assert.False(((YamlMappingNode)shardResults["with"]).Children.ContainsKey("merge-multiple"));
        var joined = Assert.Single(appSteps, s => s.Children.TryGetValue("run", out var run) && run.ToString().Contains("app-self-test-join --count 3", StringComparison.Ordinal));
        Assert.Equal("env.SHARDED == 'true'", joined["if"].ToString());
        Assert.False(joined.Children.ContainsKey("continue-on-error"));
        Assert.Equal("${{ needs.app-shards.result }}", joined["env"]["SHARDS"].ToString());
        Assert.Contains("if ($env:SHARDS -ne 'success')", joined["run"].ToString(), StringComparison.Ordinal);
        Assert.Equal("env.SHARDED != 'true'", appSteps.Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "selftest")["if"].ToString());
        Assert.Contains(((YamlSequenceNode)app["steps"]).Children.Cast<YamlMappingNode>(), s =>
            s.Children.TryGetValue("run", out var run) && run.ToString().StartsWith("./build/app-ci-self-test.ps1 ", StringComparison.Ordinal));
        var comparison = (YamlMappingNode)jobs["app-shards-join"];
        Assert.Equal(["app", "app-shards"], Needs(comparison));
        Assert.Equal("true", comparison["continue-on-error"].ToString());
        var joinSteps = ((YamlSequenceNode)comparison["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        Assert.All(joinSteps, s => Assert.Contains(s["continue-on-error"].ToString(), new[] { "true", "${{ vars.AB_CI_APP_X64_SHARDED != 'true' }}" }));
        Assert.Contains("vars.AB_CI_APP_X64_SHARDED != 'true'", comparison["if"].ToString());
        Assert.All(joinSteps.Take(5), s => Assert.True(s.Children.ContainsKey("id")));
        var download = Assert.Single(joinSteps, s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/download-artifact@", StringComparison.Ordinal) &&
            ((YamlMappingNode)s["with"]).Children.ContainsKey("pattern"));
        Assert.Equal("app-shard-${{ github.run_attempt }}-${{ matrix.runtime }}-*", download["with"]["pattern"].ToString());
        Assert.False(((YamlMappingNode)download["with"]).Children.ContainsKey("run-id"));
        var join = Assert.Single(joinSteps, s => s.Children.TryGetValue("run", out var run) &&
            run.ToString().Contains("app-self-test-join", StringComparison.Ordinal));
        Assert.Equal("!cancelled() && !contains(steps.*.outcome, 'failure')", join["if"].ToString());
        Assert.Contains("--count 3", join["run"].ToString());
        Assert.Contains("--count 1", join["run"].ToString());
        Assert.Contains("if ($LASTEXITCODE) { exit $LASTEXITCODE }", join["run"].ToString());
        foreach (var index in Enumerable.Range(1, 3)) Assert.Contains($"shard-{index}.json", join["run"].ToString());
        Assert.Equal("compare", join["id"].ToString());
        var incomplete = Assert.Single(joinSteps, s => s.Children.TryGetValue("name", out var name) && name.ToString() == "Record an incomplete shadow comparison");
        Assert.Equal("!cancelled() && steps.compare.outcome != 'success'", incomplete["if"].ToString());
        Assert.Contains("does not count toward promotion", incomplete["run"].ToString());
        Assert.Contains("Add-Content $env:GITHUB_STEP_SUMMARY", incomplete["run"].ToString());
    }

    [Fact]
    public void Main_quality_finishes_without_packaging_but_PRs_and_releases_keep_both_gates()
    {
        var jobs = Jobs(Workflow);
        var quality = (YamlMappingNode)jobs["quality-gate"];
        Assert.Equal(["ha-integration", "light-dotnet", "light-node", "light-pwa", "plan", "product", "product-complete", "runner-pool"], Needs(quality));
        var app = (YamlMappingNode)jobs["app-gate"];
        Assert.Equal(["app", "app-installer", "app-pack", "plan"], Needs(app));
        Assert.Equal("always()", quality["if"].ToString());
        Assert.Equal("always()", app["if"].ToString());
        Assert.Equal("${{ github.event.pull_request.draft && 'quality-gate (fast ring)' || 'quality-gate' }}", quality["name"].ToString());
        Assert.Equal(quality["steps"], app["steps"]);
        var publish = (YamlMappingNode)jobs["publish-gate"];
        Assert.Equal(["app-gate", "quality-gate"], Needs(publish));
        Assert.Contains("&& needs.app-gate.result == 'success' && needs.app-gate.outputs.app == 'success'", publish["if"].ToString());
    }

    const string Gated = "${{ vars.AB_CI_APP_X64_SHARDED != 'true' }}";

    [Theory]
    [InlineData("app-shards", "    ", Gated, "stay nonblocking")]
    [InlineData("app-shards-join", "    ", "true", "stay nonblocking")]
    [InlineData("app-shards", "        ", Gated, "handle failures at step level")]
    [InlineData("app-shards-join", "        ", "true", "handle failures at step level")]
    public void Shadow_jobs_cannot_be_promoted_without_updating_the_parity_contract(string id, string indent, string value, string message)
    {
        var yaml = Workflow.ReplaceLineEndings("\n");
        var declaration = indent + "continue-on-error: " + value;
        var at = yaml.IndexOf(declaration, yaml.IndexOf($"\n  {id}:\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(at >= 0);
        yaml = yaml.Remove(at, declaration.Length).Insert(at, indent + "continue-on-error: false");
        var catalog = Catalog.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "catalog.yml"));
        Assert.Contains(CiPlan.Check(catalog, yaml), p => p.Message.Contains($"{id} must {message}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("needs.app-pack.result == 'success' && needs.plan.outputs.app == 'true'", "needs.app-pack.result == 'success'")]
    [InlineData("needs: [plan, app-pack, app, app-installer]", "needs: [plan, app-pack, app]")]
    [InlineData("needs: [plan, app-pack, app, app-installer]", "needs: [plan, app, app-installer]")]
    [InlineData("needs: [plan, app-pack, app, app-installer]", "needs: [plan, app-pack, app-installer]")]
    [InlineData("needs: [quality-gate, app-gate]", "needs: [quality-gate]")]
    [InlineData("needs.app-gate.result == 'success'", "needs.app-gate.result != 'failure'")]
    [InlineData("needs.app-gate.outputs.app == 'success'", "needs.app-gate.outputs.app != 'failure'")]
    [InlineData("app: ${{ steps.app.outputs.result }}", "app: success")]
    [InlineData("needs: [plan, app-pack, app, app-installer]", "needs: [plan, app-pack, app, app-installer]\n    continue-on-error: true")]
    [InlineData("steps: *check-gate-steps", "steps: [{run: 'echo success'}]")]
    [InlineData("needs: [plan, app-pack, app, app-installer]\n    if: always()", "needs: [plan, app-pack, app, app-installer]\n    if: success()")]
    public void A_split_gate_cannot_drop_installer_evidence_or_release_prerequisites(string from, string to)
    {
        var yaml = Workflow.ReplaceLineEndings("\n");
        Assert.Contains(from, yaml);
        var catalog = Catalog.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "catalog.yml"));
        Assert.NotEmpty(CiPlan.Check(catalog, yaml.Replace(from, to, StringComparison.Ordinal)));
    }
}

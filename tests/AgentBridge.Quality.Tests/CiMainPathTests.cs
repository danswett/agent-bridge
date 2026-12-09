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

    static string[] Needs(YamlMappingNode job) => job["needs"] is YamlSequenceNode list
        ? list.Children.Select(n => n.ToString()).Order(StringComparer.Ordinal).ToArray()
        : [job["needs"].ToString()];

    [Theory, Trait("Category", "Process")]
    [InlineData("false", "skipped", "success", "")]
    [InlineData("true", "skipped", "success", "app-pack (skipped)")]
    [InlineData("true", "success", "success", "")]
    [InlineData("false", "skipped", "skipped", "light (skipped)")]
    public async Task Whole_ring_gate_requires_the_package_producer_only_when_selected(string selected, string result, string ordinaryResult, string expected)
    {
        var steps = (YamlSequenceNode)((YamlMappingNode)Jobs(Workflow)["app-gate"])["steps"];
        var run = steps.Children.Cast<YamlMappingNode>()
            .Select(step => step.Children.TryGetValue("run", out var command) ? command.ToString() : "")
            .Single(command => command.Contains("missing=$(echo", StringComparison.Ordinal));
        var query = System.Text.RegularExpressions.Regex.Match(run, """missing=.*?--arg off "\$PR_OFF" '(.*?)'\)""",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(query.Success);
        var start = new System.Diagnostics.ProcessStartInfo("jq", ["-r", "--arg", "off", "", query.Groups[1].Value])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteLineAsync($$$"""
            {"plan":{"result":"success","outputs":{"whole-ring":"true","app-pack":"{{{selected}}}","app":"false","app-installer":"false","light":"false"}},
             "app-pack":{"result":"{{{result}}}"},"app":{"result":"skipped"},"app-installer":{"result":"skipped"},"light":{"result":"{{{ordinaryResult}}}"}}
            """);
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await error);
        Assert.Equal(expected, (await output).Trim());
    }

    [Fact]
    public void Published_and_installed_checks_share_one_pack_without_waiting_for_each_other()
    {
        var jobs = Jobs(Workflow);
        Assert.True(jobs.Children.ContainsKey("app-pack"), "Packaging must finish before either independent self-test starts.");
        var pack = (YamlMappingNode)jobs["app-pack"];
        var app = (YamlMappingNode)jobs["app"];
        var installer = (YamlMappingNode)jobs["app-installer"];
        Assert.Equal(["plan"], Needs(pack));
        Assert.Equal(["app-pack", "plan"], Needs(app));
        Assert.Equal(["app-pack", "plan"], Needs(installer));
        Assert.Equal(["app", "app-installer", "app-pack", "plan"], Needs((YamlMappingNode)jobs["app-gate"]));
        Assert.Equal("!cancelled() && (needs.plan.outputs.app == 'true')", app["if"].ToString());
        var packSteps = ((YamlSequenceNode)pack["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var testSteps = ((YamlSequenceNode)app["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        Assert.DoesNotContain(packSteps, step => step.Children.TryGetValue("id", out var id) && id.ToString() == "selftest");
        var upload = Assert.Single(packSteps, step =>
            step.Children.TryGetValue("with", out var options) && options is YamlMappingNode with &&
            with.Children.TryGetValue("name", out var name) && name.ToString() == "${{ matrix.artifact }}-publish-${{ env.APP_VERSION }}");
        Assert.False(upload.Children.ContainsKey("if"));
        var download = Assert.Single(testSteps, step =>
            step.Children.TryGetValue("uses", out var uses) && uses.ToString().StartsWith("actions/download-artifact@", StringComparison.Ordinal));
        var input = (YamlMappingNode)download["with"];
        Assert.Equal("${{ matrix.artifact }}-publish-${{ env.APP_VERSION }}", input["name"].ToString());
        Assert.Equal("${{ matrix.out }}/publish", input["path"].ToString());
        Assert.False(input.Children.ContainsKey("run-id"));
        Assert.DoesNotContain(testSteps, step => step.Children.TryGetValue("run", out var run) &&
            (run.ToString().Contains("pack-app.ps1", StringComparison.Ordinal) || run.ToString().Contains("dotnet publish", StringComparison.Ordinal)));
    }

    [Fact]
    public void Main_quality_finishes_without_packaging_but_PRs_and_releases_keep_both_gates()
    {
        var jobs = Jobs(Workflow);
        var quality = (YamlMappingNode)jobs["quality-gate"];
        Assert.Equal(["ha-integration", "light", "plan", "product", "product-complete", "runner-pool"], Needs(quality));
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

    [Theory]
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

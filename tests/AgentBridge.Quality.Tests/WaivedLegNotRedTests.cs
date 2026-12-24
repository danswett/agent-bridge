using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// A waived leg doesn't paint a shipped release red (docs/design/validation-rings-and-release-train.md §3.10). Dec 16: the train's
// run 49833308434 published v0.1.14443 and is red, on product (windows-11-arm) alone, a leg both gates waive (#2454). ci.yml's own
// text is read here, so a change to the non-fatal condition, or to what any gate needs, fails a test that names it.
public class WaivedLegNotRedTests
{
    const string NonFatal = "matrix.os == 'windows-11-arm' && github.event_name == 'workflow_dispatch'";

    static YamlMappingNode Ci()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    static YamlMappingNode Job(string id) => (YamlMappingNode)((YamlMappingNode)Ci()["jobs"])[id];
    static List<YamlMappingNode> Steps(string id) => ((YamlSequenceNode)Job(id)["steps"]).Children.Cast<YamlMappingNode>().ToList();
    static string Name(YamlMappingNode step) => step.Children.TryGetValue(new YamlScalarNode("name"), out var name) ? name.ToString() : "";
    static string Inner(string expression) => Regex.Match(expression, @"\A\$\{\{(.*)\}\}\z", RegexOptions.Singleline).Groups[1].Value.Trim();

    [Theory]
    [InlineData("workflow_dispatch", "windows-11-arm", true)]
    [InlineData("workflow_dispatch", "windows-latest", false)]
    [InlineData("workflow_dispatch", "ubuntu-latest", false)]
    [InlineData("schedule", "windows-11-arm", false)]
    [InlineData("push", "windows-11-arm", false)]
    [InlineData("pull_request", "windows-11-arm", false)]
    [InlineData("pull_request", "windows-latest", false)]
    public void Only_the_waived_Arm64_product_leg_of_a_release_dispatch_may_fail_without_failing_the_run(string name, string os, bool nonFatal)
    {
        var context = new Dictionary<string, string?> { ["github.event_name"] = name, ["matrix.os"] = os, ["failure"] = "true" };
        var product = Job("product");
        Assert.Equal("${{ " + NonFatal + " }}", product["continue-on-error"].ToString());
        Assert.Equal(nonFatal, MergeRuleTests.IfExpression.Evaluate(Inner(product["continue-on-error"].ToString()), context));
        // The leg is one the gates waive, under the name they waive it by.
        Assert.Contains("product (windows-11-arm)", Arm64Waiver.Waivable);
        Assert.StartsWith("product (${{ matrix.os == 'windows-11-arm' && 'windows-11-arm' ||", product["name"].ToString(), StringComparison.Ordinal);

        // It is reported where it no longer fails the run: a warning and a summary line, under the same condition and only after a failure.
        var steps = Steps("product");
        var said = steps.FindIndex(s => Name(s).StartsWith("The waived Arm64 leg failed", StringComparison.Ordinal));
        Assert.Equal("failure() && " + NonFatal, steps[said]["if"].ToString());
        Assert.Equal(nonFatal, MergeRuleTests.IfExpression.Evaluate(steps[said]["if"].ToString(), context));
        Assert.False(MergeRuleTests.IfExpression.Evaluate(steps[said]["if"].ToString(), new Dictionary<string, string?>(context) { ["failure"] = "false" }));
        Assert.False(steps[said].Children.ContainsKey("continue-on-error"));
        Assert.Contains("\"::warning title=waived leg failed::$said\"", steps[said]["run"].ToString(), StringComparison.Ordinal);
        Assert.Contains("Add-Content $env:GITHUB_STEP_SUMMARY", steps[said]["run"].ToString(), StringComparison.Ordinal);
        // The leg's recorded result is still its real one: the record step follows, always, from job.status.
        Assert.Equal("Stop build servers and record this product leg", Name(steps[said + 1]));
        Assert.Equal("${{ job.status }}", ((YamlMappingNode)steps[said + 1]["env"])["PRODUCT_STATUS"].ToString());
        // The shard gate is told under the same event, so it takes "success" for a failed Arm64 leg nowhere else.
        Assert.Equal("${{ github.event_name == 'workflow_dispatch' }}", ((YamlMappingNode)Job("product-complete")["env"])["PRODUCT_ARM_NONFATAL"].ToString());
    }

    // Nothing else became non-fatal, and no gate asks for less: each one's needs and condition, exactly as they were.
    [Fact]
    public void No_other_job_may_fail_quietly_and_every_gate_needs_what_it_needed()
    {
        var jobs = (YamlMappingNode)Ci()["jobs"];
        Assert.Equal(["coalesce:true", "product:${{ " + NonFatal + " }}", "app-shards:true", "app-shards-join:true"],
            jobs.Children.Where(j => ((YamlMappingNode)j.Value).Children.ContainsKey("continue-on-error"))
                .Select(j => $"{j.Key}:{((YamlMappingNode)j.Value)["continue-on-error"]}"));
        string Needs(string id) => Job(id)["needs"] is YamlSequenceNode list ? string.Join(",", list.Children) : Job(id)["needs"].ToString();
        string If(string id) => Regex.Replace(Job(id)["if"].ToString(), @"\s+", " ").Trim();
        const string Publishes = "github.event_name != 'pull_request' && github.event_name != 'schedule' && !(github.event_name == 'workflow_dispatch' && !inputs.critical-release && inputs.release != 'dev' && inputs.release != 'train')";
        Assert.Equal(("plan,product", "always()"), (Needs("product-complete"), If("product-complete")));
        Assert.Equal(("plan,runner-pool,product,product-complete,ha-integration,light-node,light-dotnet,light-pwa", "always()"), (Needs("quality-gate"), If("quality-gate")));
        Assert.Equal(("plan,app-pack,app,app-installer", "always()"), (Needs("app-gate"), If("app-gate")));
        Assert.Equal(("quality-gate,app-gate", "!cancelled() && " + Publishes + " && !(github.event_name == 'push' && vars.AB_CI_RELEASE_TRAIN == 'true') && github.ref == 'refs/heads/main' && github.repository == 'danswett/agent-bridge' && needs.quality-gate.result == 'success' && needs.app-gate.result == 'success' && needs.app-gate.outputs.app == 'success'"),
            (Needs("publish-gate"), If("publish-gate")));
        Assert.Equal(("publish-gate", "${{ !cancelled() && needs.publish-gate.result == 'success' }}"), (Needs("sign"), If("sign")));
        Assert.Equal(("publish-gate,sign", "${{ !cancelled() && needs.publish-gate.result == 'success' && needs.sign.result == 'success' }}"), (Needs("publish"), If("publish")));
        Assert.Equal(("publish-gate,publish", "${{ !cancelled() && needs.publish.outputs.published == 'true' }}"), (Needs("attest"), If("attest")));
        // Both gates run the same steps, and the step that reads the run's raw jobs still runs on any failed need.
        Assert.Same(((YamlMappingNode)jobs["quality-gate"])["steps"], ((YamlMappingNode)jobs["app-gate"])["steps"]);
        Assert.Equal("${{ contains(needs.*.result, 'failure') }}", Steps("quality-gate").Single(s => Name(s).StartsWith("Waive the failed win-arm64 legs", StringComparison.Ordinal))["if"].ToString());
    }

    // The shard gate, on the evidence each leg uploaded: with the Arm64 leg non-fatal GitHub may call product a success, and that
    // is accepted only for a failed Arm64 leg, only when told so, and never for anything the waiver doesn't cover.
    [Theory]
    [InlineData("windows-11-arm", "failure", "success", "true", 0)]
    [InlineData("windows-11-arm", "failure", "failure", "true", 0)]
    [InlineData("windows-11-arm", "failure", "success", "", 1)]
    [InlineData("windows-11-arm", "failure", "success", "false", 1)]
    [InlineData("windows-11-arm", "cancelled", "success", "true", 1)]
    [InlineData("windows-latest", "failure", "success", "true", 1)]
    [InlineData("ubuntu-latest", "failure", "failure", "true", 1)]
    [InlineData("", "", "failure", "true", 1)]
    [InlineData("", "", "success", "true", 0)]
    public void The_shard_gate_takes_a_failed_Arm64_leg_as_success_only_when_that_leg_is_non_fatal(string failedOs, string status, string result, string nonFatal, int exit)
    {
        var env = new Dictionary<string, string?>
        {
            ["PLAN_RESULT"] = "success", ["PRODUCT_SELECTED"] = "true", ["WHOLE_RING"] = "true", ["PRODUCT_RESULT"] = result,
            ["PRODUCT_OS"] = "[\"ubuntu-latest\",\"windows-latest\",\"windows-11-arm\"]", ["PRODUCT_ARM_NONFATAL"] = nonFatal.Length > 0 ? nonFatal : null,
            ["GITHUB_SHA"] = new string('a', 40), ["GITHUB_RUN_ID"] = "123", ["GITHUB_RUN_ATTEMPT"] = "1",
        };
        var folder = Fixture.ScratchFolder();
        try
        {
            foreach (var (os, shards) in new[] { ("ubuntu-latest", 4), ("windows-latest", 9), ("windows-11-arm", 1) })
                foreach (var shard in Enumerable.Range(1, shards))
                    File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(folder, $"{os}-{shard}")).FullName, "result.json"), JsonSerializer.Serialize(
                        new { os, shard, status = os == failedOs && shard == 1 ? status : "success", sha = env["GITHUB_SHA"], run = "123", attempt = 1 }));
            using var output = new StringWriter();
            Assert.Equal(exit, ProductShardGateCommand.Run(["--results", folder], output, key => env.GetValueOrDefault(key)));
        }
        finally { Fixture.Delete(folder); }
    }
}
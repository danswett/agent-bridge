using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// One release at a time (docs/design/validation-rings-and-release-train.md §3.10). Dec 16: run 49925559263's re-run ran beside run
// 49935890097, a newer commit's release, and published nothing (109 minutes in all); Dec 17: run 50029815534 was a second dispatch
// of the same commit. ci.yml's own text is read here, so a change to any of these rules fails a test that names it.
public class ReleaseOneAtATimeTests
{
    // The workflow's concurrency as it was before release dispatches shared a group: what a pull request and a main push must still get.
    const string Before = "format('{0}-{1}', github.workflow, github.event_name == 'pull_request' && format('pr-{0}', github.event.pull_request.number) || github.run_id)";
    const string ReleaseClause = "github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && (inputs.critical-release || inputs.release == 'dev' || inputs.release == 'train') && 'release' || ";
    // Main's lanes (AB_CI_MAIN_LANES, Dec 18), added after the release clause; off unless that variable is 2 or 3.
    const string LaneClause = "github.ref == 'refs/heads/main' && github.event_name == 'push' && github.run_attempt == '1' && (vars.AB_CI_MAIN_LANES == '2' && ((endsWith(github.run_number, '1') || endsWith(github.run_number, '3') || endsWith(github.run_number, '5') || endsWith(github.run_number, '7') || endsWith(github.run_number, '9')) && 'main-b' || 'main-a') || vars.AB_CI_MAIN_LANES == '3' && ((endsWith(github.run_number, '0') || endsWith(github.run_number, '1') || endsWith(github.run_number, '2') || endsWith(github.run_number, '3')) && 'main-a' || (endsWith(github.run_number, '4') || endsWith(github.run_number, '5') || endsWith(github.run_number, '6')) && 'main-b' || 'main-c')) || ";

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
    static string Group(Dictionary<string, string?> context) =>
        Convert.ToString(MergeRuleTests.IfExpression.Value(Inner(((YamlMappingNode)Ci()["concurrency"])["group"].ToString()), context))!;

    // GitHub gives a dispatch's boolean input as a boolean; the evaluator's values are strings, so false is a value that isn't there.
    static Dictionary<string, string?> Dispatch(string reference, bool critical, string release, string run = "700") => new()
    {
        ["github.workflow"] = "CI", ["github.event_name"] = "workflow_dispatch", ["github.ref"] = reference, ["github.run_id"] = run,
        ["github.sha"] = new string('a', 40), ["inputs.critical-release"] = critical ? "true" : null, ["inputs.release"] = release,
    };

    [Theory]
    [InlineData(true, "none")]
    [InlineData(false, "dev")]
    [InlineData(false, "train")]
    [InlineData(true, "dev")] // two releases in one dispatch: plan refuses it, and until then it is named a release like the others
    public void Every_release_dispatch_of_main_shares_one_group_and_never_cancels_the_release_in_progress(bool critical, string release)
    {
        var concurrency = (YamlMappingNode)Ci()["concurrency"];
        Assert.Equal("CI-release", Group(Dispatch("refs/heads/main", critical, release, "700")));
        Assert.Equal("CI-release", Group(Dispatch("refs/heads/main", critical, release, "701")));
        Assert.False(MergeRuleTests.IfExpression.Evaluate(Inner(concurrency["cancel-in-progress"].ToString()), Dispatch("refs/heads/main", critical, release)));
        // No queue: GitHub keeps one waiting run and a later dispatch, of a later head, replaces it, so the same commit never runs twice in a row.
        Assert.Equal(["group", "cancel-in-progress"], concurrency.Children.Keys.Select(k => k.ToString()));
    }

    // The group's members are exactly the runs publish-pending's train and the release hold call a release going: a dispatch of main
    // whose run-name starts "Release dev", "Release train" or "Release critical". Anything else by hand keeps its run id, so a run
    // plan is about to refuse can neither wait behind a release nor replace the one waiting.
    [Fact]
    public void The_release_group_holds_exactly_the_dispatches_of_main_named_a_release()
    {
        var title = Inner(Ci()["run-name"].ToString());
        foreach (var reference in new[] { "refs/heads/main", "refs/heads/fix", "refs/tags/v0.1.1" })
            foreach (var critical in new[] { true, false })
                foreach (var release in new[] { "none", "dev", "train", "" })
                {
                    var context = Dispatch(reference, critical, release);
                    var named = Regex.IsMatch(Convert.ToString(MergeRuleTests.IfExpression.Value(title, context))!, "^Release (dev|train|critical) ");
                    Assert.Equal(named && reference == "refs/heads/main" ? "CI-release" : "CI-700", Group(context));
                }
        Assert.Contains("StartsWith(\"Release \", StringComparison.Ordinal) && !Equal(Text(run, \"status\"), \"completed\")",
            File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "tools", "AgentBridge.Quality", "PublishPendingCommand.cs")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pull_request", "refs/pull/42/merge", "42", "CI-pr-42")]
    [InlineData("push", "refs/heads/main", "", "CI-700")]
    [InlineData("schedule", "refs/heads/main", "", "CI-700")]
    public void A_pull_request_a_main_push_and_the_daily_run_keep_the_group_they_had(string name, string reference, string number, string group)
    {
        var concurrency = (YamlMappingNode)Ci()["concurrency"];
        // The text: the old expression with one clause added before its last alternative, and the old cancel-in-progress.
        Assert.Equal("${{ " + Before.Replace("|| github.run_id)", "|| " + ReleaseClause + LaneClause + "github.run_id)", StringComparison.Ordinal) + " }}", concurrency["group"].ToString());
        Assert.Equal("${{ github.event_name == 'pull_request' && (vars.AB_CI_PR_RERUN_WAITS != 'true' || github.run_attempt == '1') }}", concurrency["cancel-in-progress"].ToString());
        // The value: the same string as before, even if such a run could carry a release's inputs.
        foreach (var (critical, release) in new[] { (false, (string?)null), (true, "train") })
        {
            var context = new Dictionary<string, string?>
            {
                ["github.workflow"] = "CI", ["github.event_name"] = name, ["github.ref"] = reference, ["github.run_id"] = "700",
                ["github.event.pull_request.number"] = number, ["inputs.critical-release"] = critical ? "true" : null, ["inputs.release"] = release,
            };
            Assert.Equal(group, Group(context));
            Assert.Equal(group, Convert.ToString(MergeRuleTests.IfExpression.Value(Before, context)));
            Assert.Equal(name == "pull_request", MergeRuleTests.IfExpression.Evaluate(Inner(concurrency["cancel-in-progress"].ToString()), context));
        }
    }

    [Fact]
    public void The_overtaken_check_runs_on_every_dispatch_after_the_guard_and_before_the_checkout()
    {
        var steps = Steps("plan");
        var guard = steps.FindIndex(s => Name(s) == "A run by hand is a release of main");
        var turn = steps.FindIndex(s => Name(s) == "A release that waited its turn isn't one already out");
        Assert.Equal(guard + 1, turn);
        Assert.Equal(turn + 1, steps.FindIndex(s => s.Children.ContainsKey("uses")));
        // A Ring (release none, not critical) publishes nothing, so a ring of a just-released head isn't "already out".
        Assert.Equal("github.event_name == 'workflow_dispatch' && (inputs.critical-release || inputs.release != 'none')", steps[turn]["if"].ToString());
        Assert.False(steps[turn].Children.ContainsKey("continue-on-error"));
        // It reads, and never writes: plan's token stays read-only, so nothing here can cancel another run.
        Assert.DoesNotContain("-X", steps[turn]["run"].ToString(), StringComparison.Ordinal);
        Assert.All(((YamlMappingNode)Job("plan")["permissions"]).Children.Values, permission => Assert.Equal("read", permission.ToString()));
    }
}

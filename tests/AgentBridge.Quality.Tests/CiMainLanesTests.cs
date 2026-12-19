using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// Main's lanes (AB_CI_MAIN_LANES). Dec 17-18: 36 main-push runs were open at once. The coalesce job that cancels superseded runs
// waited in the hosted queue it was meant to relieve, and new runs' plan jobs waited on the main pool, so nothing was cancelled.
// With the variable 2 or 3, a first-attempt main push joins one of that many groups by the last digit of its run number, and
// GitHub itself keeps one run going and the newest waiting in each: a superseded waiting run is replaced without any runner.
// ci.yml's own expressions are evaluated here.
public class CiMainLanesTests
{
    static YamlMappingNode Ci()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    static string Inner(string expression) => Regex.Match(expression, @"\A\$\{\{(.*)\}\}\z", RegexOptions.Singleline).Groups[1].Value.Trim();
    static YamlMappingNode Concurrency() => (YamlMappingNode)Ci()["concurrency"];
    static string Group(Dictionary<string, string?> context) =>
        Convert.ToString(MergeRuleTests.IfExpression.Value(Inner(Concurrency()["group"].ToString()), context))!;
    static bool Cancels(Dictionary<string, string?> context) =>
        MergeRuleTests.IfExpression.Evaluate(Inner(Concurrency()["cancel-in-progress"].ToString()), context);

    static Dictionary<string, string?> Run(string eventName, string reference, string? lanes, string number, string attempt = "1", string id = "700") => new()
    {
        ["github.workflow"] = "CI", ["github.event_name"] = eventName, ["github.ref"] = reference, ["github.run_id"] = id,
        ["github.run_number"] = number, ["github.run_attempt"] = attempt, ["vars.AB_CI_MAIN_LANES"] = lanes,
        ["github.event.pull_request.number"] = eventName == "pull_request" ? "42" : null,
    };

    // Unset, empty, 1 (one shared group made each merge wait for the whole previous run: owner P0, Dec 12) or anything else: as before.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("4")]
    [InlineData("true")]
    public void Without_two_or_three_lanes_every_main_push_keeps_a_group_of_its_own(string? lanes)
    {
        foreach (var number in new[] { "100", "101", "104", "109" })
            Assert.Equal("CI-700", Group(Run("push", "refs/heads/main", lanes, number)));
    }

    [Theory]
    [InlineData("2", "0246824680", "aaaaaaaaaa")]
    [InlineData("2", "13579", "bbbbb")]
    [InlineData("3", "0123", "aaaa")]
    [InlineData("3", "456", "bbb")]
    [InlineData("3", "789", "ccc")]
    public void A_first_attempt_main_push_joins_the_lane_its_run_numbers_last_digit_names(string lanes, string digits, string expected)
    {
        for (var i = 0; i < digits.Length; i++)
        {
            Assert.Equal($"CI-main-{expected[i]}", Group(Run("push", "refs/heads/main", lanes, "3141" + digits[i])));
            // Nothing in a lane is cancelled while it runs; GitHub replaces only the run waiting.
            Assert.False(Cancels(Run("push", "refs/heads/main", lanes, "3141" + digits[i])));
        }
        // No queue: a queue would keep every waiting run, which is the pile this removes.
        Assert.Equal(["group", "cancel-in-progress"], Concurrency().Children.Keys.Select(k => k.ToString()));
    }

    // A re-run keeps its run id, never waiting behind or replaced by a later push; so does everything that isn't a push to main.
    [Theory]
    [InlineData("push", "refs/heads/main", "2", "CI-700")]
    [InlineData("push", "refs/heads/main", "3", "CI-700")]
    public void A_rerun_of_a_main_push_keeps_a_group_of_its_own(string eventName, string reference, string lanes, string expected) =>
        Assert.Equal(expected, Group(Run(eventName, reference, lanes, "31415", attempt: "2")));

    [Theory]
    [InlineData("push", "refs/heads/release", "CI-700")]
    [InlineData("push", "refs/tags/v1", "CI-700")]
    [InlineData("schedule", "refs/heads/main", "CI-700")]
    [InlineData("workflow_dispatch", "refs/heads/main", "CI-700")]
    [InlineData("pull_request", "refs/pull/42/merge", "CI-pr-42")]
    public void The_lanes_hold_only_pushes_to_main(string eventName, string reference, string expected)
    {
        foreach (var lanes in new[] { "2", "3" })
            Assert.Equal(expected, Group(Run(eventName, reference, lanes, "31415")));
    }

    [Fact]
    public void A_release_dispatch_keeps_the_release_group_with_lanes_on()
    {
        var release = Run("workflow_dispatch", "refs/heads/main", "3", "31415");
        release["inputs.release"] = "train";
        Assert.Equal("CI-release", Group(release));
    }

    // With lanes on at most that many main runs are going, and a run waiting for its lane has no plan job, which main-spill would count
    // as holding the pool. Dec 18: spilled runs put 79 Windows jobs in the hosted queue while all five ab-ci-main runners sat idle.
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("1", true)]
    [InlineData("2", false)]
    [InlineData("3", false)]
    public void Main_spill_is_off_while_the_lanes_are_on(string? lanes, bool runs)
    {
        var steps = ((YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)Ci()["jobs"])["plan"])["steps"]).Children.Cast<YamlMappingNode>();
        var spill = Assert.Single(steps, s => s.Children.TryGetValue(new YamlScalarNode("id"), out var id) && id.ToString() == "main-spill");
        var context = Run("push", "refs/heads/main", lanes, "31415");
        context["vars.AB_CI_MAIN_SPILL_AHEAD"] = "3";
        Assert.Equal(runs, MergeRuleTests.IfExpression.Evaluate(spill["if"].ToString(), context));
    }

    // The group as it was before the lanes (main at bd200e28): with the variable unset the new expression must give every event the
    // group it had, whatever the run number or attempt.
    const string Before = "format('{0}-{1}', github.workflow, github.event_name == 'pull_request' && format('pr-{0}', github.event.pull_request.number) || github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && (inputs.critical-release || inputs.release == 'dev' || inputs.release == 'train') && 'release' || github.run_id)";

    public static TheoryData<string, string, string?, string?, string?> Events()
    {
        var events = new TheoryData<string, string, string?, string?, string?>();
        foreach (var attempt in new[] { "1", "2" })
        {
            events.Add("pull_request", "refs/pull/42/merge", "42", null, attempt);
            events.Add("pull_request", "refs/pull/43/merge", "43", null, attempt);
            events.Add("pull_request", "refs/pull/9001/merge", "9001", null, attempt); // a fork's pull request: the group never reads the head repository
            events.Add("push", "refs/heads/main", null, null, attempt);
            events.Add("push", "refs/heads/feature", null, null, attempt);
            events.Add("workflow_dispatch", "refs/heads/main", null, null, attempt);
            events.Add("workflow_dispatch", "refs/heads/main", null, "dev", attempt);
            events.Add("workflow_dispatch", "refs/heads/main", null, "train", attempt);
            events.Add("workflow_dispatch", "refs/heads/feature", null, "train", attempt);
            events.Add("schedule", "refs/heads/main", null, null, attempt);
        }
        return events;
    }

    [Theory]
    [MemberData(nameof(Events))]
    public void With_the_variable_unset_every_event_gets_the_group_it_had_before(string eventName, string reference, string? pr, string? release, string? attempt)
    {
        foreach (var lanes in new string?[] { null, "" })
            foreach (var number in new[] { "31410", "31415", "31419" })
            {
                var context = Run(eventName, reference, lanes, number, attempt!);
                context["github.event.pull_request.number"] = pr;
                context["inputs.release"] = release;
                Assert.Equal(Convert.ToString(MergeRuleTests.IfExpression.Value(Before, context)), Group(context));
            }
    }
}
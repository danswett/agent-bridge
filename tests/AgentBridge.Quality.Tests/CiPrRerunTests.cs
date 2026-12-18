using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// A pull request's runs share one group (CI-pr-N) and the newest push cancels the run in progress: that was already so. The gap
// (audit, Dec 17): a RE-RUN is a new arrival in the same group with the same cancel-in-progress, so re-running an older head's run
// (or any attempt 2) cancelled the newest head's run in progress, and that head then showed a cancelled CI until someone ran it
// again. With AB_CI_PR_RERUN_WAITS true only a first attempt cancels; a re-run waits its turn and a later push still cancels it.
// ci.yml's own expressions are evaluated here.
public class CiPrRerunTests
{
    static YamlMappingNode Concurrency()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        return (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["concurrency"];
    }

    static string Inner(string expression) => Regex.Match(expression, @"\A\$\{\{(.*)\}\}\z", RegexOptions.Singleline).Groups[1].Value.Trim();
    static string Group(Dictionary<string, string?> context) =>
        Convert.ToString(MergeRuleTests.IfExpression.Value(Inner(Concurrency()["group"].ToString()), context))!;
    static bool Cancels(Dictionary<string, string?> context) =>
        MergeRuleTests.IfExpression.Evaluate(Inner(Concurrency()["cancel-in-progress"].ToString()), context);

    static Dictionary<string, string?> Run(string eventName, string? waits, string attempt, string pr = "42", string reference = "refs/pull/42/merge") => new()
    {
        ["github.workflow"] = "CI", ["github.event_name"] = eventName, ["github.ref"] = reference, ["github.run_id"] = "700",
        ["github.run_attempt"] = attempt, ["vars.AB_CI_PR_RERUN_WAITS"] = waits,
        ["github.event.pull_request.number"] = eventName == "pull_request" ? pr : null,
    };

    // Off (unset, empty, anything but true): every pull-request run cancels its group's run in progress, re-runs included, as before.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("on")]
    public void Without_the_switch_a_pull_requests_rerun_cancels_like_a_push(string? waits)
    {
        Assert.True(Cancels(Run("pull_request", waits, "1")));
        Assert.True(Cancels(Run("pull_request", waits, "2")));
    }

    [Fact]
    public void With_the_switch_only_a_first_attempt_cancels_its_pull_requests_run_in_progress()
    {
        // A push (opened, synchronize, reopened: all first attempts) still cancels the older head's run.
        Assert.True(Cancels(Run("pull_request", "true", "1")));
        // A re-run, of the newest head or an older one, waits behind the run in progress instead of cancelling it.
        foreach (var attempt in new[] { "2", "3", "10" })
            Assert.False(Cancels(Run("pull_request", "true", attempt)));
        // It stays in its pull request's group, so a later push (a first attempt) cancels it, and another pull request never does.
        Assert.Equal("CI-pr-42", Group(Run("pull_request", "true", "2")));
        Assert.Equal("CI-pr-42", Group(Run("pull_request", "true", "1")));
        Assert.Equal("CI-pr-43", Group(Run("pull_request", "true", "1", pr: "43")));
    }

    // Nothing but a pull request's run ever cancels: main pushes, releases, dispatches and the schedule, whatever the switch or attempt.
    [Theory]
    [InlineData("push", "refs/heads/main")]
    [InlineData("workflow_dispatch", "refs/heads/main")]
    [InlineData("schedule", "refs/heads/main")]
    [InlineData("merge_group", "refs/heads/gh-readonly-queue/main/pr-1")]
    public void No_other_event_cancels_a_run_in_progress(string eventName, string reference)
    {
        foreach (var waits in new[] { null, "true" })
            foreach (var attempt in new[] { "1", "2" })
                Assert.False(Cancels(Run(eventName, waits, attempt, reference: reference)));
    }
}
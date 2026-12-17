using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>
/// Merge queue slice 1 (docs/design/merge-queue.md §3.2): a merge_group run is R0-light. It plans a draft's fast
/// ring over the group's base..head, on hosted runners, and nothing in it releases, signs, packages an installer,
/// publishes, coalesces or writes a cache. Several release gates are negative (not a pull request, not a schedule),
/// so each must also name merge_group or a queued group would count as a release.
/// </summary>
public class CiMergeGroupTests
{
    const string NotQueued = "github.event_name != 'merge_group'";

    static string Raw => File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));

    static YamlMappingNode Root
    {
        get
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(Raw));
            return (YamlMappingNode)stream.Documents[0].RootNode;
        }
    }

    static YamlMappingNode Map(YamlNode node, string key) => (YamlMappingNode)((YamlMappingNode)node)[key];

    static string Scalar(YamlNode node, string key) => ((YamlScalarNode)((YamlMappingNode)node)[key]).Value!;

    static YamlMappingNode Jobs => Map(Root, "jobs");

    static YamlMappingNode Step(string job, string id) => ((YamlSequenceNode)Map(Jobs, job)["steps"]).Children.Cast<YamlMappingNode>()
        .Single(step => step.Children.TryGetValue("id", out var value) && value.ToString() == id);

    [Fact]
    public void The_workflow_runs_for_a_merge_group_when_its_checks_are_requested()
    {
        var types = (YamlSequenceNode)Map(Map(Root, "on"), "merge_group")["types"];
        Assert.Equal(["checks_requested"], types.Children.Select(t => t.ToString()));
    }

    [Fact]
    public void Every_release_signing_installer_and_publish_gate_excludes_a_merge_group()
    {
        var env = Map(Root, "env");
        var sign = Map(Jobs, "sign");
        string[] gates = [Scalar(env, "APP_RELEASE"), Scalar(env, "APP_SIGNING"), Scalar(Map(Jobs, "publish-gate"), "if"),
            Scalar(Map(Jobs, "app-installer"), "if"), Scalar(sign, "environment"), Scalar(sign, "runs-on"),
            Scalar(Map(Map(Map(Jobs, "app-pack"), "strategy"), "matrix"), "include")];
        foreach (var gate in gates)
            Assert.Contains("github.event_name != 'pull_request' && " + NotQueued + " && ", gate, StringComparison.Ordinal);
        // The rest are push-, dispatch- or schedule-only, which a merge group is not.
        foreach (var job in new[] { "coalesce", "relay-image-sarif" })
            Assert.StartsWith(job == "coalesce" ? "github.event_name == 'push' && " : "!cancelled() && github.event_name == 'push' && ",
                Scalar(Map(Jobs, job), "if"), StringComparison.Ordinal);
    }

    // Every mention of merge_group is one of these shapes, so nothing selects work for a group that a draft does not get.
    [Fact]
    public void A_merge_group_is_only_ever_excluded_or_given_the_draft_fast_ring()
    {
        string[] allowed = [
            NotQueued,
            "github.event_name == 'merge_group' && format('mq-{0}', github.event.merge_group.head_sha) || github.run_id",
            "(github.event_name == 'pull_request' || github.event_name == 'merge_group') && 'app-installer' || ''",
            "github.event_name == 'merge_group') && needs.plan.outputs.test-filter",
            "(github.event_name == 'push' || github.event_name == 'merge_group') && '0'",
            "(github.event_name == 'push' || github.event_name == 'merge_group') && 'blob:none'",
            "github.event.merge_group.base_sha",
            "$env:EVENT -eq 'merge_group'",
            "throw \"merge_group base_sha '",
        ];
        var lines = Raw.Split('\n').Where(line => line.Contains("merge_group", StringComparison.Ordinal) && !line.TrimStart().StartsWith('#'));
        foreach (var line in lines)
        {
            var rest = line.Trim();
            foreach (var shape in allowed) rest = rest.Replace(shape, "", StringComparison.Ordinal);
            Assert.True(rest is "merge_group:" || !rest.Contains("merge_group", StringComparison.Ordinal), line);
        }
    }

    [Fact]
    public void A_merge_group_runs_hosted_because_self_hosted_needs_a_push_or_a_same_repository_pull_request()
    {
        foreach (var (id, job) in Jobs.Children.Select(j => (j.Key.ToString(), (YamlMappingNode)j.Value)))
        {
            var runsOn = Scalar(job, "runs-on");
            if (runsOn == "${{ matrix.runner }}")
                Assert.DoesNotContain("self-hosted", Map(Map(job, "strategy"), "matrix")["include"] switch
                {
                    YamlSequenceNode legs => string.Join('\n', legs.Children.Select(leg => Scalar(leg, "runner"))),
                    var include => ((YamlScalarNode)include).Value ?? "",
                }, StringComparison.Ordinal);
            else if (runsOn.Contains("self-hosted", StringComparison.Ordinal))
                Assert.Matches(new Regex(@"^\$\{\{ \(*vars\.AB_CI_SELF_HOSTED == 'true' && \(github\.event_name == 'push' \|\| github\.event\.pull_request\.head\.repo\.full_name == github\.repository\)"
                    + "|" + Regex.Escape(") && ((vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository)) || github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && inputs.use_ab_ci) && fromJSON(")),
                    runsOn);
        }
    }

    [Fact]
    public void The_plan_diffs_the_group_base_and_picks_the_fast_ring_without_the_whole_ring()
    {
        var whole = Step("plan", "whole-ring");
        Assert.Equal("${{ github.event.merge_group.base_sha }}", Scalar(Map(whole, "env"), "MQ_BASE"));
        Assert.Contains("elseif ($env:DRAFT -eq 'true' -or $queued) { $false }", Scalar(whole, "run"), StringComparison.Ordinal);
        Assert.Contains("(($env:EVENT -eq 'pull_request' -and $env:DRAFT -eq 'true') -or $env:EVENT -eq 'merge_group')",
            Scalar(Step("plan", "select"), "run"), StringComparison.Ordinal);
    }
}

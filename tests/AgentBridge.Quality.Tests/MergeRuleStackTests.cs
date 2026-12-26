using System.Text.Json;
using Xunit;

namespace AgentBridge.Quality.Tests;

// Owner, Dec 17: a native stack lands by its top only. With MERGE_RULE_STACK_TOPS on, merge-rule judges a stack's top and
// posts on the top's head alone: success only when every layer under it passes at the head the stack listed.
public partial class MergeRuleTests
{
    const string Mid = "1111111123456789abcdef0123456789abcdef01";
    static readonly Func<string, string?> StackTopsOn = name => name == "MERGE_RULE_STACK_TOPS" ? " On " : null;

    static string Into(string pr, string @base) => pr.Replace("\"baseRefName\":\"main\"", $"\"baseRefName\":\"{@base}\"", StringComparison.Ordinal);

    // #41 into main, #42 on it, #43 on top: lowest first, as GitHub lists a stack.
    static string Stacks(string mid = Mid, string bottomState = "open", string? bottomMerged = null, int[]? only = null, string @base = "main") =>
        JsonSerializer.Serialize(new[] { new { id = 5406231, number = 8097, node_id = "PRS_x", url = "https://api.github.com/repos/danswett/agent-bridge/stacks/8097", @base = new { @ref = @base }, open = true, created_at = "2026-12-17T23:40:22Z", pull_requests = new[]
        {
            new { number = 41, state = bottomState, merged_at = bottomMerged, head = new { @ref = "layer-1", sha = Older } },
            new { number = 42, state = "open", merged_at = (string?)null, head = new { @ref = "layer-2", sha = mid } },
            new { number = 43, state = "open", merged_at = (string?)null, head = new { @ref = "layer-3", sha = Head } },
        }.Where(m => only is null || only.Contains(m.number)).ToArray() } });

    static FakeGitHub Stacked(Func<string, string?> stacks, string? middle = null, string? top = null, string? bottom = null, string[]? listed = null, string? unreadable = null)
    {
        var prs = new Dictionary<int, string>
        {
            [41] = bottom ?? GraphQLPullRequest(Older, number: 41),
            [42] = middle ?? Into(GraphQLPullRequest(Mid, number: 42), "layer-1"),
            [43] = top ?? Into(GraphQLPullRequest(Head, number: 43), "layer-2"),
        };
        return new FakeGitHub(prs[43], listed: listed ?? [prs[41], prs[42], prs[43]], byNumber: prs)
        {
            RestFor = path => path.Contains("/stacks", StringComparison.Ordinal) ? stacks(path)
                : unreadable is not null && path.Contains(unreadable, StringComparison.Ordinal) ? throw new InvalidOperationException("gh: HTTP 502") : null,
        };
    }

    static (List<string> Posted, string Output, FakeGitHub GitHub) JudgeStack(FakeGitHub github, string[] scope, Func<string, string?>? variable = null)
    {
        var config = WriteConfig();
        try
        {
            RecordMain(github, config);
            var output = new StringWriter();
            MergeRuleCommand.Run([.. scope, "--config", config, "--post"], output, github, OnMain, variable: variable ?? StackTopsOn);
            return (github.Posted, output.ToString(), github);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("--pr", "43")]
    [InlineData("--pr", "42")] // an event about a layer judges the top
    [InlineData("--sha", Mid)]
    [InlineData("--sha", Older)] // the lowest layer is into main: judged as itself, and the top with it
    public void A_stacks_top_is_judged_with_every_layer_under_it_and_only_its_head_gets_the_status(string scope, string value)
    {
        var (posted, output, github) = JudgeStack(Stacked(_ => Stacks()), [scope, value]);

        Assert.Contains(posted, p => p.StartsWith($"{Head} success merge-rule ", StringComparison.Ordinal));
        Assert.DoesNotContain(posted, p => p.StartsWith(Mid, StringComparison.Ordinal));
        Assert.Equal(value == Older ? 2 : 1, posted.Count);
        Assert.Contains($"native stack: 3 layers judged at their heads (#41 0000000, #42 1111111, #43 abcdef0)", output, StringComparison.Ordinal);
        // Each layer is measured from the head the stack listed for the layer under it (the commit, not its branch), the lowest from main.
        foreach (var compare in new[] { $"compare/main...{Older}", $"compare/{Older}...{Mid}", $"compare/{Mid}...{Head}" })
            Assert.Contains(github.RestPaths, p => p.EndsWith(compare, StringComparison.Ordinal));
        Assert.DoesNotContain(github.RestPaths, p => p.EndsWith($"compare/main...{Head}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("hold", "failure", "Stack layer #42: Held by the label 'hold'")]
    [InlineData("receipt", "failure", "Stack layer #42: ")] // a layer missing a review family fails the top
    [InlineData("draft", "failure", "Stack layer #42: ")]
    [InlineData("unreadable", "error", "Stack layer #42: Couldn't read #42 on 1111111")]
    public void A_layer_that_does_not_pass_fails_the_top(string what, string state, string says)
    {
        var middle = what switch
        {
            "hold" => GraphQLPullRequest(Mid, number: 42, labels: ["hold"]),
            "receipt" => GraphQLPullRequest(Mid, number: 42, receiptCreator: "someone-else"),
            "draft" => GraphQLPullRequest(Mid, number: 42).Replace("\"isDraft\":false", "\"isDraft\":true", StringComparison.Ordinal),
            _ => GraphQLPullRequest(Mid, number: 42),
        };
        var (posted, _, _) = JudgeStack(Stacked(_ => Stacks(), middle: Into(middle, "layer-1"), unreadable: what == "unreadable" ? $"/compare/{Older}..." : null), ["--pr", "43"]);

        Assert.StartsWith($"{Head} {state} merge-rule {says}", Assert.Single(posted));
    }

    [Theory]
    [InlineData("middle", "Stack: chain does not link: #42 is into elsewhere, not layer-1")]
    [InlineData("top", "Stack: chain does not link: #43 is into elsewhere, not layer-2")]
    [InlineData("41 layers", "Stack: its native stack has 41 open layers (at most 40 are judged)")]
    public void A_stack_whose_layers_do_not_link_or_that_is_too_deep_fails(string what, string says)
    {
        var deep = Stacks().Replace("]}]", string.Concat(Enumerable.Range(44, 38).Select(n => ",{\"number\":" + n + ",\"state\":\"open\",\"merged_at\":null,\"head\":{\"ref\":\"l" + n + "\",\"sha\":\"" + Older + "\"}}")) + "]}]", StringComparison.Ordinal);
        var github = Stacked(_ => what == "41 layers" ? deep.Replace("\"number\":43,", "\"number\":99,", StringComparison.Ordinal).Replace("\"number\":81,", "\"number\":43,", StringComparison.Ordinal) : Stacks(),
            middle: what == "middle" ? Into(GraphQLPullRequest(Mid, number: 42), "elsewhere") : null, top: what == "top" ? Into(GraphQLPullRequest(Head, number: 43), "elsewhere") : null);
        var (posted, _, _) = JudgeStack(github, ["--pr", "43"]);

        Assert.StartsWith($"{Head} failure merge-rule {says}", Assert.Single(posted));
    }

    [Fact]
    public void A_run_holding_one_heads_lock_posts_on_no_other_head()
    {
        // --head-lock holds only the layer head's lock: the top, another head, is left to the sweep (and to its own events).
        var (posted, _, _) = JudgeStack(Stacked(_ => Stacks()), ["--sha", Mid, "--coalesce", "--head-lock"]);

        Assert.Empty(posted);
    }

    [Theory]
    [InlineData(false, "Stale: tested base age unreadable")] // the top's own CI can't be dated
    [InlineData(true, "Stack layer #41: Stale: tested base age unreadable")] // the top is fresh; a layer under it isn't
    public void With_freshness_enforced_the_top_and_every_layer_get_the_same_reading_as_a_pull_request_into_main(bool topFresh, string says)
    {
        var ci = Suite("github-actions", new { databaseId = 11, @event = "pull_request", createdAt = DateTimeOffset.UtcNow.AddHours(-1).ToString("o"), workflow = new { name = "CI" } }, "COMPLETED", "SUCCESS");
        var github = Stacked(_ => Stacks(), top: Into(GraphQLPullRequest(Head, number: 43, extraSuites: topFresh ? [ci] : null), "layer-2"));
        var (posted, _, _) = JudgeStack(github, ["--pr", "43"], name => name is "MERGE_RULE_STACK_TOPS" or "FRESHNESS_RULE" ? "on" : null);

        Assert.StartsWith($"{Head} failure merge-rule {says}", Assert.Single(posted));
    }

    [Fact]
    public void A_top_that_fails_by_itself_says_so_without_reading_its_layers()
    {
        var held = Into(GraphQLPullRequest(Mid, number: 42, labels: ["hold"]), "layer-1");
        var (posted, _, github) = JudgeStack(Stacked(_ => Stacks(), middle: held, top: Into(GraphQLPullRequest(Head, number: 43, labels: ["hold"]), "layer-2")), ["--pr", "43"]);

        Assert.StartsWith($"{Head} failure merge-rule Held by the label 'hold'", Assert.Single(posted));
        Assert.DoesNotContain(42, github.NumbersRead);
    }

    [Theory]
    [InlineData("listed head differs")] // the stack lists another head for #42 than the one read
    [InlineData("moves during")] // the stack read again afterwards has changed
    [InlineData("grows")] // a pull request was put on top meanwhile
    [InlineData("unreadable after")]
    public void A_stack_that_moves_while_it_is_judged_never_gets_success(string what)
    {
        var reads = 0;
        var (posted, _, _) = JudgeStack(Stacked(_ => (what, ++reads) switch
        {
            ("listed head differs", _) => Stacks(mid: Older),
            ("moves during", > 1) => Stacks(mid: Older),
            ("grows", > 1) => Stacks().Replace("]}]", ",{\"number\":44,\"state\":\"open\",\"merged_at\":null,\"head\":{\"ref\":\"layer-4\",\"sha\":\"" + Older + "\"}}]}]", StringComparison.Ordinal),
            ("unreadable after", > 1) => throw new InvalidOperationException("gh: HTTP 502"),
            _ => Stacks(),
        }), ["--pr", "43"]);

        Assert.StartsWith($"{Head} failure merge-rule Stack: ", Assert.Single(posted));
    }

    [Theory]
    [InlineData("no stack", false)] // off a branch, in no native stack
    [InlineData("stack on another base", false)]
    [InlineData("rule off", false)]
    [InlineData("unreadable", false)] // nothing known and nothing posted before: not judged, never success
    [InlineData("unreadable, judged before", true)] // an earlier success must not stand on a stack nobody can read
    [InlineData("no longer top, judged before", true)]
    [InlineData("layer closed unmerged", true)]
    public void A_pull_request_off_another_branch_is_judged_only_as_a_readable_stacks_top(string what, bool fails)
    {
        var before = what.EndsWith("judged before", StringComparison.Ordinal) ? Into(GraphQLPullRequest(Head, number: 43, mergeRule: ("success", "Independent review on file; every check passed")), "layer-2") : null;
        var github = Stacked(_ => what switch
        {
            "no stack" => "[]",
            "stack on another base" => Stacks(@base: "release"),
            "unreadable" or "unreadable, judged before" => throw new InvalidOperationException("gh: HTTP 502"),
            "no longer top, judged before" => Stacks().Replace("]}]", ",{\"number\":44,\"state\":\"open\",\"merged_at\":null,\"head\":{\"ref\":\"layer-4\",\"sha\":\"" + Older + "\"}}]}]", StringComparison.Ordinal),
            "layer closed unmerged" => Stacks(bottomState: "closed"),
            _ => Stacks(),
        }, top: before);
        var (posted, output, _) = JudgeStack(github, ["--pr", "43"], what == "rule off" ? _ => null : null);

        if (fails) // the stand-in answers #44 as #43 again, so the head's two readings are combined under "#43: "
            Assert.Contains(posted, p => p.StartsWith($"{Head} failure merge-rule ", StringComparison.Ordinal) && p.Contains("Stack: ", StringComparison.Ordinal));
        // The reason is the one known before anything else was read, not a later "it moved".
        if (what is "no longer top, judged before" or "layer closed unmerged")
            Assert.Contains(posted, p => p.Contains(what == "layer closed unmerged" ? "Stack: a layer of its native stack was closed without merging" : "Stack: #44 is now the top of its native stack", StringComparison.Ordinal));
        if (!fails)
        {
            Assert.Empty(posted);
            Assert.Contains("#43: not judged (open, into layer-2).", output, StringComparison.Ordinal);
        }
        if (what == "rule off")
            Assert.DoesNotContain(github.RestPaths, p => p.Contains("/stacks", StringComparison.Ordinal));
    }

    [Fact]
    public void A_merged_lower_layer_leaves_the_rest_a_whole_stack()
    {
        // #41 merged: #42 is into main now and #43 on it is the top of what is left.
        var github = Stacked(_ => Stacks(bottomState: "closed", bottomMerged: "2026-12-17T00:00:00Z"), middle: GraphQLPullRequest(Mid, number: 42));
        var (posted, output, _) = JudgeStack(github, ["--pr", "43"]);

        Assert.StartsWith($"{Head} success merge-rule ", Assert.Single(posted));
        Assert.Contains("native stack: 2 layers judged at their heads (#42 1111111, #43 abcdef0)", output, StringComparison.Ordinal);
    }
}

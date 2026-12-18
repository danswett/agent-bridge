using System.Text.Json;
using Xunit;

namespace AgentBridge.Quality.Tests;

// The sweep and stacks: every top is judged; a success the status poster left on a head that is no longer a top, or whose
// stack can't be read, is replaced by a failure; and a stacks failure never costs a pull request into main its verdict.
public partial class MergeRuleTests
{
    const string Above = "2222222123456789abcdef0123456789abcdef01";
    static readonly string Chain = MergeRuleCommand.StackFingerprint([(41, Older, "layer-1"), (42, Mid, "layer-2"), (43, Head, "layer-3")]);
    static string Standing(string head = Head, int number = 43, string @base = "layer-2") =>
        Into(GraphQLPullRequest(head, number: number, mergeRule: ("success", $"Stack {Chain}: Independent review on file; every check passed")), @base);
    static string Grown() => Stacks().Replace("]}]", ",{\"number\":44,\"state\":\"open\",\"merged_at\":null,\"head\":{\"ref\":\"layer-4\",\"sha\":\"" + Above + "\"}}]}]", StringComparison.Ordinal);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_sweep_judges_every_stacks_top_when_the_rule_is_on(bool on)
    {
        var bottom = GraphQLPullRequest(Older, number: 41);
        var github = Stacked(path => path.Contains("page=1", StringComparison.Ordinal) || path.Contains("pull_request=", StringComparison.Ordinal) ? Stacks() : "[]", bottom: bottom, listed: [bottom]);
        var (posted, _, _) = JudgeStack(github, ["--all"], on ? null : _ => null);

        Assert.Equal(on, posted.Any(p => p.StartsWith($"{Head} success merge-rule Stack {Chain}: ", StringComparison.Ordinal)));
        Assert.Contains(posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
        Assert.DoesNotContain(posted, p => p.StartsWith(Mid, StringComparison.Ordinal));
        Assert.Equal(on, github.RestPaths.Any(p => p.Contains("/stacks?per_page=100&page=1", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("gh: Not Found (HTTP 404)")]
    [InlineData("gh: Forbidden (HTTP 403)")]
    [InlineData("gh: HTTP 502")]
    [InlineData("1000 stacks")] // more pages of stacks than are read
    public void A_stacks_listing_that_cannot_be_read_fails_only_the_stacks_and_revokes_a_standing_success(string failure)
    {
        var bottom = GraphQLPullRequest(Older, number: 41);
        var full = "[" + string.Join(",", Enumerable.Repeat("{\"number\":1,\"open\":false,\"base\":{\"ref\":\"main\"},\"pull_requests\":[]}", 100)) + "]";
        var github = Stacked(_ => failure == "1000 stacks" ? full : throw new InvalidOperationException(failure), bottom: bottom, top: Standing(), listed: [bottom, Standing()]);
        var (posted, output, _) = JudgeStack(github, ["--all"]);

        Assert.InRange(github.RestPaths.Count(p => p.Contains("/stacks?per_page", StringComparison.Ordinal)), 1, 10);
        // The pull request into main keeps its verdict, exactly as with the rule off.
        Assert.Contains(posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
        // The top's earlier success doesn't stand on stacks nobody could read.
        Assert.Contains(posted, p => p.StartsWith($"{Head} failure merge-rule Stack: couldn't read the native stacks: ", StringComparison.Ordinal));
        Assert.Contains("::warning::merge-rule: couldn't read the native stacks: " + (failure == "1000 stacks" ? "more than 1000 native stacks" : failure), output, StringComparison.Ordinal);
        Assert.DoesNotContain("The open list stopped partway", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_former_top_with_a_success_is_failed_by_the_sweep_when_another_is_put_on_top()
    {
        var prs = new Dictionary<int, string>
        {
            [41] = GraphQLPullRequest(Older, number: 41), [42] = Into(GraphQLPullRequest(Mid, number: 42), "layer-1"),
            [43] = Standing(), [44] = Into(GraphQLPullRequest(Above, number: 44), "layer-3"),
        };
        var github = new FakeGitHub(prs[43], listed: [.. prs.Values], byNumber: prs) { RestFor = path => path.Contains("/stacks", StringComparison.Ordinal) ? Grown() : null };
        var (posted, _, _) = JudgeStack(github, ["--all"]);

        Assert.Contains(posted, p => p.StartsWith($"{Head} failure merge-rule Stack: #44 is now the top of its native stack", StringComparison.Ordinal));
        Assert.Contains(posted, p => p.StartsWith($"{Above} success merge-rule Stack ", StringComparison.Ordinal));
        Assert.DoesNotContain(posted, p => p.StartsWith(Mid, StringComparison.Ordinal));
    }

    [Fact]
    public void A_success_someone_else_posted_off_main_is_not_the_sweeps_to_revisit()
    {
        var bottom = GraphQLPullRequest(Older, number: 41);
        var theirs = Into(GraphQLPullRequest(Above, number: 50, mergeRule: ("success", "mine"), mergeRuleCreator: "someone-else"), "feature");
        var github = new FakeGitHub(bottom, listed: [bottom, theirs], byNumber: new Dictionary<int, string> { [41] = bottom, [50] = theirs }) { RestFor = path => path.Contains("/stacks", StringComparison.Ordinal) ? "[]" : null };
        var (posted, _, _) = JudgeStack(github, ["--all"]);

        Assert.DoesNotContain(posted, p => p.StartsWith(Above, StringComparison.Ordinal));
        Assert.DoesNotContain(50, github.NumbersRead);
    }

    [Fact]
    public void A_top_that_cannot_be_read_fails_alone_at_the_head_the_stacks_listed()
    {
        var bottom = GraphQLPullRequest(Older, number: 41);
        var prs = new Dictionary<int, string> { [41] = bottom, [43] = "{\"data\":{\"repository\":{\"pullRequest\":null}}}" };
        var github = new FakeGitHub(bottom, listed: [bottom], byNumber: prs)
        { RespectLightQueries = false, RestFor = path => path.Contains("/stacks", StringComparison.Ordinal) ? Stacks() : null };
        var (posted, output, _) = JudgeStack(github, ["--all"]);

        Assert.Contains(posted, p => p.StartsWith($"{Head} error merge-rule Stack: couldn't read #43: ", StringComparison.Ordinal));
        Assert.Contains(posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
        Assert.Contains("::warning::merge-rule: couldn't read #43", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("same chain", true, "stack-check: yes #43 head=" + Head)]
    [InlineData("a layer pushed", false, "stack-check: no #43 reason=the status poster's merge-rule on abcdef0 is not a success for the chain ")]
    [InlineData("no longer top", false, "stack-check: no #43 reason=#44 is the top of its native stack")]
    [InlineData("unreadable", false, "stack-check: no #43 reason=couldn't read #43's native stack: gh: HTTP 502")]
    [InlineData("no success", false, "stack-check: no #43 reason=the status poster's merge-rule on abcdef0 is not a success for the chain ")]
    [InlineData("rule off", false, "stack-check: no #43 reason=MERGE_RULE_STACK_TOPS is not on")]
    public void Check_stack_says_yes_only_while_the_stack_still_reads_to_the_chain_the_success_named(string what, bool yes, string says)
    {
        var github = Stacked(_ => what switch
        {
            "a layer pushed" => Stacks(mid: Above),
            "no longer top" => Grown(),
            "unreadable" => throw new InvalidOperationException("gh: HTTP 502"),
            _ => Stacks(),
        }, top: what == "no success" ? null : Standing());
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            var exit = MergeRuleCommand.Run(["--pr", "43", "--check-stack", "--config", config], output, github, OnMain, variable: what == "rule off" ? _ => null : StackTopsOn);

            Assert.Equal(yes ? 0 : 1, exit);
            Assert.Contains(says, output.ToString(), StringComparison.Ordinal);
            Assert.Empty(github.Posted);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_sweep_of_the_stacks_open_today_stays_inside_its_calls()
    {
        // The shape of Dec 18: 22 open stacks on main, 144 open members, the deepest 27.
        int[] depths = [1, 1, 1, 2, 2, 2, 2, 2, 3, 4, 5, 5, 5, 6, 7, 7, 8, 8, 8, 17, 21, 27];
        var prs = new Dictionary<int, string>();
        var stacks = new List<object>();
        var next = 100;
        foreach (var (depth, s) in depths.Select((d, i) => (d, i)))
        {
            var members = Enumerable.Range(0, depth).Select(k => (Number: next++, Ref: $"s{s}-l{k}")).ToList();
            foreach (var (m, k) in members.Select((m, k) => (m, k)))
                prs[m.Number] = Into(GraphQLPullRequest(m.Number.ToString("x40"), number: m.Number), k == 0 ? "main" : members[k - 1].Ref);
            stacks.Add(new { number = 9000 + s, @base = new { @ref = "main" }, open = true,
                pull_requests = members.Select(m => new { number = m.Number, state = "open", merged_at = (string?)null, head = new { @ref = m.Ref, sha = m.Number.ToString("x40") } }).ToArray() });
        }
        Assert.Equal(144, prs.Count);
        var listing = JsonSerializer.Serialize(stacks);
        var github = new FakeGitHub(prs[100], listed: [.. prs.Values.Where(p => p.Contains("\"baseRefName\":\"main\"", StringComparison.Ordinal))], byNumber: prs) { RestFor = path => path.Contains("/stacks", StringComparison.Ordinal) ? listing : null };
        var (posted, _, _) = JudgeStack(github, ["--all"]);

        Assert.Equal(22 + 19, posted.Count(p => p.Contains(" success merge-rule ", StringComparison.Ordinal))); // every lowest layer, and the top of each stack of two or more
        // Measured Dec 18: 388 GraphQL queries and 316 REST reads (two queries and a compare per layer, the top's again before
        // each post, two stacks reads per top). A change that reads each layer more often than that fails here.
        Assert.InRange(github.Queries.Count, 300, 400);
        Assert.InRange(github.RestPaths.Count, 250, 330);
    }
}

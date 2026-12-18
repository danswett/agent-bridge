using System.Text.Json;
using Xunit;

namespace AgentBridge.Quality.Tests;

// The sweep and stacks: every top is judged; a success the status poster left on a head that is no longer a top, or whose
// stack can't be read, is replaced by a failure; and nothing of the stacks ever costs a pull request into main its verdict.
public partial class MergeRuleTests
{
    const string Above = "2222222123456789abcdef0123456789abcdef01";
    const string OffBaseList = "baseRefName headRefOid commits(last: 1)";
    static readonly string Chain = MergeRuleCommand.StackFingerprint([(41, Older, "layer-1"), (42, Mid, "layer-2"), (43, Head, "layer-3")]);
    static string Standing(string head = Head, int number = 43, string @base = "layer-2") =>
        Into(GraphQLPullRequest(head, number: number, mergeRule: ("success", $"Stack {Chain}: Independent review on file; every check passed")), @base);
    static string Grown() => Stacks().Replace("]}]", ",{\"number\":44,\"state\":\"open\",\"merged_at\":null,\"head\":{\"ref\":\"layer-4\",\"sha\":\"" + Above + "\"}}]}]", StringComparison.Ordinal);
    // The listing's first page, and a pull request's own stack; every later page is empty.
    static string? Paged(string path, string stacks) => !path.Contains("/stacks", StringComparison.Ordinal) ? null
        : path.Contains("pull_request=", StringComparison.Ordinal) || path.EndsWith("&page=1", StringComparison.Ordinal) ? stacks : "[]";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_sweep_judges_every_stacks_top_when_the_rule_is_on(bool on)
    {
        var bottom = GraphQLPullRequest(Older, number: 41);
        var github = Stacked(path => Paged(path, Stacks()), bottom: bottom, listed: [bottom]);
        var (posted, _, _) = JudgeStack(github, ["--all"], on ? null : _ => null);

        Assert.Equal(16, Chain.Length);
        Assert.Equal(on, posted.Any(p => p.StartsWith($"{Head} success merge-rule Stack {Chain}: ", StringComparison.Ordinal)));
        Assert.Contains(posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
        Assert.DoesNotContain(posted, p => p.StartsWith(Mid, StringComparison.Ordinal));
        Assert.Equal(on ? 1 : 0, github.RestPaths.Count(p => p.Contains("/stacks?per_page=100&page=", StringComparison.Ordinal))); // one short page is the whole listing
    }

    [Theory]
    [InlineData("gh: Not Found (HTTP 404)")]
    [InlineData("gh: Forbidden (HTTP 403)")]
    [InlineData("gh: HTTP 502")]
    [InlineData("1000 stacks")] // more pages of stacks than are read
    [InlineData("repeating page")] // the endpoint ignores the page: the listing can't be trusted
    [InlineData("a layer unreadable")] // the top's verdict is error: posted, and still no problem of the run
    [InlineData("unexpected")] // not a read failure at all: still the stacks' alone
    [InlineData("off-base listing fails")]
    [InlineData("off-base listing unexpected")]
    public void Whatever_goes_wrong_with_the_stacks_the_pull_requests_into_main_are_judged_and_the_sweep_completes(string failure)
    {
        var bottom = GraphQLPullRequest(Older, number: 41);
        static string Full(string path) => "[" + string.Join(",", Enumerable.Repeat("{\"number\":" + (path.Contains("repeat", StringComparison.Ordinal) ? "1" : path[(path.LastIndexOf('=') + 1)..]) + ",\"open\":false,\"base\":{\"ref\":\"main\"},\"pull_requests\":[]}", 100)) + "]";
        var listing = failure.StartsWith("off-base", StringComparison.Ordinal) || failure == "a layer unreadable";
        var prs = new Dictionary<int, string> { [41] = bottom, [42] = Into(GraphQLPullRequest(Mid, number: 42), "layer-1"), [43] = Standing() };
        var github = new FakeGitHub(bottom, listed: [bottom, prs[43]], byNumber: prs)
        {
            RestFor = path => failure == "a layer unreadable" && path.Contains($"/compare/{Older}...", StringComparison.Ordinal) ? throw new InvalidOperationException("gh: HTTP 502")
                : !path.Contains("/stacks", StringComparison.Ordinal) ? null : listing ? Paged(path, Stacks()) : failure switch
            {
                "1000 stacks" => Full(path),
                "repeating page" => Full("repeat"),
                "unexpected" => throw new NullReferenceException("boom"),
                _ => throw new InvalidOperationException(failure),
            },
            GraphQLFails = query => !failure.StartsWith("off-base", StringComparison.Ordinal) || !query.Contains(OffBaseList, StringComparison.Ordinal) ? null
                : failure == "off-base listing unexpected" ? new NullReferenceException("boom") : new InvalidOperationException("gh: HTTP 502"),
        };
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            Assert.Equal(0, MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--config", config, "--post"], output, github, OnMain, variable: StackTopsOn));
            Assert.True(github.Checkpoints.Count > 0 && github.Checkpoints[^1].State == "success", output.ToString());
            // The pull request into main keeps its verdict, exactly as with the rule off.
            Assert.Contains(github.Posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
            Assert.DoesNotContain("The open list stopped partway", output.ToString(), StringComparison.Ordinal);
            Assert.InRange(github.RestPaths.Count(p => p.Contains("/stacks?per_page", StringComparison.Ordinal)), 1, 10);
            if (failure == "a layer unreadable") { Assert.Contains(github.Posted, p => p.StartsWith($"{Head} error merge-rule Stack layer #42: Couldn't read #42", StringComparison.Ordinal)); return; }
            if (listing)
            {
                // The tops the stacks name are still judged; a former top's success waits for a sweep that can list them.
                Assert.Contains("::warning::merge-rule: couldn't list the pull requests off main", output.ToString(), StringComparison.Ordinal);
                Assert.Contains(github.Posted, p => p.StartsWith($"{Head} success merge-rule Stack {Chain}: ", StringComparison.Ordinal));
                return;
            }
            // The top's earlier success doesn't stand on stacks nobody could read.
            Assert.Contains(github.Posted, p => p.StartsWith($"{Head} failure merge-rule Stack: couldn't read the native stacks: ", StringComparison.Ordinal));
            Assert.Contains("::warning::merge-rule: couldn't read the native stacks: " + (failure == "1000 stacks" ? "more than 1000 native stacks" : failure == "repeating page" ? "the stacks listing repeats a page" : failure == "unexpected" ? "boom" : failure), output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_former_top_with_a_success_is_failed_by_the_sweep_when_another_is_put_on_top()
    {
        var prs = new Dictionary<int, string>
        {
            [41] = GraphQLPullRequest(Older, number: 41), [42] = Into(GraphQLPullRequest(Mid, number: 42), "layer-1"),
            [43] = Standing(), [44] = Into(GraphQLPullRequest(Above, number: 44), "layer-3"),
        };
        var github = new FakeGitHub(prs[43], listed: [.. prs.Values], byNumber: prs) { RestFor = path => Paged(path, Grown()) };
        var (posted, _, _) = JudgeStack(github, ["--all"]);

        Assert.Contains(posted, p => p.StartsWith($"{Head} failure merge-rule Stack: #44 is now the top of its native stack", StringComparison.Ordinal));
        Assert.Contains(posted, p => p.StartsWith($"{Above} success merge-rule Stack ", StringComparison.Ordinal));
        Assert.DoesNotContain(posted, p => p.StartsWith(Mid, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{\"baseRefName\":\"layer-2\",\"commits\":{\"nodes\":[]}}", false)] // an open pull request with no commit
    [InlineData("{\"baseRefName\":\"layer-2\",\"commits\":{\"nodes\":[{\"commit\":{\"status\":null}}]}}", false)]
    [InlineData("{\"baseRefName\":\"layer-2\",\"commits\":{\"nodes\":[{\"commit\":null}]}}", false)]
    [InlineData("{\"baseRefName\":\"layer-2\",\"commits\":{\"nodes\":[{\"commit\":{\"status\":{\"contexts\":[{\"context\":\"merge-rule\",\"state\":\"SUCCESS\",\"creator\":{\"login\":\"someone-else\"}}]}}}]}}", false)]
    [InlineData("{\"baseRefName\":\"layer-2\",\"commits\":{\"nodes\":[{\"commit\":{\"status\":{\"contexts\":[{\"context\":\"merge-rule\",\"state\":\"FAILURE\",\"creator\":{\"login\":\"github-actions\"}}]}}}]}}", false)]
    [InlineData("{\"baseRefName\":\"layer-2\",\"commits\":{\"nodes\":[{\"commit\":{\"status\":{\"contexts\":[{\"context\":\"merge-rule\",\"state\":\"SUCCESS\",\"creator\":{\"login\":\"github-actions\"}}]}}}]}}", true)]
    [InlineData("{\"baseRefName\":\"main\",\"commits\":{\"nodes\":[{\"commit\":{\"status\":{\"contexts\":[{\"context\":\"merge-rule\",\"state\":\"SUCCESS\",\"creator\":{\"login\":\"github-actions\"}}]}}}]}}", false)]
    public void Only_the_status_posters_success_off_main_is_the_sweeps_to_revisit(string node, bool standing)
    {
        var config = WriteConfig();
        try
        {
            using var doc = JsonDocument.Parse(node);
            Assert.Equal(standing, MergeRuleCommand.StandingSuccess(doc.RootElement, MergeRuleConfig.Load(config)));
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_top_that_cannot_be_read_fails_alone_at_the_head_the_stacks_listed()
    {
        var bottom = GraphQLPullRequest(Older, number: 41);
        var prs = new Dictionary<int, string> { [41] = bottom, [43] = "{\"data\":{\"repository\":{\"pullRequest\":null}}}" };
        var github = new FakeGitHub(bottom, listed: [bottom], byNumber: prs) { RespectLightQueries = false, RestFor = path => Paged(path, Stacks()) };
        var (posted, output, _) = JudgeStack(github, ["--all"]);

        Assert.Contains(posted, p => p.StartsWith($"{Head} error merge-rule Stack: couldn't read #43: ", StringComparison.Ordinal));
        Assert.Contains(posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
        Assert.Contains("::warning::merge-rule: couldn't read #43", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the head already says so: not said again
    public void A_former_top_that_cannot_be_read_gets_error_on_the_head_its_success_stands_on_once(bool said)
    {
        var bottom = GraphQLPullRequest(Older, number: 41);
        var says = "Stack: couldn't read #43: danswett/agent-bridge has no pull request #43.";
        var prs = new Dictionary<int, string> { [41] = bottom, [43] = "{\"data\":{\"repository\":{\"pullRequest\":null}}}" };
        var github = new FakeGitHub(bottom, listed: [bottom, Standing()], byNumber: prs)
        {
            RespectLightQueries = false,
            RestFor = path => path.Contains("/stacks", StringComparison.Ordinal) ? "[]" : said && path.Contains($"/commits/{Head}/statuses", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(new[] { new { context = "merge-rule", state = "error", description = says } }) : null,
        };
        var (posted, output, _) = JudgeStack(github, ["--all"]);

        Assert.Equal(!said, posted.Contains($"{Head} error merge-rule {says} "));
        Assert.Contains(posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
        Assert.Contains("::warning::merge-rule: couldn't read #43", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_stack_whose_top_is_into_main_keeps_that_pull_request_in_the_ordinary_list()
    {
        var bottom = GraphQLPullRequest(Older, number: 41);
        var top = GraphQLPullRequest(Head, number: 43); // listed as the top of a three-layer stack, yet into main
        var github = Stacked(path => Paged(path, Stacks()), bottom: bottom, top: top, listed: [bottom, top]);
        var (posted, _, _) = JudgeStack(github, ["--all"]);

        Assert.Contains(posted, p => p.StartsWith($"{Head} success merge-rule ", StringComparison.Ordinal) && !p.Contains("Stack ", StringComparison.Ordinal));
        Assert.Contains(posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("same chain", true, "stack-check: yes #43 head=" + Head)]
    [InlineData("a layer pushed", false, "stack-check: no #43 reason=judged now it is failure: Stack: layer #42 moved or closed while it was judged")]
    [InlineData("a layer held", false, "stack-check: no #43 reason=judged now it is failure: Stack layer #42: Held by the label 'hold'")] // same heads, the success still standing
    [InlineData("no longer top", false, "stack-check: no #43 reason=#44 is now the top of its native stack")]
    [InlineData("unreadable", false, "stack-check: no #43 reason=couldn't read #43's native stack: gh: HTTP 502")]
    [InlineData("unexpected", false, "stack-check: no #43 reason=couldn't read #43's native stack: boom")]
    [InlineData("no success", false, "stack-check: no #43 reason=the status poster's merge-rule on abcdef0 is not a success for the chain ")]
    [InlineData("success for another chain", false, "stack-check: no #43 reason=the status poster's merge-rule on abcdef0 is not a success for the chain ")]
    [InlineData("rule off", false, "stack-check: no #43 reason=MERGE_RULE_STACK_TOPS is not on")]
    public void Check_stack_judges_the_stack_again_and_says_yes_only_if_it_passes_and_the_success_names_this_chain(string what, bool yes, string says)
    {
        var github = Stacked(_ => what switch
        {
            "a layer pushed" => Stacks(mid: Above),
            "no longer top" => Grown(),
            "unreadable" => throw new InvalidOperationException("gh: HTTP 502"),
            "unexpected" => throw new NullReferenceException("boom"),
            _ => Stacks(),
        }, top: what == "no success" ? null : what == "success for another chain" ? Standing().Replace(Chain, new string('0', 16), StringComparison.Ordinal) : Standing(), middle: what == "a layer held" ? Into(GraphQLPullRequest(Mid, number: 42, labels: ["hold"]), "layer-1") : null);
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
        var github = new FakeGitHub(prs[100], listed: [.. prs.Values.Where(p => p.Contains("\"baseRefName\":\"main\"", StringComparison.Ordinal))], byNumber: prs) { RestFor = path => Paged(path, listing) };
        var (posted, _, _) = JudgeStack(github, ["--all", "--coalesce", "--force-sweep"]); // as the workflow sweeps

        Assert.Equal(22 + 19, posted.Count(p => p.Contains(" success merge-rule ", StringComparison.Ordinal))); // every lowest layer, and the top of each stack of two or more
        // Measured Dec 18: 552 GraphQL queries and 336 REST reads (two queries and a compare per layer, each head listed and its
        // top read again before a post, two stacks reads per top, none per pull request into main). A change that reads each
        // layer more often than that fails here.
        Assert.InRange(github.Queries.Count, 450, 570);
        Assert.InRange(github.RestPaths.Count, 280, 350);
        Assert.Equal(1 + 3 * 19, github.RestPaths.Count(p => p.Contains("/stacks", StringComparison.Ordinal))); // the listing's one short page; each top's stack read again after each of its three judgements; none for a pull request into main
    }
}

using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public partial class MergeRuleTests
{
    sealed class SweepGitHub : IGitHub
    {
        readonly Dictionary<int, string> prs = new() { [42] = GraphQLPullRequest(Head), [7] = GraphQLPullRequest(Older, number: 7) };
        public FakeGitHub Inner { get; }
        public string? Marker { get; set; }
        public string MarkerState { get; set; } = "success";
        public string MarkerContext { get; set; } = "merge-rule-sweep";
        public string Creator { get; set; } = "github-actions[bot]";
        public DateTimeOffset? At { get; set; } = MainNow;
        public string Statuses { get; set; } = "[]";
        public bool Unreadable { get; set; }
        public bool FailPost { get; set; }
        public bool FailVerdict { get; set; }
        public bool FullStatuses { get; set; }
        public bool FullMarkerStatuses { get; set; }
        public bool FailMarkerRead { get; set; }
        public bool FailCheckpointRead { get; set; }
        public bool FailMainRead { get; set; }
        public int OldMarkerStatuses { get; set; }
        public int HeadStatusReads { get; private set; }
        public int MarkerPosts { get; private set; }
        public SweepGitHub(bool red = false, bool cut = false)
        {
            Inner = new(prs[42], byNumber: prs, listed: prs.Values.ToArray(), listFailsAfterFirstPage: cut,
                mainRuns: red ? MainRuns((1, "completed", "failure", 1)) : null);
        }
        public void MoveHead()
        {
            prs[7] = GraphQLPullRequest(new string('9', 40), number: 7);
            Inner.CurrentListed = prs.Values.ToArray();
        }
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) => Inner.GraphQL(query, variables);
        public JsonDocument Rest(string path)
        {
            if (FailMainRead && path.Contains("/actions/workflows/", StringComparison.Ordinal))
                throw new InvalidOperationException("fake main read failure");
            if (path.Contains("/pulls?state=open", StringComparison.Ordinal))
            {
                if (Unreadable) throw new InvalidOperationException("fake unreadable open list");
                return JsonDocument.Parse(JsonSerializer.Serialize(prs.Select(p =>
                {
                    using var doc = JsonDocument.Parse(p.Value);
                    var pr = doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest");
                    return new { number = p.Key, head = new { sha = pr.GetProperty("headRefOid").GetString() },
                        draft = false, labels = Array.Empty<object>(), updated_at = MainNow.ToString("O") };
                })));
            }
            if (path.Contains($"/commits/{MainCommit}/statuses", StringComparison.Ordinal))
            {
                if (FailMarkerRead) { FailMarkerRead = false; throw new InvalidOperationException("fake marker read failure"); }
                if (FailCheckpointRead) { FailCheckpointRead = false; throw new InvalidOperationException("fake checkpoint read failure"); }
                using var checkpoints = Inner.Rest(path.Split('?')[0]);
                var rows = checkpoints.RootElement.EnumerateArray().Select(s => s.Clone()).Cast<object>().ToList();
                if (Marker is not null)
                {
                    rows.Insert(0, new { context = MarkerContext, state = MarkerState, description = Marker,
                        created_at = At?.ToString("O"), creator = new { login = Creator } });
                    for (var i = 1; i < OldMarkerStatuses + MarkerPosts; i++) rows.Add(rows[0]);
                }
                if (FullMarkerStatuses) while (rows.Count < 100) rows.Add(rows[^1]);
                if (path.Contains("&page=", StringComparison.Ordinal))
                {
                    var page = int.Parse(path[(path.LastIndexOf('=') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
                    rows = rows.Skip((page - 1) * 100).Take(100).ToList();
                }
                return JsonDocument.Parse(JsonSerializer.Serialize(rows));
            }
            if (!path.Contains("/statuses", StringComparison.Ordinal)) return Inner.Rest(path);
            HeadStatusReads++;
            return JsonDocument.Parse(FullStatuses ? JsonSerializer.Serialize(Enumerable.Repeat(new
                { context = "merge-rule", state = "success", description = "bookkeeping", creator = new { login = "github-actions" } }, 100)) : Statuses);
        }
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl)
        {
            if (context != "merge-rule-sweep")
            {
                if (FailVerdict && context == "merge-rule") throw new InvalidOperationException("fake verdict post failure");
                Inner.PostStatus(slug, sha, state, context, description, targetUrl); return;
            }
            if (FailPost) throw new InvalidOperationException("fake marker post failure");
            if (OldMarkerStatuses + MarkerPosts >= 1000) throw new InvalidOperationException("GitHub status limit reached");
            Assert.Equal(MainCommit, sha);
            Marker = description; MarkerState = state; At = MainNow; MarkerPosts++;
        }
    }

    static (int Code, string Text) JudgeSweep(SweepGitHub github, string[]? args = null, bool post = true,
        Func<string, MergeRuleCommand.CheckoutFacts>? checkout = null)
    {
        var config = WriteConfig();
        try
        {
            File.WriteAllText(config, File.ReadAllText(config).Replace("posters: [danswett]", "posters: [danswett, agent-bridge-receipts]", StringComparison.Ordinal));
            var output = new StringWriter();
            var code = MergeRuleCommand.Run([.. args ?? ["--all", "--if-changed"], "--config", config, .. post ? new[] { "--post" } : []],
                output, github, checkout ?? OnMain, () => MainNow);
            return (code, output.ToString());
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void Sweep_marker_records_a_complete_judgement_and_unchanged_inputs_skip_without_GraphQL()
    {
        var github = new SweepGitHub();
        Assert.Equal(0, JudgeSweep(github).Code);
        Assert.Matches(@"\Amain=[0-9a-f]{16} heads=[0-9a-f]{16}\z", github.Marker!);
        var reads = github.Inner.Queries.Count;
        var posts = github.Inner.Posted.Count;
        github.FullMarkerStatuses = true;
        var again = JudgeSweep(github);
        Assert.Equal(0, again.Code);
        Assert.Contains("not judging", again.Text, StringComparison.Ordinal);
        Assert.Equal(reads, github.Inner.Queries.Count);
        Assert.Equal(posts, github.Inner.Posted.Count);
        Assert.Equal(1, github.MarkerPosts);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("head")]
    [InlineData("corrupt")]
    [InlineData("forged")]
    [InlineData("pending")]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("no-time")]
    [InlineData("receipt")]
    [InlineData("receipt-repost")]
    [InlineData("unreadable")]
    [InlineData("generation")]
    [InlineData("truncated")]
    public void Sweep_changed_or_untrusted_inputs_are_rejudged_even_with_coalescing(string change)
    {
        var github = new SweepGitHub();
        string Receipts(bool repost) => JsonSerializer.Serialize(new object[]
        {
            new { id = repost ? 3 : 1, context = "independent-review", state = "failure", description = "not clean", creator = new { login = "agent-bridge-receipts[bot]" } },
            new { id = 2, context = "independent-review", state = "success", description = "clean", creator = new { login = "danswett" } },
        }.OrderByDescending(s => JsonSerializer.SerializeToElement(s).GetProperty("id").GetInt32()));
        if (change == "receipt-repost") github.Statuses = Receipts(false);
        JudgeSweep(github);
        var reads = github.Inner.Queries.Count;
        switch (change)
        {
            case "main": github.Inner.CurrentRuns = MainRuns((2, "completed", "failure", 1)); break;
            case "head": github.MoveHead(); break;
            case "corrupt": github.Marker = "main=invalid heads=invalid"; break;
            case "forged": github.Creator = "impostor"; break;
            case "pending": github.MarkerState = "pending"; break;
            case "expired": github.At = MainNow.AddHours(-1); break;
            case "future": github.At = MainNow.AddMinutes(1); break;
            case "no-time": github.At = null; break;
            case "receipt": github.Statuses = """[{"id":1,"context":"independent-review","state":"failure","description":"not clean","creator":{"login":"danswett"}}]"""; break;
            case "receipt-repost": github.Statuses = Receipts(true); break;
            case "unreadable": github.Unreadable = true; break;
            case "generation": github.Inner.Checkpoints.Add((MainCommit, "pending", github.Inner.Checkpoints.Last().Generation)); break;
            case "truncated": github.FullStatuses = true; break;
        }
        var result = JudgeSweep(github, ["--all", "--if-changed", "--coalesce"]);
        Assert.Equal(0, result.Code);
        Assert.DoesNotContain("not judging", result.Text, StringComparison.Ordinal);
        Assert.True(github.Inner.Queries.Count > reads);
        if (change == "expired")
            Assert.Contains("not judging", JudgeSweep(github).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Sweep_red_main_widens_once_then_stays_scoped_until_main_changes()
    {
        var github = new SweepGitHub(red: true);
        Assert.Contains("judging every open pull request", JudgeSweep(github, ["--pr", "42"]).Text, StringComparison.Ordinal);
        var reads = github.Inner.NumbersRead.Count(n => n == 7);
        Assert.DoesNotContain("judging every open pull request", JudgeSweep(github, ["--pr", "42"]).Text, StringComparison.Ordinal);
        Assert.Equal(reads, github.Inner.NumbersRead.Count(n => n == 7));
        github.Inner.CurrentRuns = MainRuns((2, "completed", "failure", 1));
        Assert.Contains("judging every open pull request", JudgeSweep(github, ["--pr", "42"]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Sweep_dry_incomplete_and_failed_marker_posts_never_suppress_the_next_judgement()
    {
        var dry = new SweepGitHub();
        JudgeSweep(dry, post: false);
        Assert.Null(dry.Marker);
        var cut = new SweepGitHub(cut: true);
        Assert.Equal(1, JudgeSweep(cut).Code);
        Assert.Null(cut.Marker);
        var failed = new SweepGitHub { FailPost = true };
        Assert.Contains("sweep marker not posted", JudgeSweep(failed).Text, StringComparison.Ordinal);
        Assert.Null(failed.Marker);
        Assert.DoesNotContain("not judging", JudgeSweep(failed).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sweep_force_override_and_bookkeeping_status_preserve_judgement(bool force)
    {
        var unmarked = new SweepGitHub();
        JudgeSweep(unmarked, ["--all", .. force ? new[] { "--coalesce", "--force-sweep" } : []]);
        Assert.Equal(0, unmarked.HeadStatusReads);
        Assert.Null(unmarked.Marker);
        var github = new SweepGitHub();
        JudgeSweep(github);
        Assert.DoesNotContain("not judging", JudgeSweep(github, ["--all", "--if-changed", "--coalesce", "--force-sweep"]).Text, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head, extraStatuses:
            [new { context = "merge-rule-sweep", state = "FAILURE", description = "marker", createdAt = MainNow.ToString("O"), creator = new { login = "github-actions" } }]));
        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);
        Assert.DoesNotContain(facts.Checks, c => c.Name == "merge-rule-sweep");
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(false, true, false, true, false)]
    [InlineData(false, true, false, true, true)]
    [InlineData(true, true, false, true, true)]
    public void Sweep_failed_marker_invalidation_leaves_pending_generation_and_cannot_skip_recovery(bool scoped, bool unreadable, bool legacy, bool checkpointUnreadable, bool mainUnreadable)
    {
        var github = new SweepGitHub(red: legacy);
        JudgeSweep(github);
        github.FailPost = !checkpointUnreadable; github.FailVerdict = true;
        github.FailMarkerRead = unreadable;
        github.FailCheckpointRead = checkpointUnreadable;
        github.FailMainRead = mainUnreadable;
        Assert.Equal(1, JudgeSweep(github, [.. scoped ? new[] { "--pr", "42" } : ["--all"],
            .. legacy ? [] : new[] { "--coalesce", "--force-sweep" }]).Code);
        Assert.Equal(checkpointUnreadable ? "success" : "pending", github.Inner.Checkpoints.Last().State);
        if (checkpointUnreadable) Assert.Equal("pending", github.MarkerState);
        github.FailPost = github.FailVerdict = github.FailMainRead = false;
        var reads = github.Inner.Queries.Count;
        var recovery = JudgeSweep(github, legacy ? ["--pr", "42"] : null);
        if (legacy) Assert.Contains("judging every open pull request", recovery.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("not judging", recovery.Text, StringComparison.Ordinal);
        Assert.True(github.Inner.Queries.Count > reads);
    }

    [Fact]
    public void Sweep_non_main_evaluator_never_reads_or_writes_a_marker()
    {
        var github = new SweepGitHub();
        JudgeSweep(github, ["--all", "--if-changed", "--allow-non-main"], checkout: _ => new(Head, MainCommit, false));
        Assert.Null(github.Marker);
        Assert.DoesNotContain(github.Inner.RestPaths, p => p.Contains($"/commits/{Head}/statuses", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(999, "success", true, false)]
    [InlineData(1000, "pending", true, false)]
    [InlineData(1000, "success", false, false)]
    [InlineData(999, "success", true, true)]
    [InlineData(1000, "pending", true, true)]
    public void Sweep_checkpoint_budget_retains_pending_without_appending_completions(int used, string state, bool invalidates, bool uppercase)
    {
        var github = new SweepGitHub();
        Assert.Equal(0, JudgeSweep(github).Code);
        github.OldMarkerStatuses = used - github.MarkerPosts;
        github.MarkerState = state;
        if (uppercase) github.MarkerContext = "MERGE-RULE-SWEEP";
        var posts = github.MarkerPosts;
        var result = JudgeSweep(github, ["--all", "--coalesce", "--force-sweep"]);
        Assert.Equal(invalidates ? 0 : 1, result.Code);
        Assert.Contains("merge-rule-sweep status budget", result.Text, StringComparison.Ordinal);
        Assert.Equal(posts + (used == 999 ? 1 : 0), github.MarkerPosts);
        Assert.Equal(invalidates ? "pending" : "success", github.MarkerState);
        posts = github.MarkerPosts;
        result = JudgeSweep(github, ["--all", "--coalesce", "--force-sweep"]);
        Assert.Equal(invalidates ? 0 : 1, result.Code);
        Assert.Equal(posts, github.MarkerPosts);
        Assert.DoesNotContain("not judging", result.Text, StringComparison.Ordinal);
    }
}

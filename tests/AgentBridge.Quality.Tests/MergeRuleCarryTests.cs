using System.Text.Json;

namespace AgentBridge.Quality.Tests;

// merge-rule --carry (publication barrier, S-A). Engineering, Dec 17: "S-A carries under conditions 2 to 5, i.e. exactly
// when a sweep would record the same generation, and the status says carried." MainCommit is C, the squash of #7 onto Parent (M).
public partial class MergeRuleTests
{
    const string Parent = "2222222123456789abcdef0123456789abcdef02", Other = "3333333123456789abcdef0123456789abcdef03";

    sealed class Posts(IGitHub inner) : IGitHub
    {
        public List<string> Made { get; } = [];
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) => inner.GraphQL(query, variables);
        public JsonDocument Rest(string path) => inner.Rest(path);
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl)
        {
            Made.Add($"{sha} {state} {context} {description} {targetUrl}");
            inner.PostStatus(slug, sha, state, context, description, targetUrl);
        }
    }

    // The generation of the fake's default main, as a sweep records it.
    static string Recorded(string config) => RecordMain(new FakeGitHub(GraphQLPullRequest(Head)), config)[^1].Generation;

    static (int Exit, string Log, FakeGitHub GitHub, Posts Posts) Carry(string config, string generation, string change = "", string[]? extra = null)
    {
        var checkpoint = change == "no-checkpoint" ? "[]" : JsonSerializer.Serialize(new[] { new { context = "merge-rule-generation",
            state = change == "failed-checkpoint" ? "failure" : "success", description = change == "other-checkpoint" ? new string('f', 64) : generation,
            creator = new { login = change == "foreign-checkpoint" ? "someone" : "github-actions[bot]" } } });
        var parents = change switch { "two-parents" => new[] { Parent, Other }, "other-parent" => [Other], _ => [Parent] };
        var github = new FakeGitHub(GraphQLPullRequest(Head), statuses: checkpoint, mainHead: change == "main-moved" ? Other : MainCommit)
            { CommitHistoryFor = _ => JsonSerializer.Serialize(new[] { new { sha = MainCommit, parents = parents.Select(sha => new { sha }) } }) };
        if (change == "evidence") github.CurrentRuns = MainRuns((2, "completed", "failure", 1));
        if (change == "unreadable") github.MainError = "gh: HTTP 502";
        var posts = new Posts(github);
        using var log = new StringWriter();
        var exit = MergeRuleCommand.Run(["--sha", MainCommit, "--carry", $"{Parent},7,{generation}", "--target-url", "https://run/1", "--config", config, .. extra ?? ["--post"]],
            log, posts, _ => change == "not-mains" ? new(Parent, Other, Dirty: false) : new(Parent, Parent, Dirty: false));
        return (exit, log.ToString(), github, posts);
    }

    // Conditions 2 to 4 hold: one status, on the merge commit, the pending checkpoint a sweep would post first, its description
    // the bare generation arm-check and every writer match, its target_url saying it was carried, from which main, by which PR.
    [Fact]
    public void It_carries_the_generation_to_the_merge_commit_as_the_pending_checkpoint_a_sweep_would_post_and_says_carried()
    {
        var config = WriteConfig();
        try
        {
            var generation = Recorded(config);
            var (exit, log, github, posts) = Carry(config, generation);

            Assert.Equal(0, exit);
            Assert.Equal($"{MainCommit} pending merge-rule-generation {generation} https://run/1?carried-from={Parent}&pr=7&generation={generation[..16]}", Assert.Single(posts.Made));
            Assert.Equal([(MainCommit, "pending", generation)], github.Checkpoints);
            Assert.Empty(github.Posted);
            Assert.Empty(github.Queries);
            Assert.Contains($"carry: yes generation {generation[..16]} carried from 2222222 to 1111111 by #7", log, StringComparison.Ordinal);

            // "A full sweep replaces carried statuses as before": on the merge commit as main, it takes the carried pending as
            // its own invalidation, judges, and records success under its own run.
            MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--target-url", "https://run/2", "--config", config], new StringWriter(), posts, OnMain);
            Assert.Equal([(MainCommit, "pending", generation), (MainCommit, "success", generation)], github.Checkpoints);
            Assert.Equal($"{MainCommit} success merge-rule-generation {generation} https://run/2", posts.Made[^1]);
        }
        finally { File.Delete(config); }
    }

    // Never otherwise, and then nothing is posted: another parent or a second one (condition 2), main moved past the commit,
    // main's evidence re-read hashing to another generation or unreadable (condition 3), M's checkpoint missing, not the
    // status poster's, failed or naming another generation, an evaluator that is not main's.
    [Theory]
    [InlineData("two-parents", 1, "only parent is not 2222222")]
    [InlineData("other-parent", 1, "only parent is not 2222222")]
    [InlineData("main-moved", 1, "main has moved past 1111111")]
    [InlineData("evidence", 1, "main's evidence now hashes to generation ")]
    [InlineData("unreadable", 1, "main's CI could not be read")]
    [InlineData("no-checkpoint", 1, "2222222's checkpoint does not name generation ")]
    [InlineData("foreign-checkpoint", 1, "2222222's checkpoint does not name generation ")]
    [InlineData("failed-checkpoint", 1, "2222222's checkpoint does not name generation ")]
    [InlineData("other-checkpoint", 1, "2222222's checkpoint does not name generation ")]
    [InlineData("not-mains", 2, "Refusing: these aren't origin/main's evaluator and rules")]
    public void It_carries_nothing_unless_a_sweep_would_record_the_same_generation_on_that_commit(string change, int exit, string logged)
    {
        var config = WriteConfig();
        try
        {
            var run = Carry(config, Recorded(config), change);

            Assert.Equal(exit, run.Exit);
            Assert.Contains(logged, run.Log, StringComparison.Ordinal);
            Assert.Empty(run.Posts.Made);
        }
        finally { File.Delete(config); }
    }

    // It is one write by design: it needs --post and the commit, and refuses to be a judging run or a non-main one.
    [Theory]
    [InlineData]
    [InlineData("--post", "--coalesce")]
    [InlineData("--post", "--allow-non-main")]
    public void A_carry_is_never_a_dry_run_a_judging_run_or_a_non_main_run(params string[] extra)
    {
        var config = WriteConfig();
        try { Assert.Contains("--carry MAIN,PR,GENERATION needs", Assert.ThrowsAny<ArgumentException>(() => Carry(config, Recorded(config), extra: extra)).Message, StringComparison.Ordinal); }
        finally { File.Delete(config); }
    }

    // Rule inputs, defined once: every sensitive path (the evaluator's linked sources among them, CatalogTests) and every global trigger.
    [Fact]
    public void Rule_inputs_are_every_sensitive_path_and_every_global_trigger()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var config = MergeRuleConfig.Load(Path.Combine(root, "quality", "merge-rule.yml"));
        var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));
        static string Sample(string glob) => glob.Replace("**/", "a/", StringComparison.Ordinal).Replace("**", "b/c.x", StringComparison.Ordinal).Replace("*", "d", StringComparison.Ordinal);

        Assert.All(config.SensitivePaths.Concat(catalog.GlobalTriggers), glob =>
            Assert.Equal([Sample(glob)], MergeRuleCommand.RuleInputs(config, catalog, ["src/AgentBridge.Fleet/Launch.cs", Sample(glob), Sample(glob)])));
        Assert.Empty(MergeRuleCommand.RuleInputs(config, catalog, ["src/AgentBridge.Fleet/Launch.cs", "docs/design/merge-queue.md", "README.md"]));
        Assert.Equal(5, MergeRuleCommand.RuleInputs(config, catalog, ["quality/x.yml", "tools/AgentBridge.Quality/X.cs", ".github/workflows/x.yml", ".gitattributes", "AGENTS.md"]).Count);
        Assert.Empty(MergeRule.SensitiveFiles(config, [".gitattributes"]));
        Assert.DoesNotContain(catalog.GlobalTriggers, trigger => new Glob(trigger, ignoreCase: true).IsMatch("AGENTS.md"));
    }
}

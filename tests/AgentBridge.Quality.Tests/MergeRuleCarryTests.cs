using System.Text.Json;

namespace AgentBridge.Quality.Tests;

// merge-rule --carry (publication barrier, S-A). Engineering, Dec 17: "S-A carries under conditions 2 to 5, i.e. exactly
// when a sweep would record the same generation, and the status says carried." MainCommit is C, the squash of #7 onto Parent (M).
public partial class MergeRuleTests
{
    const string Parent = "2222222123456789abcdef0123456789abcdef02", Other = "3333333123456789abcdef0123456789abcdef03";

    // GitHub as the fake has it, plus C as GitHub stores it (its parents and files, a page at a time), and every post made.
    sealed class Carrying(IGitHub inner, Func<int, string?> commitPage) : IGitHub
    {
        public List<string> Made { get; } = [];
        public List<string> Read { get; } = [];
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) => inner.GraphQL(query, variables);
        public JsonDocument Rest(string path)
        {
            Read.Add(path);
            return path.Contains($"/commits/{MainCommit}?per_page=100&page=", StringComparison.Ordinal)
                ? JsonDocument.Parse(commitPage(int.Parse(path[(path.LastIndexOf('=') + 1)..], System.Globalization.CultureInfo.InvariantCulture)) ?? throw new InvalidOperationException("gh: HTTP 502"))
                : inner.Rest(path);
        }
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl)
        {
            Made.Add($"{sha} {state} {context} {description} {targetUrl}");
            inner.PostStatus(slug, sha, state, context, description, targetUrl);
        }
    }

    // The test rules beside a catalog, as quality/ holds them: docs/old.md is sensitive, global.json a global trigger.
    static string CarryRules()
    {
        var directory = Directory.CreateTempSubdirectory("carry-").FullName;
        var written = WriteConfig();
        File.Move(written, Path.Combine(directory, "merge-rule.yml"));
        File.WriteAllText(Path.Combine(directory, "catalog.yml"), "global_triggers: [global.json]\n");
        return Path.Combine(directory, "merge-rule.yml");
    }

    static string Changed(string name, string? previous = null) => JsonSerializer.Serialize(previous is null ? new { filename = name } : (object)new { filename = name, previous_filename = previous, status = "renamed" });

    static (int Exit, string Log, FakeGitHub GitHub, Carrying Calls) Carry(string config, string generation, string change = "", string? files = null, string? spec = null, string[]? extra = null)
    {
        var checkpoint = change == "no-checkpoint" ? "[]" : JsonSerializer.Serialize(new[] { new { context = "merge-rule-generation",
            state = change == "failed-checkpoint" ? "failure" : "success", description = change == "other-checkpoint" ? new string('f', 64) : generation,
            creator = new { login = change == "foreign-checkpoint" ? "someone" : "github-actions[bot]" } } });
        var parents = change switch { "two-parents" => new[] { Parent, Other }, "other-parent" => [Other], _ => [Parent] };
        string Page(string list) => $$"""{"sha":"{{MainCommit}}","parents":{{JsonSerializer.Serialize(parents.Select(sha => new { sha }))}},"files":[{{list}}]}""";
        var full = string.Join(',', Enumerable.Range(0, 100).Select(i => Changed($"src/a{i}.cs")));
        var github = new FakeGitHub(GraphQLPullRequest(Head), statuses: checkpoint, mainHead: change == "main-moved" ? Other : MainCommit);
        if (change == "evidence") github.CurrentRuns = MainRuns((2, "completed", "failure", 1));
        if (change == "unreadable") github.MainError = "gh: HTTP 502";
        if (change.StartsWith("recorded-", StringComparison.Ordinal)) github.Checkpoints.Add((MainCommit, "pending", change == "recorded-same" ? generation : new string('e', 64)));
        var calls = new Carrying(github, page => change switch
        {
            "no-pages" => null,
            "second-page" => page == 1 ? Page(full) : Page(files ?? Changed("src/b.cs")),
            "second-page-fails" => page == 1 ? Page(full) : null,
            "endless" => Page(full),
            _ => Page(files ?? Changed("src/AgentBridge.Fleet/Launch.cs")),
        });
        using var log = new StringWriter();
        var exit = MergeRuleCommand.Run(["--sha", MainCommit, "--carry", spec ?? $"{Parent},7,{generation}", "--target-url", "https://run/1", "--config", config, .. extra ?? ["--post"]],
            log, calls, _ => change == "not-mains" ? new(Parent, Other, Dirty: false) : new(Parent, Parent, Dirty: false));
        return (exit, log.ToString(), github, calls);
    }

    static string Recorded(string config) => RecordMain(new FakeGitHub(GraphQLPullRequest(Head)), config)[^1].Generation;

    // Conditions 2 to 4 hold and C has no checkpoint: one status, on the merge commit, the pending checkpoint a sweep would post
    // first, its description the bare generation arm-check and every writer match, its target_url saying it was carried, from
    // which main, by which pull request. No head is judged, and the pull request is never read: its number is only named.
    [Fact]
    public void It_carries_the_generation_to_the_merge_commit_as_the_pending_checkpoint_a_sweep_would_post_and_says_carried()
    {
        var config = CarryRules();
        var generation = Recorded(config);
        var (exit, log, github, calls) = Carry(config, generation);

        Assert.Equal(0, exit);
        Assert.Equal($"{MainCommit} pending merge-rule-generation {generation} https://run/1?carried-from={Parent}&pr=7&generation={generation[..16]}", Assert.Single(calls.Made));
        Assert.Equal([(MainCommit, "pending", generation)], github.Checkpoints);
        Assert.Empty(github.Posted);
        Assert.Empty(github.Queries);
        Assert.DoesNotContain(calls.Read, path => path.Contains("/pulls", StringComparison.Ordinal));
        Assert.Equal($"repos/danswett/agent-bridge/commits/{MainCommit}/statuses?per_page=100&page=1", calls.Read[^1]);
        Assert.Contains($"carry: yes generation {generation[..16]} carried from 2222222 to 1111111 by #7", log, StringComparison.Ordinal);

        // "A full sweep replaces carried statuses as before": it takes the carried pending as its invalidation and records success.
        MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--target-url", "https://run/2", "--config", config], new StringWriter(), calls, OnMain);
        Assert.Equal([(MainCommit, "pending", generation), (MainCommit, "success", generation)], github.Checkpoints);
        Assert.Equal($"{MainCommit} success merge-rule-generation {generation} https://run/2", calls.Made[^1]);
    }

    // A condition that does not hold posts nothing and is not a failure (exit 0; the sweep records that main): another parent
    // or a second one, main moved past the commit, main's evidence hashing to another generation, M's checkpoint missing, not
    // the status poster's, failed or naming another generation. And C already recorded, at this generation or another: that
    // checkpoint is a sweep's and newer than this run's read of main, so posting over it could put back a generation main left.
    [Theory]
    [InlineData("two-parents", "only parent is not 2222222")]
    [InlineData("other-parent", "only parent is not 2222222")]
    [InlineData("main-moved", "main has moved past 1111111")]
    [InlineData("evidence", "superseded: main's evidence now hashes to generation ")]
    [InlineData("no-checkpoint", "2222222's checkpoint does not name generation ")]
    [InlineData("foreign-checkpoint", "2222222's checkpoint does not name generation ")]
    [InlineData("failed-checkpoint", "2222222's checkpoint does not name generation ")]
    [InlineData("other-checkpoint", "2222222's checkpoint does not name generation ")]
    [InlineData("recorded-other", "already-recorded: 1111111 has a checkpoint")]
    [InlineData("recorded-same", "already-recorded: 1111111 has a checkpoint")]
    public void It_carries_nothing_unless_a_sweep_would_record_the_same_generation_on_a_commit_with_no_checkpoint(string change, string logged)
    {
        var config = CarryRules();
        var run = Carry(config, Recorded(config), change);

        Assert.Equal(0, run.Exit);
        Assert.Contains("carry: no reason=" + (logged.StartsWith("only", StringComparison.Ordinal) ? "1111111's " : "") + logged, run.Log, StringComparison.Ordinal);
        Assert.Empty(run.Calls.Made);
    }

    // Condition 2 from the immutable pair alone: what C changed against its one parent, every page, each entry by its name
    // and its previous name. A rule input under either refuses; so does a diff that can't be read whole.
    [Theory]
    [InlineData("", "docs/old.md", null, 0, "rule-input docs/old.md")]
    [InlineData("", "global.json", null, 0, "rule-input global.json")]
    [InlineData("", "src/New.cs", "docs/old.md", 0, "rule-input docs/old.md")]
    [InlineData("", "src/New.cs", "global.json", 0, "rule-input global.json")]
    [InlineData("second-page", "docs/old.md", null, 0, "rule-input docs/old.md")]
    [InlineData("second-page", "src/b.cs", null, 0, "carry: yes")]
    [InlineData("second-page-fails", "src/b.cs", null, 1, "paths-unreadable: gh: HTTP 502")]
    [InlineData("no-pages", "src/b.cs", null, 1, "paths-unreadable: gh: HTTP 502")]
    [InlineData("endless", "src/b.cs", null, 0, "paths-unreadable: the merge changed 3,000 files or more")]
    [InlineData("", null, null, 0, "paths-unreadable: the merge commit names no changed file")]
    public void The_paths_are_the_merge_commits_own_and_a_rule_input_or_an_unreadable_diff_carries_nothing(string change, string? path, string? previous, int exit, string logged)
    {
        var config = CarryRules();
        var run = Carry(config, Recorded(config), change, files: path is null ? "" : Changed(path, previous));

        Assert.Equal(exit, run.Exit);
        Assert.Contains(logged, run.Log, StringComparison.Ordinal);
        Assert.Equal(logged == "carry: yes" ? 1 : 0, run.Calls.Made.Count);
        Assert.DoesNotContain(run.Calls.Read, read => read.Contains("/pulls", StringComparison.Ordinal));
    }

    // What it is handed is text it does not trust: a wrong shape is "carry: no" and a failed run, never a post. So are an
    // unreadable main and an evaluator that is not main's; and it refuses to be a dry run, a judging run or a non-main one.
    [Theory]
    [InlineData("", "2222222,7,GENERATION", 1, "carry: no reason=malformed-input")]
    [InlineData("", "PARENT,7x,GENERATION", 1, "carry: no reason=malformed-input")]
    [InlineData("", "PARENT,0,GENERATION", 1, "carry: no reason=malformed-input")]
    [InlineData("", "PARENT,7,0123", 1, "carry: no reason=malformed-input")]
    [InlineData("", "PARENT,7,0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", 1, "carry: no reason=malformed-input")]
    [InlineData("", "PARENT,7,GENERATION,extra", 1, "carry: no reason=malformed-input")]
    [InlineData("", "COMMIT,7,GENERATION", 1, "carry: no reason=malformed-input")]
    [InlineData("", "OTHER,7,GENERATION", 0, "carry: no reason=1111111's only parent is not 3333333")]
    [InlineData("unreadable", "PARENT,7,GENERATION", 1, "carry: no reason=main's CI could not be read")]
    [InlineData("not-mains", "PARENT,7,GENERATION", 2, "Refusing: these aren't origin/main's evaluator and rules")]
    public void A_wrong_or_malformed_input_is_only_ever_a_refusal(string change, string spec, int exit, string logged)
    {
        var config = CarryRules();
        var generation = Recorded(config);
        var run = Carry(config, generation, change, spec: spec.Replace("PARENT", Parent, StringComparison.Ordinal).Replace("OTHER", Other, StringComparison.Ordinal)
            .Replace("COMMIT", MainCommit, StringComparison.Ordinal).Replace("GENERATION", generation, StringComparison.Ordinal));

        Assert.Equal(exit, run.Exit);
        Assert.Contains(logged, run.Log, StringComparison.Ordinal);
        Assert.Empty(run.Calls.Made);
        foreach (var extra in new[] { Array.Empty<string>(), ["--post", "--coalesce"], ["--post", "--allow-non-main"] })
            Assert.Contains("--carry MAIN,PR,GENERATION needs", Assert.ThrowsAny<ArgumentException>(() => Carry(config, generation, extra: extra)).Message, StringComparison.Ordinal);
    }

    // Late carry (Eng Lead, Dec 18): main's CI fails (G2, recorded), then a late G1 success checkpoint arrives on the same
    // commit. The merge step's recompute hashes main's evidence as a sweep does, so it reads G2, not the checkpoint's G1, and
    // refuses (MergeStepTests); the next coalesced sweep sees G1 is not its generation and restores G2.
    [Fact]
    public void A_late_G1_success_over_a_failed_G2_is_refused_by_the_recompute_and_restored_by_the_sweep()
    {
        var config = CarryRules();
        var g1 = Recorded(config);
        Assert.Equal(g1, MergeRuleCommand.MainGeneration(new FakeGitHub(GraphQLPullRequest(Head)), config, "danswett/agent-bridge", _ => null, new StringWriter()));
        var github = new FakeGitHub(GraphQLPullRequest(Head), listed: []) { CurrentRuns = MainRuns((2, "completed", "failure", 1)) };
        MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--config", config], new StringWriter(), github, OnMain);
        var g2 = github.Checkpoints[^1].Generation;
        Assert.NotEqual(g1, g2);

        github.Checkpoints.Add((MainCommit, "success", g1));
        Assert.Equal(g2, MergeRuleCommand.MainGeneration(github, config, "danswett/agent-bridge", _ => null, new StringWriter()));

        using var log = new StringWriter();
        MergeRuleCommand.Run(["--all", "--coalesce", "--post", "--config", config], log, github, OnMain);
        var restored = github.Checkpoints.Skip(github.Checkpoints.LastIndexOf((MainCommit, "success", g1)) + 1).ToList();
        Assert.Equal([(MainCommit, "pending", g2), (MainCommit, "success", g2)], restored);
        Assert.Contains($"merge-rule: restoring generation {g2[..16]} over {g1[..16]}, which main's evidence no longer hashes to.", log.ToString(), StringComparison.Ordinal);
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

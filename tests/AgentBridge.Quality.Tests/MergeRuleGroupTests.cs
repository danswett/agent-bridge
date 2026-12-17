using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Quality;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>Merge queue slice 2 (docs/design/merge-queue.md §3.3): merge-rule judges a queue group's head.</summary>
public sealed class MergeRuleGroupTests
{
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    static readonly string ConfigPath = Path.Combine(Root, "quality", "merge-rule.yml");
    static readonly MergeRuleConfig Config = MergeRuleConfig.Load(ConfigPath);
    static readonly string Generation = new('9', 64);
    static readonly string Group1 = new('1', 40), Group2 = new('2', 40), Base = new('b', 40);
    static string Ref(int pr) => $"gh-readonly-queue/main/pr-{pr}-{Base}";

    static JsonObject Entry(int position, int pr, string group, string? poster = null, string state = "SUCCESS",
        string generation = "9999999999999999", string prState = "OPEN", bool moved = false) => new()
    {
        ["position"] = position,
        ["state"] = "QUEUED",
        ["headCommit"] = new JsonObject { ["oid"] = group },
        ["pullRequest"] = new JsonObject
        {
            ["number"] = pr,
            ["state"] = prState,
            ["headRefOid"] = new string('a', 39) + pr % 10,
            ["commits"] = new JsonObject
            {
                ["nodes"] = new JsonArray(new JsonObject
                {
                    ["commit"] = new JsonObject
                    {
                        ["oid"] = moved ? new string('c', 40) : new string('a', 39) + pr % 10,
                        ["status"] = new JsonObject
                        {
                            ["context"] = new JsonObject
                            {
                                ["state"] = state,
                                ["targetUrl"] = $"https://example.test/run/1?generation={generation}",
                                ["creator"] = new JsonObject { ["login"] = poster ?? Config.StatusPoster },
                            },
                        },
                    },
                }),
            },
        },
    };

    static JsonObject Repository(int? totalCount, params JsonObject[] entries) => new()
    {
        ["main"] = new JsonObject
        {
            ["target"] = new JsonObject
            {
                ["oid"] = new string('d', 40),
                ["status"] = new JsonObject
                {
                    ["context"] = new JsonObject
                    {
                        ["state"] = "SUCCESS",
                        ["description"] = Generation,
                        ["creator"] = new JsonObject { ["login"] = Config.StatusPoster },
                    },
                },
            },
        },
        ["mergeQueue"] = new JsonObject
        {
            ["entries"] = new JsonObject { ["totalCount"] = totalCount ?? entries.Length, ["nodes"] = new JsonArray(entries) },
        },
    };

    static (bool Success, string Verdict) Judge(JsonObject repository, string sha = Group2Sha, int top = 8) =>
        MergeRuleCommand.JudgeMergeGroup(Config, JsonDocument.Parse(repository.ToJsonString()).RootElement, sha, top);

    const string Group2Sha = "2222222222222222222222222222222222222222";

    [Fact]
    public void Every_pr_up_to_the_group_green_on_the_current_generation_is_success()
    {
        // #8's group commit carries #7 (ahead of it); #9, behind it, isn't in it and doesn't count.
        var (success, verdict) = Judge(Repository(null, Entry(2, 8, Group2), Entry(1, 7, Group1), Entry(3, 9, new string('3', 40), state: "FAILURE")));
        Assert.True(success, verdict);
        Assert.Equal("every PR in the group (#7, #8) has a current merge-rule success", verdict);
    }

    public static TheoryData<JsonObject, string> NotGreen() => new()
    {
        { Repository(null, Entry(1, 7, Group1, state: "PENDING"), Entry(2, 8, Group2)), "#7 has no merge-rule success" },
        { Repository(null, Entry(1, 7, Group1, poster: "someone-else"), Entry(2, 8, Group2)), "#7 has no merge-rule success" },
        { Repository(null, Entry(1, 7, Group1), Entry(2, 8, Group2, generation: "8888888888888888")), "#8 has a merge-rule success judged against generation 8888888888888888" },
        { Repository(null, Entry(1, 7, Group1, prState: "CLOSED"), Entry(2, 8, Group2)), "#7 is CLOSED" },
        { Repository(null, Entry(1, 7, Group1), Entry(2, 8, Group2, moved: true)), "#8 has a head that moved" },
        { Repository(null, Entry(1, 7, Group1)), "no entry in main's merge queue is built on" },
        { Repository(null, Entry(1, 8, Group1), Entry(2, 7, Group2)), "the queue ref names #8, but" },
        { Repository(101, Entry(1, 7, Group1), Entry(2, 8, Group2)), "lists 101 entries" },
        // Fails closed: an empty queue, or a PR head pushed to a queue-named branch (no entry is built on it).
        { Repository(null), "no entry in main's merge queue is built on" },
        { Repository(1), "lists 1 entries" },
    };

    [Fact]
    public void A_pr_head_pushed_to_a_queue_named_branch_fails_the_group()
    {
        // #8 is queued, but the CI run is on #8's own head, not the group commit GitHub built for it.
        var (success, verdict) = Judge(Repository(null, Entry(1, 8, Group2)), sha: new string('a', 39) + "8");
        Assert.False(success);
        Assert.StartsWith("no entry in main's merge queue is built on ", verdict, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(NotGreen))]
    public void Any_pr_in_the_group_not_provably_green_fails_the_group(JsonObject repository, string reason)
    {
        var (success, verdict) = Judge(repository);
        Assert.False(success);
        Assert.Contains(reason, verdict, StringComparison.Ordinal);
    }

    [Fact]
    public void No_current_generation_or_no_queue_fails_the_group()
    {
        var repository = Repository(null, Entry(1, 8, Group2));
        repository["main"]!["target"]!["status"] = null;
        Assert.False(Judge(repository).Success);
        var unqueued = Repository(null, Entry(1, 8, Group2));
        unqueued["mergeQueue"] = null;
        Assert.Equal((false, "main has no merge queue"), Judge(unqueued));
    }

    sealed class FakeGitHub(JsonObject repository) : IGitHub
    {
        public List<(string Sha, string State, string Description)> Posted { get; } = [];
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) =>
            query == MergeRuleCommand.MergeGroupQuery ? JsonDocument.Parse(new JsonObject { ["data"] = new JsonObject { ["repository"] = repository.DeepClone() } }.ToJsonString())
            : throw new InvalidOperationException("unexpected GraphQL read");
        public JsonDocument Rest(string path) => throw new InvalidOperationException($"unexpected read {path}");
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl)
        {
            Assert.Equal(("example/repo", MergeRule.StatusContext), (slug, context));
            Posted.Add((sha, state, description));
        }
    }

    static int Run(FakeGitHub github, params string[] args)
    {
        var head = new string('e', 40);
        return MergeRuleCommand.Run([.. args, "--config", ConfigPath, "--slug", "example/repo", "--post"], TextWriter.Null, github,
            _ => new MergeRuleCommand.CheckoutFacts(head, head, false));
    }

    [Fact]
    public void A_group_run_posts_its_verdict_on_the_group_head()
    {
        var green = new FakeGitHub(Repository(null, Entry(1, 7, Group1), Entry(2, 8, Group2)));
        Assert.Equal(0, Run(green, "--merge-group", Group2Sha, "--ref", Ref(8)));
        Assert.Equal((Group2Sha, "success"), (green.Posted.Single().Sha, green.Posted.Single().State));

        var red = new FakeGitHub(Repository(null, Entry(1, 7, Group1, state: "FAILURE"), Entry(2, 8, Group2)));
        Assert.Equal(0, Run(red, "--merge-group", Group2Sha, "--ref", Ref(8)));
        Assert.Equal((Group2Sha, "failure"), (red.Posted.Single().Sha, red.Posted.Single().State));
        Assert.StartsWith("#7 has no merge-rule success on ", red.Posted.Single().Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--merge-group", "2222222", "--ref", "gh-readonly-queue/main/pr-8-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("--merge-group", "2222222222222222222222222222222222222222", "--ref", "gh-readonly-queue/release/pr-8-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("--merge-group", "2222222222222222222222222222222222222222", "--ref", "gh-readonly-queue/main/pr-8-bbbb")]
    [InlineData("--merge-group", "2222222222222222222222222222222222222222", "--ref", "gh-readonly-queue/main/pr-8-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\n")]
    [InlineData("--merge-group", "2222222222222222222222222222222222222222")]
    [InlineData("--sha", "2222222222222222222222222222222222222222", "--ref", "gh-readonly-queue/main/pr-8-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("--merge-group", "2222222222222222222222222222222222222222", "--pr", "8", "--ref", "gh-readonly-queue/main/pr-8-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("--merge-group", "2222222222222222222222222222222222222222", "--coalesce", "--ref", "gh-readonly-queue/main/pr-8-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    public void Malformed_group_arguments_are_refused_before_any_read(params string[] args)
    {
        var github = new FakeGitHub(Repository(null));
        Assert.Throws<ArgumentException>(() => Run(github, args));
        Assert.Empty(github.Posted);
    }

    [Fact]
    public void The_workflow_routes_only_cis_merge_group_runs_on_queue_refs_to_the_group_mode()
    {
        var stream = new YamlStream();
        using (var reader = new StreamReader(Path.Combine(Root, ".github", "workflows", "merge-rule.yml"))) stream.Load(reader);
        var steps = (YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"])["evaluate"])["steps"];
        var judge = steps.Children.Cast<YamlMappingNode>().Single(s => s.Children.TryGetValue("name", out var n) && n.ToString() == "Judge and post merge-rule");
        var env = (YamlMappingNode)judge["env"];
        Assert.Equal("${{ github.event.workflow_run.event }}", env["RUN_EVENT"].ToString());
        Assert.Equal("${{ github.event.workflow_run.name }}", env["RUN_NAME"].ToString());
        var script = judge["run"].ToString();
        var route = script.IndexOf("[ \"$RUN_NAME\" = CI ] && [ \"$RUN_EVENT\" = merge_group ] && [ \"$RUN_REPOSITORY\" = \"$GITHUB_REPOSITORY\" ]", StringComparison.Ordinal);
        Assert.True(route > script.IndexOf("coalescing+=(--head-lock)", StringComparison.Ordinal), "the group route must override the head lock");
        Assert.Contains("[[ \"$RUN_BRANCH\" =~ ^gh-readonly-queue/main/pr-[0-9]+-[0-9a-f]{40}$ ]]; then", script, StringComparison.Ordinal);
        Assert.Contains("scope=(--merge-group \"$RUN_SHA\" --ref \"$RUN_BRANCH\"); coalescing=()", script, StringComparison.Ordinal);
        Assert.True(route < script.IndexOf("echo \"Judging:", StringComparison.Ordinal));
    }
}

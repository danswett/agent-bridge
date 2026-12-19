using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class MergeGroupCommandTests : IDisposable
{
    const string Slug = "o/r";
    static readonly string Base = new('b', 40), Group = new('c', 40);
    readonly string config = Path.Combine(Path.GetTempPath(), $"merge-group-{Guid.NewGuid():N}.yml");

    public MergeGroupCommandTests() => File.WriteAllText(config, File.ReadAllText(
        Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml")));

    public void Dispose() => File.Delete(config);

    sealed class Fake(Dictionary<string, string> answers) : IGitHub
    {
        public List<(string Sha, string State, string Description)> Posts { get; } = [];
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) => throw new NotSupportedException();
        public JsonDocument Rest(string path) => answers.TryGetValue(path, out var json)
            ? JsonDocument.Parse(json) : throw new InvalidOperationException($"gh api {path} failed (1): 404");
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl)
        {
            Assert.Equal(MergeRule.StatusContext, context);
            Posts.Add((sha, state, description));
        }
    }

    static string Head(int pr) => new((char)('0' + pr % 10), 40);

    // Two pull requests, #11 then #12, each green on its head; the group's quality-gate passed.
    static Dictionary<string, string> Green() => new()
    {
        [$"repos/{Slug}/compare/{Base}...{Group}"] = """{"ahead_by":2,"behind_by":0,"commits":[""" +
            """{"sha":"1111111111","commit":{"message":"First (#11)\n\nbody"}},{"sha":"2222222222","commit":{"message":"Second (#12)"}}]}""",
        [$"repos/{Slug}/pulls/11"] = Pull(11),
        [$"repos/{Slug}/pulls/12"] = Pull(12),
        [$"repos/{Slug}/commits/{Head(11)}/statuses?per_page=100"] = Status("success"),
        [$"repos/{Slug}/commits/{Head(12)}/statuses?per_page=100"] = Status("success"),
        [$"repos/{Slug}/commits/{Group}/check-runs?check_name=quality-gate&filter=latest&per_page=100"] =
            """{"check_runs":[{"status":"completed","conclusion":"success","app":{"slug":"github-actions"}}]}""",
    };

    static string Pull(int pr, bool draft = false, string label = "ok") =>
        "{\"state\":\"open\",\"draft\":" + (draft ? "true" : "false") + ",\"base\":{\"ref\":\"main\"},\"head\":{\"sha\":\"" + Head(pr)
        + "\"},\"labels\":[{\"name\":\"" + label + "\"}]}";

    // Newest first, as GitHub lists them: the App's latest verdict is the one that counts, not anyone else's.
    static string Status(string latest, string poster = "agent-bridge-merge-rule[bot]") =>
        "[{\"context\":\"merge-rule\",\"state\":\"" + latest + "\",\"creator\":{\"login\":\"" + poster + "\"}}," +
        """{"context":"merge-rule","state":"success","creator":{"login":"agent-bridge-merge-rule[bot]"}}]""";

    (int Code, string Text, Fake GitHub) Judge(Dictionary<string, string> answers, string? queueRef = null)
    {
        var github = new Fake(answers);
        using var output = new StringWriter();
        var code = MergeGroupCommand.Run(["--sha", Group, "--ref", queueRef ?? $"gh-readonly-queue/main/pr-12-{Base}",
            "--slug", Slug, "--config", config, "--post"], output, github);
        return (code, output.ToString(), github);
    }

    [Fact]
    public void A_group_whose_every_pull_request_passed_merge_rule_and_whose_quality_gate_passed_is_green()
    {
        var (code, _, github) = Judge(Green());
        Assert.Equal(0, code);
        Assert.Equal((Group, "success"), (github.Posts.Single().Sha, github.Posts.Single().State));
    }

    public static TheoryData<string, string, string> Failures() => new()
    {
        { $"repos/{Slug}/pulls/11", Pull(11, draft: true), "#11 is a draft" },
        { $"repos/{Slug}/pulls/12", Pull(12, label: "Hold"), "#12 is held (Hold)" },
        // Its head moved: the new head has no verdict of its own yet.
        { $"repos/{Slug}/commits/{Head(12)}/statuses?per_page=100", "[]", "#12 has no merge-rule success" },
        { $"repos/{Slug}/commits/{Head(11)}/statuses?per_page=100", Status("failure"), "#11 has no merge-rule success" },
        { $"repos/{Slug}/commits/{Head(11)}/statuses?per_page=100", """[{"context":"merge-rule","state":"success","creator":{"login":"someone"}}]""", "#11 has no merge-rule success" },
        { $"repos/{Slug}/commits/{Group}/check-runs?check_name=quality-gate&filter=latest&per_page=100",
            """{"check_runs":[{"status":"completed","conclusion":"failure","app":{"slug":"github-actions"}}]}""", "quality-gate hasn't passed" },
        { $"repos/{Slug}/compare/{Base}...{Group}", """{"ahead_by":1,"behind_by":0,"commits":[{"sha":"1111111111","commit":{"message":"No number"}}]}""",
            "names no single pull request" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void A_group_fails_naming_the_first_pull_request_or_check_that_fails_the_gate(string path, string answer, string reason)
    {
        var answers = Green();
        answers[path] = answer;
        var (code, _, github) = Judge(answers);
        Assert.Equal(0, code);
        var post = github.Posts.Single();
        Assert.Equal("failure", post.State);
        Assert.Contains(reason, post.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void A_queue_branch_naming_another_last_pull_request_fails()
    {
        var (_, _, github) = Judge(Green(), $"gh-readonly-queue/main/pr-13-{Base}");
        Assert.Contains("names #13", github.Posts.Single().Description, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unreadable_group_posts_nothing_and_a_bad_ref_is_usage()
    {
        var answers = Green();
        answers.Remove($"repos/{Slug}/pulls/12");
        var (code, _, github) = Judge(answers);
        Assert.Equal(1, code);
        Assert.Empty(github.Posts);
        Assert.Equal(2, Judge(Green(), "feature/x").Code);
        Assert.Equal(2, Judge(Green(), $"gh-readonly-queue/release/pr-12-{Base}").Code);
    }
}

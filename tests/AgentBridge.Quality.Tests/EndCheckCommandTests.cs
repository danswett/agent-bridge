using System.Text.Json;

namespace AgentBridge.Quality.Tests;

// #2741: before an agent ends a session an agent started, an open pull request on the session's branch refuses the end.
[Trait("Category", "Process")]
public sealed class EndCheckCommandTests : GitRepoTestBase
{
    sealed class FakeGitHub(Func<IReadOnlyDictionary<string, object>, string>? answer = null) : IGitHub
    {
        public List<IReadOnlyDictionary<string, object>> Queries { get; } = [];
        public string Query { get; private set; } = "";
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables)
        {
            Query = query;
            Queries.Add(variables);
            return JsonDocument.Parse((answer ?? (_ => Open(0, [], 0, [])))(variables));
        }
        public JsonDocument Rest(string path) => throw new InvalidOperationException("no REST read is expected");
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl) =>
            throw new InvalidOperationException("end-check never posts");
    }

    static string Open(int localCount, int[] local, int upstreamCount, int[] upstream) => JsonSerializer.Serialize(new
    {
        data = new
        {
            repository = new
            {
                local = new { totalCount = localCount, nodes = local.Select(n => new { number = n }) },
                upstream = new { totalCount = upstreamCount, nodes = upstream.Select(n => new { number = n }) },
            },
        },
    });

    (int Code, JsonElement Answer) Check(FakeGitHub github, string? folder = null)
    {
        using var output = new StringWriter();
        var code = EndCheckCommand.Run(["--repository", "danswett/agent-bridge", "--folder", folder ?? Repo], output, github);
        return (code, JsonDocument.Parse(output.ToString()).RootElement.Clone());
    }

    void OnBranch(string branch, string? upstream = null)
    {
        Commit("first", ("a.txt", "a"));
        Git("checkout", "-q", "-b", branch);
        if (upstream is null) return;
        Git("remote", "add", "origin", "https://example.invalid/danswett/agent-bridge.git");
        Git("config", $"branch.{branch}.remote", "origin");
        Git("config", $"branch.{branch}.merge", $"refs/heads/{upstream}");
    }

    [Fact]
    public void An_open_pull_request_on_the_sessions_branch_refuses_the_end()
    {
        OnBranch("builder/ab2741-x");
        var github = new FakeGitHub(_ => Open(1, [5101], 1, [5101]));
        var (code, answer) = Check(github);
        Assert.Equal(1, code);
        Assert.Equal("refused", answer.GetProperty("End").GetString());
        Assert.Equal([5101], answer.GetProperty("PullRequests").EnumerateArray().Select(n => n.GetInt32()));
        Assert.Equal("builder/ab2741-x", Assert.Single(github.Queries)["local"]);
        Assert.Equal("danswett", github.Queries[0]["owner"]);
        Assert.Equal("agent-bridge", github.Queries[0]["name"]);
    }

    [Fact]
    public void An_open_pull_request_on_the_upstream_branch_name_refuses_even_when_the_local_name_differs()
    {
        OnBranch("work", upstream: "builder/pushed-name");
        var github = new FakeGitHub(_ => Open(0, [], 1, [5102]));
        var (code, answer) = Check(github);
        Assert.Equal(1, code);
        Assert.Equal([5102], answer.GetProperty("PullRequests").EnumerateArray().Select(n => n.GetInt32()));
        Assert.Equal("work", github.Queries[0]["local"]);
        Assert.Equal("builder/pushed-name", github.Queries[0]["upstream"]);
    }

    [Fact]
    public void No_open_pull_request_on_either_name_allows_the_end_after_one_read()
    {
        OnBranch("work", upstream: "builder/merged");
        var github = new FakeGitHub();
        var (code, answer) = Check(github);
        Assert.Equal(0, code);
        Assert.Equal("allowed", answer.GetProperty("End").GetString());
        Assert.Single(github.Queries);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("upstream")]
    public void The_query_only_counts_open_pull_requests_with_each_requested_head(string side)
    {
        OnBranch("work", upstream: "builder/pushed-name");
        var github = new FakeGitHub();
        Assert.Equal(0, Check(github).Code);
        Assert.Matches(
            $@"\b{side}:\s*pullRequests\([^)]*\bstates:\s*OPEN\b[^)]*\bheadRefName:\s*\${side}\b",
            github.Query);
    }

    [Fact]
    public void A_count_beyond_the_listed_numbers_still_refuses()
    {
        OnBranch("work");
        var (code, _) = Check(new FakeGitHub(_ => Open(3, [], 0, [])));
        Assert.Equal(1, code);
    }

    [Fact]
    public void A_detached_head_owns_no_branch_and_asks_github_nothing()
    {
        Commit("first", ("a.txt", "a"));
        Git("checkout", "-q", "--detach");
        var github = new FakeGitHub();
        var (code, answer) = Check(github);
        Assert.Equal(0, code);
        Assert.Equal("allowed", answer.GetProperty("End").GetString());
        Assert.Empty(github.Queries);
    }

    [Fact]
    public void A_folder_git_cannot_read_refuses_without_asking_github()
    {
        var github = new FakeGitHub();
        var missing = Path.Combine(Repo, "not-a-folder");
        var (code, answer) = Check(github, missing);
        Assert.Equal(1, code);
        Assert.Equal("refused", answer.GetProperty("End").GetString());
        Assert.Empty(github.Queries);
    }

    [Theory]
    [InlineData("""{"data":{"repository":null}}""")]
    [InlineData("""{"data":{"repository":{"local":{"nodes":[]}}}}""")]
    [InlineData("not json")]
    public void A_github_answer_that_cannot_be_read_refuses(string body)
    {
        OnBranch("work");
        var (code, answer) = Check(new FakeGitHub(_ => body));
        Assert.Equal(1, code);
        Assert.Equal("refused", answer.GetProperty("End").GetString());
    }

    [Fact]
    public void A_github_error_or_a_missing_gh_refuses()
    {
        OnBranch("work");
        Assert.Equal(1, Check(new FakeGitHub(_ => throw new InvalidOperationException("HTTP 502"))).Code);
        Assert.Equal(1, Check(new FakeGitHub(_ => throw new System.ComponentModel.Win32Exception(2))).Code);
    }

    [Fact]
    public void A_non_ascii_branch_name_ending_in_other_whitespace_is_asked_about_whole()
    {
        OnBranch("work\u00A0");
        var github = new FakeGitHub();
        Check(github);
        Assert.Equal("work\u00A0", github.Queries[0]["local"]);
    }

    [Fact]
    public void The_folders_git_ignores_an_inherited_git_dir()
    {
        OnBranch("work");
        using var other = new OtherRepo();
        var github = new FakeGitHub();
        EndCheckCommand.Run(["--repository", "o/r", "--folder", Repo], new StringWriter(), github,
            new Dictionary<string, string> { ["GIT_DIR"] = Path.Combine(other.Repo, ".git") });
        Assert.Equal("work", github.Queries[0]["local"]);
    }

    sealed class OtherRepo : GitRepoTestBase
    {
        public new string Repo => base.Repo;
        public OtherRepo() { Commit("other", ("b.txt", "b")); Git("checkout", "-q", "-b", "other-branch"); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("--repository danswett/agent-bridge")]
    [InlineData("--repository not-a-slug --folder .")]
    [InlineData("--repository o/r --folder . --folder .")]
    [InlineData("--repository o/r --folder --other")]
    public void Invalid_arguments_hold_with_exit_2_and_read_nothing(string joined)
    {
        var github = new FakeGitHub();
        using var output = new StringWriter();
        Assert.Equal(2, EndCheckCommand.Run(joined.Split(' ', StringSplitOptions.RemoveEmptyEntries), output, github));
        Assert.Contains("HOLD", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(github.Queries);
    }
}

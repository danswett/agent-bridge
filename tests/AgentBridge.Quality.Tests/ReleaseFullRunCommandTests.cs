using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class ReleaseFullRunCommandTests
{
    const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    static string Row(string evt, string branch = "main", string sha = Sha, string repo = "") =>
        $"9\tsuccess\t{sha}\t{evt}\t{branch}" + (repo.Length == 0 ? "" : $"\t{repo}");

    static (int Code, string Text) Run(params string[] args)
    {
        using var output = new StringWriter();
        return (Program.Run(["release-full-run", .. args], output), output.ToString().Trim());
    }

    static string Select(string[] rows, string repo = "")
    {
        var (code, text) = Run("--sha", Sha, "--repository", repo, "--rows", JsonSerializer.Serialize(rows));
        Assert.Equal(0, code);
        return text;
    }

    [Theory]
    [InlineData("push")]
    [InlineData("workflow_run")]
    [InlineData("workflow_dispatch")]
    public void Main_at_the_exact_commit_counts_for_each_accepted_event(string evt)
    {
        using var result = JsonDocument.Parse(Select([Row(evt)]));
        Assert.Equal("9", result.RootElement.GetProperty("Id").GetString());
        Assert.Equal("success", result.RootElement.GetProperty("Conclusion").GetString());
    }

    [Theory]
    [InlineData("workflow_dispatch", "topic", Sha)]
    [InlineData("workflow_dispatch", "refs/heads/main", Sha)]
    [InlineData("workflow_dispatch", "main", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("pull_request", "main", Sha)]
    [InlineData("pull_request_target", "main", Sha)]
    [InlineData("schedule", "main", Sha)]
    [InlineData("merge_group", "main", Sha)]
    [InlineData("", "main", Sha)]
    [InlineData("Push", "main", Sha)]
    [InlineData("push", "Main", Sha)]
    [InlineData("push", "main", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Branch_other_commit_unaccepted_event_and_case_mismatches_are_ignored(string evt, string branch, string sha) =>
        Assert.Equal("null", Select([Row(evt, branch, sha)]));

    [Theory]
    [InlineData("evil/r", "o/r", false)]
    [InlineData("o/r", "o/r", true)]
    [InlineData("o/r", "", false)]
    [InlineData("O/r", "o/r", false)]
    [InlineData("", "o/r", true)]
    public void A_repository_column_requires_an_exact_match_but_api_scoped_rows_need_none(string rowRepo, string repo, bool accepted) =>
        Assert.Equal(accepted, Select([Row("workflow_dispatch", repo: rowRepo)], repo) != "null");

    [Fact]
    public void First_eligible_row_wins_and_an_empty_or_unmatched_list_returns_null()
    {
        Assert.Contains("\"Id\":\"9\"", Select([Row("push", "topic"), Row("push"), "10\tfailure\t" + Sha + "\tpush\tmain"]));
        Assert.Equal("null", Select([]));
        Assert.Equal("null", Select(["unreadable-row"]));
        Assert.Contains("\"Conclusion\":\"failure\"", Select(["10\tfailure\t" + Sha + "\tpush\tmain"]));
    }

    [Fact]
    public void A_newer_skipped_run_tested_nothing_so_the_older_real_run_still_counts()
    {
        var skipped = "11\tskipped\t" + Sha + "\tworkflow_run\tmain";

        Assert.Contains("\"Id\":\"9\"", Select([skipped, Row("workflow_run")]));
        Assert.Equal("null", Select([skipped]));
    }

    [Fact]
    public void Lookup_is_bounded_and_scoped_by_head_sha_never_by_branch()
    {
        var (code, text) = Run("--repository", "o/r", "--sha", Sha);
        Assert.Equal(0, code);
        Assert.Equal($"repos/o/r/actions/workflows/full.yml/runs?head_sha={Sha}&per_page=20", text);
        Assert.DoesNotContain("branch=", text);
    }

    [Theory]
    [InlineData()]
    [InlineData("--sha", Sha)]
    [InlineData("--sha", Sha, "--rows", "{}")]
    [InlineData("--sha", Sha, "--rows", "[42]")]
    [InlineData("--sha", Sha, "--rows", "secret-sentinel")]
    [InlineData("--sha", Sha, "--sha", Sha, "--rows", "[]")]
    [InlineData("--sha", Sha, "--unknown")]
    public void Invalid_arguments_or_snapshots_fail_visibly_without_echoing_input(params string[] args)
    {
        var (code, text) = Run(args);
        Assert.Equal(2, code);
        Assert.Contains("selection undetermined", text);
        Assert.DoesNotContain("secret-sentinel", text);
    }
}

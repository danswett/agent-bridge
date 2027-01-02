using static AgentBridge.Quality.Tests.CiClusterFixture;

namespace AgentBridge.Quality.Tests;

public sealed class CiClusterPrsTests
{
    static object Product(int run, string conclusion = "FAILURE") => Check("product (ubuntu-latest, 1/4)", run, conclusion);

    [Fact]
    public void A_cluster_needs_two_armed_prs_inside_the_window()
    {
        var f = new CiClusterFixture();
        f.Shard(4, ["B.Solo"]);
        f.Prs(f.Failed(1, ["A.Shared", "B.Solo"]), f.Failed(2, ["A.Shared", "C.Old"]), f.Failed(3, ["C.Old"], hoursAgo: 4),
            Pr(4, [Product(400)], draft: true), Pr(5, [Product(400)], armed: false),
            Pr(6, [Product(400, "SUCCESS"), Check("product (windows-11-arm)", 400)]));
        var (clusters, s) = f.Clusters();
        var cluster = Assert.Single(clusters);
        Assert.Equal("A.Shared", cluster.Test);
        Assert.Equal([1, 2], cluster.Failures.Select(x => x.Pr));
        Assert.Equal(new CiClusterFailure(1, "h1", "ubuntu-latest", 1, 100, 1000, Now.AddHours(-1), "b1"), cluster.Failures[0]);
        Assert.DoesNotContain(f.Calls, c => c[1] == $"repos/{Repo}/actions/runs/300/artifacts?per_page=100");
        Assert.Empty(s.Warnings);
        Assert.Empty(s.Incomplete);
    }

    [Fact]
    public void A_pr_the_merge_step_disarmed_counts_as_armed_and_no_other_disarm_does()
    {
        var f = new CiClusterFixture();
        object Unarmed(int pr, object? last, bool draft = false) => Pr(pr, [f.Shard(pr, ["A.Shared"])], draft: draft, armed: false, lastAutoMerge: last);
        f.Prs(f.Failed(1, ["A.Shared"]),
            Unarmed(2, AutoMerge(CiClusterPrs.MergeStepActor)),
            Unarmed(3, AutoMerge("danswett", actor: "User")),
            Unarmed(4, AutoMerge(CiClusterPrs.MergeStepActor, actor: "User")),
            Unarmed(5, AutoMerge(CiClusterPrs.MergeStepActor, armed: true)),
            Unarmed(6, AutoMerge(CiClusterPrs.MergeStepActor), draft: true),
            Unarmed(7, null));
        var (clusters, s) = f.Clusters();
        Assert.Equal([1, 2], Assert.Single(clusters).Failures.Select(x => x.Pr));
        Assert.Empty(s.Incomplete);
        // The latest auto-merge event comes on the same page: no call more for it.
        Assert.Single(f.Calls, c => c[1] == "graphql");
        Assert.Contains("timelineItems(last:1,itemTypes:[AUTO_MERGE_ENABLED_EVENT,AUTO_MERGE_DISABLED_EVENT])", f.Calls[0][3], StringComparison.Ordinal);
    }

    [Fact]
    public void Prs_newest_first_and_their_checks_are_read_page_by_page()
    {
        var f = new CiClusterFixture();
        f.Graphs[""] = Graph([Pr(1, [], contextsNext: "k1")], next: "c1");
        f.Graphs["ctx:r1:k1"] = System.Text.Json.JsonSerializer.Serialize(new { data = new { node = new { contexts = Contexts([f.Shard(1, ["T.X"])]) } } });
        f.Graphs["c1"] = Graph([f.Failed(2, ["T.X"])]);
        var (clusters, s) = f.Clusters();
        Assert.Equal([1, 2], Assert.Single(clusters).Failures.Select(x => x.Pr));
        Assert.Empty(s.Incomplete);
        // Newest first, so the page cap drops the least recently updated pull requests.
        Assert.Contains("pullRequests(states:OPEN,first:100,after:$after,orderBy:{field:UPDATED_AT,direction:DESC})", f.Calls[0][3], StringComparison.Ordinal);
        Assert.Equal(["-f", "after=c1"], f.Calls.Last(c => c[1] == "graphql").TakeLast(2));
    }

    [Fact]
    public void A_page_limit_is_recorded_as_incomplete()
    {
        var f = new CiClusterFixture();
        f.Graphs[""] = Graph([Pr(1, [], contextsNext: "k1")], next: "c1");
        foreach (var n in Enumerable.Range(1, CiClusterPrs.MaxContextPages))
            f.Graphs[$"ctx:r1:k{n}"] = System.Text.Json.JsonSerializer.Serialize(new { data = new { node = new { contexts = Contexts([], $"k{n + 1}") } } });
        foreach (var n in Enumerable.Range(1, CiClusterPrs.MaxPrPages)) f.Graphs[$"c{n}"] = Graph([], next: $"c{n + 1}");
        var (_, s) = f.Clusters();
        Assert.Equal(["PR #1's checks past 500", "open pull requests past 500"], s.Incomplete);
        Assert.Equal(CiClusterPrs.MaxPrPages + CiClusterPrs.MaxContextPages - 1, f.Calls.Count(c => c[1] == "graphql"));
    }

    [Fact]
    public void Downloads_and_calls_stop_at_their_caps_and_the_rest_are_recorded_unread()
    {
        var f = new CiClusterFixture();
        f.Prs([.. Enumerable.Range(1, CiClusterSession.MaxDownloads + 2).Select(n => f.Failed(n, ["T.X"]))]);
        var (clusters, s) = f.Clusters();
        Assert.Equal(CiClusterSession.MaxDownloads, f.Downloads.Count);
        Assert.Equal(CiClusterSession.MaxDownloads, Assert.Single(clusters).Failures.Count);
        Assert.Equal(["PR #41 run 4100 test-hang-ubuntu-latest-1 not read (past the 40-download cap)",
            "PR #42 run 4200 test-hang-ubuntu-latest-1 not read (past the 40-download cap)"], s.Incomplete);

        var calls = new CiClusterFixture();
        calls.Prs([.. Enumerable.Range(1, CiClusterSession.MaxCalls + 5).Select(n => Pr(n, [Product(n * 100)]))]);
        foreach (var n in Enumerable.Range(1, CiClusterSession.MaxCalls + 5)) calls.Rest[$"repos/{Repo}/actions/runs/{n * 100}/artifacts?per_page=100"] = Artifacts();
        var (_, spent) = calls.Clusters();
        Assert.Equal(CiClusterSession.MaxCalls, calls.Calls.Count);
        Assert.Equal(["the 150-call budget was spent", .. Enumerable.Range(150, 6).Select(n => $"PR #{n} run {n * 100} test-hang-ubuntu-latest-1 not read (artifact list unreadable)")],
            spent.Incomplete.Where(i => !i.Contains(" has no ", StringComparison.Ordinal)));
        Assert.Contains("PR #150 run 15000's artifacts unreadable (the 150-call budget is spent).", spent.Warnings);
    }

    [Fact]
    public void A_missing_expired_or_oversized_artifact_names_no_tests_and_is_unread()
    {
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]), f.Failed(3, ["T.X"]));
        f.Rest[$"repos/{Repo}/actions/runs/200/artifacts?per_page=100"] =
            """{"artifacts":[{"name":"test-hang-ubuntu-latest-1","id":201,"expired":true},{"name":"coverage-ubuntu-latest-1","id":202,"expired":false}]}""";
        f.Rest[$"repos/{Repo}/actions/runs/300/artifacts?per_page=100"] =
            $$"""{"artifacts":[{"name":"test-hang-ubuntu-latest-1","id":301,"expired":false,"size_in_bytes":{{CiClusterTrx.MaxArtifactBytes + 1}}}]}""";
        var (clusters, s) = f.Clusters();
        Assert.Empty(clusters);
        Assert.Equal([$"repos/{Repo}/actions/artifacts/101/zip"], f.Downloads);
        Assert.StartsWith("PR #3 run 300 test-hang-ubuntu-latest-1 not read (it lists", Assert.Single(s.Warnings), StringComparison.Ordinal);
        Assert.Equal(["PR #2 run 200 has no test-hang-ubuntu-latest-1", "PR #3 run 300 test-hang-ubuntu-latest-1 not read"], s.Incomplete);
    }

    [Theory]
    [InlineData("""{"errors":[{"message":"rate limited"}]}""", typeof(InvalidDataException))]
    [InlineData("not json", typeof(System.Text.Json.JsonException))]
    public void An_unreadable_pr_page_throws_for_the_command_to_warn(string graph, Type error)
    {
        var f = new CiClusterFixture();
        f.Graphs[""] = graph;
        Assert.Throws(error, () => f.Clusters());
    }

    [Fact]
    public void An_unreadable_artifact_list_warns_and_records_that_shard_unread()
    {
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        f.Rest.Remove($"repos/{Repo}/actions/runs/200/artifacts?per_page=100");
        var (clusters, s) = f.Clusters();
        Assert.Empty(clusters);
        Assert.Equal(["PR #2 run 200's artifacts unreadable (no answer for repos/o/r/actions/runs/200/artifacts?per_page=100)."], s.Warnings);
        Assert.Equal(["PR #2 run 200 test-hang-ubuntu-latest-1 not read (artifact list unreadable)"], s.Incomplete);
    }

    [Fact]
    public void A_shard_artifact_absent_from_a_partial_artifact_page_is_recorded_unread()
    {
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]), f.Failed(3, ["T.X"]));
        f.Rest[$"repos/{Repo}/actions/runs/200/artifacts?per_page=100"] =
            """{"total_count":101,"artifacts":[{"name":"coverage-ubuntu-latest-1","id":202,"expired":false}]}""";
        f.Rest[$"repos/{Repo}/actions/runs/300/artifacts?per_page=100"] =
            """{"total_count":1,"artifacts":[{"name":"coverage-ubuntu-latest-1","id":302,"expired":false}]}""";
        var (clusters, s) = f.Clusters();
        Assert.Empty(clusters);
        Assert.Equal(["PR #2 run 200 has no test-hang-ubuntu-latest-1 (past the run's first 100 artifacts)", "PR #3 run 300 has no test-hang-ubuntu-latest-1"], s.Incomplete);
    }

    [Fact]
    public void Downloads_count_against_the_call_budget()
    {
        var f = new CiClusterFixture();
        // PRs 1-40 each cost an artifact list and a download, PRs 41 on a list only: 1 + 80 + 69 calls reach 150 at PR 109.
        f.Prs([.. Enumerable.Range(1, 120).Select(n => n <= 40 ? f.Failed(n, ["T.X"]) : Pr(n, [Product(n * 100)]))]);
        foreach (var n in Enumerable.Range(41, 80)) f.Rest[$"repos/{Repo}/actions/runs/{n * 100}/artifacts?per_page=100"] = Artifacts();
        var (_, s) = f.Clusters();
        Assert.Equal(40, f.Downloads.Count);
        Assert.Contains("PR #110 run 11000's artifacts unreadable (the 150-call budget is spent).", s.Warnings);
        Assert.DoesNotContain(s.Warnings, w => w.StartsWith("PR #109 ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_download_after_the_call_budget_is_spent_is_refused_unread()
    {
        var f = new CiClusterFixture();
        f.Prs([.. Enumerable.Range(1, 149).Select(n => n < 149 ? Pr(n, [Product(n * 100)]) : f.Failed(n, ["T.X"]))]);
        foreach (var n in Enumerable.Range(1, 148)) f.Rest[$"repos/{Repo}/actions/runs/{n * 100}/artifacts?per_page=100"] = Artifacts();
        var (_, s) = f.Clusters();
        Assert.Empty(f.Downloads);
        Assert.Equal(["PR #149 run 14900 test-hang-ubuntu-latest-1 not read (the 150-call budget is spent)."], s.Warnings);
        Assert.Equal(["the 150-call budget was spent", "PR #149 run 14900 test-hang-ubuntu-latest-1 not read"], s.Incomplete.Where(i => !i.Contains(" has no ", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_check_whose_run_url_names_another_repository_is_ignored()
    {
        var f = new CiClusterFixture();
        object Url(string url) => new { __typename = "CheckRun", name = "product (ubuntu-latest, 1/4)", conclusion = "FAILURE", completedAt = Now.AddHours(-1).ToString("O"), detailsUrl = url };
        f.Shard(2, ["T.X"]);
        f.Shard(3, ["T.X"]);
        f.Prs(f.Failed(1, ["T.X"]), Pr(2, [Url("https://github.com/other/r/actions/runs/200/job/2000")]),
            Pr(3, [Url("https://github.com/O/R/actions/runs/300/job/3000")]));
        var (clusters, _) = f.Clusters();
        Assert.Equal([1, 3], Assert.Single(clusters).Failures.Select(x => x.Pr));
        Assert.DoesNotContain(f.Calls, c => c[1].Contains("/runs/200/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://github.com/o/r/actions/runs/9999999999999999999/job/2000")]
    [InlineData("https://github.com/o/r/actions/runs/200/job/9999999999999999999")]
    public void A_check_whose_run_or_job_id_overflows_is_ignored_and_the_scan_goes_on(string url)
    {
        var f = new CiClusterFixture();
        object Check(string u) => new { __typename = "CheckRun", name = "product (ubuntu-latest, 1/4)", conclusion = "FAILURE", completedAt = Now.AddHours(-1).ToString("O"), detailsUrl = u };
        f.Shard(3, ["T.X"]);
        f.Prs(f.Failed(1, ["T.X"]), Pr(2, [Check(url)]), Pr(3, [Check("https://github.com/o/r/actions/runs/300/job/3000")]));
        var (clusters, _) = f.Clusters();
        Assert.Equal([1, 3], Assert.Single(clusters).Failures.Select(x => x.Pr));
    }

    [Fact]
    public void A_withheld_zip_is_warned_about_and_unread_when_the_caller_asks()
    {
        var f = new CiClusterFixture();
        f.Zips[$"repos/{Repo}/actions/artifacts/7/zip"] = CiClusterTrxTests.ZipOf(a => CiClusterTrxTests.Write(a, "trx/m.trx", "<NotPublished />"));
        var s = f.Session();
        Assert.Null(s.Read(new(7, 1000), "main run 1 coverage-x-1", main: true, withheld: true));
        Assert.Equal(["main run 1 coverage-x-1 not read (trx/m.trx is a NotPublished marker)."], s.Warnings);
        Assert.Equal(["main run 1 coverage-x-1 not read"], s.Incomplete);
        Assert.Empty(s.Read(new(7, 1000), "again", main: true)!);
    }
}
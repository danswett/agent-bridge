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
        Assert.Equal(new CiClusterFailure(1, "h1", "ubuntu-latest", 1, 100, 1000, Now.AddHours(-1)), cluster.Failures[0]);
        Assert.DoesNotContain(f.Calls, c => c[1] == $"repos/{Repo}/actions/runs/300/artifacts?per_page=100");
        Assert.Empty(s.Warnings);
        Assert.Empty(s.Incomplete);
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
        Assert.Equal(["the 150-call budget was spent"], spent.Incomplete);
        Assert.Contains("PR #150 run 15000's artifacts unreadable (the 150-call budget is spent).", spent.Warnings);
    }

    [Fact]
    public void A_missing_expired_or_oversized_artifact_names_no_tests()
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
        Assert.Equal(["PR #3 run 300 test-hang-ubuntu-latest-1 not read"], s.Incomplete);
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
    public void An_unreadable_artifact_list_warns_and_names_nothing_for_that_pr()
    {
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        f.Rest.Remove($"repos/{Repo}/actions/runs/200/artifacts?per_page=100");
        var (clusters, s) = f.Clusters();
        Assert.Empty(clusters);
        Assert.Equal(["PR #2 run 200's artifacts unreadable (no answer for repos/o/r/actions/runs/200/artifacts?per_page=100)."], s.Warnings);
    }
}

using static AgentBridge.Quality.Tests.CiClusterFixture;

namespace AgentBridge.Quality.Tests;

public sealed class CiClusterMainTests
{
    static CiClusterFixture TwoPrs()
    {
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        return f;
    }

    [Theory]
    [InlineData("main-red", "MAIN-RED", 900L, 3)]
    [InlineData("passed-before", "PR-LOCAL", 900L, 3)]
    [InlineData("passed-after-and-before", "PR-LOCAL", 800L, 4)]
    [InlineData("missing", "UNKNOWN", null, 4)]
    [InlineData("red-before-green-since", "UNKNOWN", 800L, 4)]
    [InlineData("newer-timeout-older-pass", "UNKNOWN", 900L, 3)]
    [InlineData("passed-in-red-run", "UNKNOWN", 900L, 3)]
    public void Clusters_are_classified_against_mains_newest_run_with_the_test(string main, string expected, long? evidence, int downloads)
    {
        var f = TwoPrs();
        // The PRs failed an hour ago; a main run 0.5 h old was created after them, one 2 h old before.
        if (main == "main-red") f.Main((900, 0.5, [("T.X", "Failed")]), (800, 2, [("T.X", "Passed")]));
        if (main == "passed-before") f.Main((900, 2, [("T.X", "Passed")]), (800, 3, [("T.X", "Failed")]));
        if (main == "passed-after-and-before") f.Main((900, 0.5, [("T.X", "Passed")]), (800, 2, [("T.X", "Passed")]), (700, 3, [("T.X", "Failed")]));
        if (main == "missing") f.Main((900, 0.5, [("Else", "Passed")]), (800, 2, [("Else", "Failed")]));
        if (main == "red-before-green-since") f.Main((900, 0.5, [("T.X", "Passed")]), (800, 2, [("T.X", "Failed")]), (700, 2.5, [("T.X", "Passed")]));
        if (main == "newer-timeout-older-pass") f.Main((900, 2, [("T.X", "Timeout")]), (800, 3, [("T.X", "Passed")]));
        if (main == "passed-in-red-run")
        {
            // T.X passed, but unrelated work turned the run red.
            f.Main((900, 2, [("T.X", "Passed")]), (800, 3, [("T.X", "Passed")]));
            f.Runs((900, 2, "failure"), (800, 3, "success"));
        }
        var finding = Assert.Single(f.Classify().Findings);
        Assert.Equal((expected, evidence, Now.AddHours(-1)), (finding.Class, finding.MainRun, finding.FirstSeen));
        Assert.Equal(downloads, f.Downloads.Count);
        Assert.DoesNotContain(f.Calls, c => c[1] == $"repos/{Repo}/actions/runs/{(main == "red-before-green-since" ? 700 : 600)}/artifacts?per_page=100");
    }

    [Fact]
    public void A_green_main_commit_that_isnt_an_ancestor_of_every_pr_head_is_not_pr_local()
    {
        var f = TwoPrs();
        f.Main((900, 2, [("T.X", "Passed")]), (800, 3, [("T.X", "Passed")]));
        f.Rest[$"repos/{Repo}/compare/m900...h2"] = "behind\n"; // PR 2 is stale: based before m900
        f.Rest[$"repos/{Repo}/compare/m800...h2"] = "diverged\n";
        var finding = Assert.Single(f.Classify().Findings);
        Assert.Equal(("UNKNOWN", (long?)900), (finding.Class, finding.MainRun));
        Assert.Equal([$"repos/{Repo}/compare/m900...h1", $"repos/{Repo}/compare/m900...h2", $"repos/{Repo}/compare/m800...h1", $"repos/{Repo}/compare/m800...h2"], f.Compares);
        Assert.Equal(["--jq", ".status"], f.Calls.First(c => c[1].Contains("/compare/", StringComparison.Ordinal)).Skip(2));
    }

    [Theory]
    [InlineData("failed-run", "MAIN-RED")]
    [InlineData("no-artifact", "UNKNOWN")]
    [InlineData("green-retry", "UNKNOWN")]
    [InlineData("green-missing", "UNKNOWN")] // a green Windows shard published no coverage: its result is unknown
    [InlineData("retry-in-red-run", "UNKNOWN")] // the shard's retry passed; an unrelated job turned the run red
    public void A_linux_pass_never_hides_a_windows_failure_in_the_same_main_run(string run, string expected)
    {
        var f = TwoPrs();
        f.Main((900, 2, []), (800, 3, [("T.X", "Passed")]));
        if (run is not ("green-retry" or "green-missing")) f.Runs((900, 2, "failure"), (800, 3, "success"));
        f.Rest[$"repos/{Repo}/actions/runs/900/artifacts?per_page=100"] = run is "no-artifact" or "green-missing"
            ? Artifacts(("coverage-ubuntu-latest-1", 901))
            : Artifacts(("coverage-ubuntu-latest-1", 901), ("coverage-windows-latest-2", 902), ("test-hang-windows-latest-2", 903));
        f.Rest[$"repos/{Repo}/actions/runs/900/jobs?filter=latest&per_page=100"] =
            Jobs(("plan", "success"), ("app (win-x64)", run == "retry-in-red-run" ? "failure" : "success"), ("product (ubuntu-latest, 1/4)", "success"),
                ("product (windows-latest, 2/9)", run is "green-retry" or "green-missing" or "retry-in-red-run" ? "success" : "failure"));
        f.Zips[$"repos/{Repo}/actions/artifacts/901/zip"] = CiClusterTrxTests.Zip(("T.X", "Passed"));
        // A green run's Windows shard kept the failed first attempt beside the retry that passed (product-test-retry).
        f.Zips[$"repos/{Repo}/actions/artifacts/902/zip"] = run is "green-retry" or "retry-in-red-run"
            ? CiClusterTrxTests.Zip(("T.X", "Failed"), ("T.X", "Passed")) : CiClusterTrxTests.Zip(("T.X", "Failed"));
        f.Zips[$"repos/{Repo}/actions/artifacts/903/zip"] = CiClusterTrxTests.Zip(("T.X", "Failed"));
        var finding = Assert.Single(f.Classify().Findings);
        Assert.Equal((expected, (long?)900), (finding.Class, finding.MainRun));
        Assert.Empty(f.Compares);
        Assert.DoesNotContain(f.Calls, c => c[1] == $"repos/{Repo}/actions/runs/800/artifacts?per_page=100");
        Assert.Equal(run is "no-artifact" or "green-missing" ? 2 : 4, f.Downloads.Count);
    }

    [Fact]
    public void A_main_run_whose_reads_stop_at_the_cap_is_unknown_even_after_a_pass()
    {
        var f = TwoPrs();
        f.Main((900, 2, [("Else", "Passed")]), (800, 3, [("T.X", "Passed")]));
        f.Rest[$"repos/{Repo}/actions/runs/900/artifacts?per_page=100"] = Artifacts([.. Enumerable.Range(1, 45).Select(n => ($"coverage-windows-latest-{n}", (long)n))]);
        f.Rest[$"repos/{Repo}/actions/runs/900/jobs?filter=latest&per_page=100"] = Jobs([.. Enumerable.Range(1, 45).Select(n => ($"product (windows-latest, {n}/45)", "success"))]);
        foreach (var n in Enumerable.Range(1, 45)) f.Zips[$"repos/{Repo}/actions/artifacts/{n}/zip"] = CiClusterTrxTests.Zip(("Else", "Passed"));
        var (findings, s) = f.Classify();
        Assert.Equal(("UNKNOWN", (long?)900), (findings[0].Class, findings[0].MainRun));
        Assert.Equal(2 + CiClusterSession.MaxDownloads, f.Downloads.Count);
        Assert.Equal(["main run 900 coverage-windows-latest-5 not read (past the 40-download cap)"], s.Incomplete);
    }

    [Fact]
    public void A_failure_seen_in_a_main_run_with_an_unread_shard_is_unknown_not_main_red()
    {
        var f = TwoPrs();
        f.Main((900, 2, [("T.X", "Failed")]), (800, 3, [("T.X", "Passed")]));
        f.Rest[$"repos/{Repo}/actions/runs/900/artifacts?per_page=100"] = Artifacts(("coverage-ubuntu-latest-1", 901), ("coverage-windows-latest-2", 902));
        f.Rest[$"repos/{Repo}/actions/runs/900/jobs?filter=latest&per_page=100"] =
            Jobs(("product (ubuntu-latest, 1/4)", "failure"), ("product (windows-latest, 2/9)", "failure"));
        var (findings, s) = f.Classify(); // 902's download fails
        Assert.Equal(("UNKNOWN", (long?)900), (findings[0].Class, findings[0].MainRun));
        Assert.Equal(["main run 900 coverage-windows-latest-2 not read"], s.Incomplete);
    }

    [Fact]
    public void Unreadable_main_runs_warn_and_leave_the_cluster_unknown_and_no_cluster_reads_nothing()
    {
        var f = TwoPrs();
        f.MainRuns = "not json";
        var (findings, s) = f.Classify();
        Assert.Equal(("UNKNOWN", (long?)null), (findings[0].Class, findings[0].MainRun));
        Assert.StartsWith("couldn't read main's runs (", Assert.Single(s.Warnings), StringComparison.Ordinal);

        var none = new CiClusterFixture();
        Assert.Empty(none.Classify().Findings);
        Assert.Equal(["graphql"], none.Calls.Select(c => c[1]));
    }

    [Theory]
    [InlineData("trx/not-published-1.trx")] // stage-ci-diagnostics' name for it
    [InlineData("trx/other.trx")] // any .trx whose root is the marker
    public void A_withheld_first_attempt_beside_a_passing_retry_is_unknown(string marker)
    {
        var f = TwoPrs();
        f.Main((900, 2, [("T.X", "Passed")]), (800, 3, [("T.X", "Passed")]));
        f.Rest[$"repos/{Repo}/actions/runs/900/artifacts?per_page=100"] = Artifacts(("coverage-ubuntu-latest-1", 901), ("coverage-windows-latest-2", 902));
        f.Rest[$"repos/{Repo}/actions/runs/900/jobs?filter=latest&per_page=100"] =
            Jobs(("product (ubuntu-latest, 1/4)", "success"), ("product (windows-latest, 2/9)", "success"));
        // The Windows shard's first TRX was refused publication; only its passing retry was published.
        f.Zips[$"repos/{Repo}/actions/artifacts/902/zip"] = CiClusterTrxTests.ZipOf(a =>
        {
            CiClusterTrxTests.Write(a, marker, "<NotPublished />");
            CiClusterTrxTests.Write(a, "trx/retry-results/results-2.trx",
                $"<TestRun xmlns=\"{CiClusterTrxTests.Ns}\"><Results><UnitTestResult testName=\"T.X\" outcome=\"Passed\" /></Results></TestRun>");
        });
        var (findings, s) = f.Classify();
        Assert.Equal(("UNKNOWN", (long?)900), (findings[0].Class, findings[0].MainRun));
        Assert.Equal(["main run 900 coverage-windows-latest-2 not read"], s.Incomplete);
        Assert.Contains("NotPublished", Assert.Single(s.Warnings), StringComparison.Ordinal);
        Assert.Equal("Passed", CiClusterTrx.Outcomes(CiClusterTrxTests.Zip(("T.X", "Passed")), new(0), withheld: true)["T.X"]);
    }
}
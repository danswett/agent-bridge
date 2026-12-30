using System.Text.Json;
using static AgentBridge.Quality.Tests.CiClusterFixture;

namespace AgentBridge.Quality.Tests;

public sealed class CiClusterIssueTests
{
    const string Issues = $"repos/{Repo}/issues?state=open&labels=ci-cluster&per_page=100&page=1";

    static string[] Fields(IReadOnlyList<string> write, string key) =>
        [.. write.Where(a => a.StartsWith(key + "=", StringComparison.Ordinal)).Select(a => a[(key.Length + 1)..])];

    static string M(string test) => CiClusterIssue.Marker(test);

    static string Lines(params object[] items) => $"{items.Length}\n" + string.Join('\n', items.Select(i => JsonSerializer.Serialize(i)));

    /// <summary>Two armed PRs failing T.X, main green before them: PR-LOCAL, with PR 1's artifact giving a failure message.</summary>
    static CiClusterFixture PrLocal()
    {
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"], hoursAgo: 2));
        f.Zips[$"repos/{Repo}/actions/artifacts/101/zip"] = CiClusterTrxTests.ZipOf(a => CiClusterTrxTests.Write(a, "trx/a.trx",
            $"<TestRun xmlns=\"{CiClusterTrxTests.Ns}\"><Results><UnitTestResult testName=\"T.X\" outcome=\"Failed\"><Output><ErrorInfo>"
            + "<Message>\n  src/A.cs:12 names a machine\nsecond line</Message></ErrorInfo></Output></UnitTestResult></Results></TestRun>"));
        f.Main((900, 3, [("T.X", "Passed")]));
        return f;
    }

    [Fact]
    public void A_new_cluster_opens_one_labelled_issue_and_marks_each_pr_once()
    {
        var f = PrLocal();
        var output = f.Run();
        var open = f.Writes[0];
        Assert.Equal(["api", "-X", "POST", $"repos/{Repo}/issues"], open.Take(4));
        Assert.Equal(["CI cluster: T.X"], Fields(open, "title"));
        Assert.Equal(["ci-cluster", "pr-local"], Fields(open, "labels[]"));
        var body = Fields(open, "body").Single();
        Assert.StartsWith(M("T.X") + "\n**T.X** failed on 2 auto-merge-armed pull requests' product shards in the last 3 h. Class: **PR-LOCAL**", body, StringComparison.Ordinal);
        Assert.Contains("| #2 | b2 | [run 200 (ubuntu-latest 1)](https://github.com/o/r/actions/runs/200/job/2000) | not recorded |", body, StringComparison.Ordinal);
        Assert.Contains("| #1 | b1 | [run 100 (ubuntu-latest 1)](https://github.com/o/r/actions/runs/100/job/1000) | src/A.cs:12 names a machine |", body, StringComparison.Ordinal);
        Assert.Equal([$"repos/{Repo}/issues/2/comments", $"repos/{Repo}/issues/1/comments"], f.Writes.Skip(1).Select(w => w[3]));
        Assert.All(f.Writes.Skip(1), w => Assert.Equal(M("T.X") + "\nCI cluster: **T.X** is failing on this and other auto-merge-armed pull requests (PR-LOCAL); see #77.",
            Fields(w, "body").Single()));
        Assert.Contains("ci-cluster: open issue CI cluster: T.X (ci-cluster, pr-local).", output, StringComparison.Ordinal);
        Assert.Contains("- comment on PR #1", f.Summary, StringComparison.Ordinal);

        // The same cluster again, with its issue and comments in place, writes nothing.
        var again = PrLocal();
        again.Rest[Issues] = Lines(new { number = 77, title = "CI cluster: T.X", body, labels = new[] { "ci-cluster", "pr-local" } });
        foreach (var pr in new[] { 1, 2 }) again.Rest[$"repos/{Repo}/issues/{pr}/comments?per_page=100&page=1"] = Lines(new { id = pr * 10, body = Fields(f.Writes[1], "body").Single() });
        again.Run();
        Assert.Empty(again.Writes);
    }

    [Fact]
    public void Writes_stop_at_the_per_run_cap_and_the_run_counts_as_incomplete()
    {
        var f = new CiClusterFixture();
        string[] tests = [.. Enumerable.Range(0, CiClusterIssue.MaxWrites).Select(i => $"T.{i}")];
        f.Prs(f.Failed(1, tests), f.Failed(2, tests));
        f.Run();
        Assert.Equal(CiClusterIssue.MaxWrites, f.Writes.Count);
        Assert.NotEqual(0, JsonDocument.Parse(f.Json).RootElement.GetProperty("incomplete").GetArrayLength());
    }

    [Fact]
    public void A_class_change_relabels_the_issue_keeping_other_labels_and_edits_the_comment()
    {
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        f.Main((900, 3, [("T.X", "Failed")]));
        f.Rest[Issues] = Lines(new { number = 5, title = "CI cluster: T.X", body = M("T.X") + "\nold", labels = new[] { "ci-cluster", "pr-local", "keep-me" } });
        f.Rest[$"repos/{Repo}/issues/1/comments?per_page=100&page=1"] = Lines(new { id = 41, body = M("T.X") + "\nold" }, new { id = 42, body = M("T.XY") + "\nother" });
        f.Run();
        Assert.Equal(["api", "-X", "PATCH", $"repos/{Repo}/issues/5"], f.Writes[0].Take(4));
        Assert.Equal(["ci-cluster", "keep-me", "fixes-main"], Fields(f.Writes[0], "labels[]"));
        Assert.Contains("Main's newest run with this test failed it: fix main.", Fields(f.Writes[0], "body").Single(), StringComparison.Ordinal);
        Assert.Equal([("PATCH", $"repos/{Repo}/issues/comments/41"), ("POST", $"repos/{Repo}/issues/2/comments")], f.Writes.Skip(1).Select(w => (w[2], w[3])));
        Assert.EndsWith("(MAIN-RED); see #5.", Fields(f.Writes[1], "body").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_quiet_marked_issue_closes_only_after_a_complete_three_hour_read()
    {
        static CiClusterFixture Quiet()
        {
            var f = new CiClusterFixture();
            f.Prs(f.Failed(1, ["Still.Failing"]));
            f.Rest[Issues] = Lines(new { number = 8, title = "CI cluster: Old.Test", body = M("Old.Test") + "\nx", labels = new[] { "ci-cluster" } },
                new { number = 9, title = "CI cluster: Still.Failing", body = M("Still.Failing") + "\nx", labels = new[] { "ci-cluster" } },
                new { number = 10, title = "CI cluster: By.Hand", body = "filed by a person", labels = new[] { "ci-cluster" } });
            return f;
        }
        var f = Quiet();
        f.Run();
        var close = Assert.Single(f.Writes);
        Assert.Equal(["api", "-X", "PATCH", $"repos/{Repo}/issues/8", "-f", "state=closed", "-f", "state_reason=completed"], close);

        var shorter = Quiet();
        shorter.Run("--hours", "2");
        Assert.Empty(shorter.Writes);

        var missing = Quiet();
        missing.Rest[$"repos/{Repo}/actions/runs/100/artifacts?per_page=100"] = CiClusterFixture.Artifacts();
        Assert.Contains("ci-cluster: coverage incomplete: PR #1 run 100 has no test-hang-ubuntu-latest-1.", missing.Run(), StringComparison.Ordinal);
        Assert.Empty(missing.Writes);

        var withheld = Quiet();
        withheld.Zips[$"repos/{Repo}/actions/artifacts/101/zip"] = CiClusterTrxTests.ZipOf(a => CiClusterTrxTests.Write(a, "trx/not-published-1.trx", "<NotPublished />"));
        Assert.Contains("ci-cluster: coverage incomplete: PR #1 run 100 test-hang-ubuntu-latest-1 not read.", withheld.Run(), StringComparison.Ordinal);
        Assert.Empty(withheld.Writes);

        var unread = Quiet();
        unread.Zips.Clear();
        Assert.Contains("::warning::", unread.Run(), StringComparison.Ordinal);
        Assert.Empty(unread.Writes);
    }

    [Fact]
    public void Dry_run_writes_nothing_and_lists_what_it_would_do()
    {
        var f = PrLocal();
        var output = f.Run("--dry-run");
        Assert.Empty(f.Writes);
        Assert.Contains("ci-cluster: would open issue CI cluster: T.X (ci-cluster, pr-local).", output, StringComparison.Ordinal);
        Assert.Contains("ci-cluster: would comment on PR #2.", output, StringComparison.Ordinal);
        Assert.Contains("- would comment on PR #1", f.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Unreadable_issues_or_comments_warn_and_write_nothing_they_could_duplicate()
    {
        var f = PrLocal();
        f.Rest[Issues] = "not json";
        Assert.Contains("::warning::ci-cluster: couldn't read the open ci-cluster issues, so none was opened, updated or closed", f.Run(), StringComparison.Ordinal);
        Assert.Empty(f.Writes);

        var comments = PrLocal();
        comments.Rest[$"repos/{Repo}/issues/1/comments?per_page=100&page=1"] = "{";
        // A quiet marked issue stays open too: closing waits for a run with no warning at all.
        comments.Rest[Issues] = Lines(new { number = 8, title = "CI cluster: Old.Test", body = M("Old.Test") + "\nx", labels = new[] { "ci-cluster" } });
        Assert.Contains("::warning::ci-cluster: couldn't read PR #1's comments, so it wasn't marked", comments.Run(), StringComparison.Ordinal);
        Assert.Equal([$"repos/{Repo}/issues", $"repos/{Repo}/issues/2/comments"], comments.Writes.Select(w => w[3]));
    }

    [Fact]
    public void Listings_page_inside_the_call_budget_and_each_pr_is_read_once()
    {
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, ["T.X", "T.Y"]), f.Failed(2, ["T.X", "T.Y"]));
        f.Main((900, 3, [("T.X", "Passed"), ("T.Y", "Passed")]));
        // A full first page sends the read on to page 2 (which the fixture answers as empty).
        f.Rest[Issues] = "100\n" + JsonSerializer.Serialize(new { number = 9, title = "CI cluster: Old", body = M("Old") + "\nx", labels = new[] { "ci-cluster" } });
        f.Run();
        var reads = f.Calls.Select(c => c[1]).ToList();
        Assert.DoesNotContain(f.Calls, c => c.Contains("--paginate"));
        Assert.Contains($"repos/{Repo}/issues?state=open&labels=ci-cluster&per_page=100&page=2", reads);
        Assert.All(new[] { 1, 2 }, pr => Assert.Single(reads, r => r == $"repos/{Repo}/issues/{pr}/comments?per_page=100&page=1"));
        Assert.Equal(4, f.Writes.Count(w => w.Any(a => a.EndsWith("/comments", StringComparison.Ordinal)))); // 2 clusters x 2 PRs, from 2 reads

        var endless = new CiClusterFixture();
        endless.Prs(endless.Failed(1, ["T.X"]), endless.Failed(2, ["T.X"]));
        endless.Main((900, 3, [("T.X", "Passed")]));
        for (var page = 1; page <= 11; page++) endless.Rest[$"repos/{Repo}/issues?state=open&labels=ci-cluster&per_page=100&page={page}"] = "100\n";
        Assert.Contains("couldn't read the open ci-cluster issues", endless.Run(), StringComparison.Ordinal);
        Assert.Empty(endless.Writes);
        Assert.DoesNotContain(endless.Calls, c => c[1].EndsWith("&page=11", StringComparison.Ordinal));
    }

    [Fact]
    public void The_issue_body_stays_under_githubs_limit_however_long_its_cells()
    {
        var s = new CiClusterFixture().Session();
        var failures = Enumerable.Range(1, 50).Select(pr =>
        {
            s.FirstLines[(pr * 1000L, "T.X")] = new string('m', 5000);
            return new CiClusterFailure(pr, $"h{pr}", "ubuntu-latest", 1, pr * 100, pr * 1000, CiClusterFixture.Now, new string('b', 5000));
        }).ToList();
        var body = CiClusterIssue.Body(new CiClusterFinding("T.X", "PR-LOCAL", failures, null, CiClusterFixture.Now), s, 3);
        Assert.InRange(body.Length, 1, 65536);
        Assert.Contains("| #1 | " + new string('b', 299) + "… |", body, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('m', 301), body, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_row_shows_its_own_jobs_first_failure_line_when_one_pr_fails_a_test_in_two_jobs()
    {
        var s = new CiClusterFixture().Session();
        s.FirstLines[(1001L, "T.X")] = "ubuntu message";
        s.FirstLines[(1002L, "T.X")] = "windows message";
        var failures = new List<CiClusterFailure>
        {
            new(1, "h1", "ubuntu-latest", 1, 100, 1001, CiClusterFixture.Now, "b1"),
            new(1, "h1", "windows-latest", 2, 100, 1002, CiClusterFixture.Now, "b1"),
        };
        var body = CiClusterIssue.Body(new CiClusterFinding("T.X", "PR-LOCAL", failures, null, CiClusterFixture.Now), s, 3);
        Assert.Contains("(ubuntu-latest 1)](https://github.com/o/r/actions/runs/100/job/1001) | ubuntu message |", body, StringComparison.Ordinal);
        Assert.Contains("(windows-latest 2)](https://github.com/o/r/actions/runs/100/job/1002) | windows message |", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Untrusted_test_names_stay_inside_the_marker_and_the_issue_text()    {
        Assert.Matches("^<!-- ci-cluster:A_B_____x_:[0-9a-f]{12} -->$", M("A B-->\n<x>"));
        Assert.NotEqual(M("T(a.b)"), M("T(a,b)"));
        Assert.NotEqual(M(new string('x', 200) + "1"), M(new string('x', 200) + "2"));
        Assert.Equal("CI cluster: a : :error: :x", CiClusterIssue.Title("a\n::error::x"));
        Assert.Equal(256, CiClusterIssue.Title(new string('x', 300)).Length);
    }
}

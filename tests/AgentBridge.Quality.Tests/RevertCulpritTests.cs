using static AgentBridge.Quality.RevertCulprit;

namespace AgentBridge.Quality.Tests;

public class RevertCulpritTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-09T08:00:00Z");
    static readonly string Green = new('a', 40), Red = new('b', 40);
    static Run R(long id, int minutes, string? conclusion = "failure", int attempt = 1) =>
        new(id, attempt, conclusion, Now.AddMinutes(-minutes), id == 100 ? Green : Red);
    static Issue Entry(long id = 101, string test = "A.B.Test", int attempt = 1, string author = "github-actions") =>
        new(9, author, $"main-red: run={id} attempt={attempt} sha=ignored\n```\nJob: product\n  {test}\n```");
    static readonly Run[] Runs = [R(101, 20), R(100, 60, "success")];
    static Evidence Complete => new()
    {
        MainIssues = [Entry()],
        Comments = [],
        Quarantines = [],
        HeadPullExists = false,
        RevertPulls = [],
        CulpritIssues = [],
        CommitParentCounts = [1],
        Pulls = [new(42, true, "main", Red, "https://github.com/o/r/pull/42")]
    };
    static Result Eval(Evidence? evidence = null, IEnumerable<Run>? runs = null, int minutes = 15) =>
        Evaluate(runs ?? Runs, Now, minutes, "o/r", evidence ?? Complete);
    static void Is(Step step, Result result, string? reason = null)
    {
        Assert.Equal(step, result.Step);
        Assert.Equal(reason, result.Reason);
    }

    [Fact]
    public void Missing_evidence_requests_follow_the_original_short_circuit_read_order()
    {
        var e = new Evidence();
        Is(Step.MainIssues, Eval(e));
        e = e with { MainIssues = [Entry()] }; Is(Step.Comments, Eval(e));
        Assert.Equal(9, Eval(e).MainIssue!.Number);
        e = e with { Comments = [] }; Is(Step.Quarantines, Eval(e));
        e = e with { Quarantines = [] }; Is(Step.HeadPull, Eval(e));
        e = e with { HeadPullExists = false }; Is(Step.RevertPulls, Eval(e));
        e = e with { RevertPulls = [] }; Is(Step.CulpritIssues, Eval(e));
        e = e with { CulpritIssues = [] }; Is(Step.Commits, Eval(e));
        e = e with { CommitParentCounts = [1] }; Is(Step.Pulls, Eval(e));
        var result = Eval(e with { Pulls = Complete.Pulls });
        Is(Step.Revert, result);
        Assert.Equal(42, result.Culprit!.Number);
        Assert.Equal(Red, result.FirstRed!.Sha);
        Assert.Equal(Green, result.Green!.Sha);
        Assert.Equal(9, result.MainIssue!.Number);
        Assert.Equal(20, result.RedMinutes);
    }

    [Fact]
    public void Green_empty_and_ignored_only_runs_need_no_followup_reads()
    {
        foreach (var runs in new Run[][] { [], [R(1, 0, "success")],
            [R(1, 0, null), R(2, 0, "cancelled"), R(3, 0, "skipped")],
            [.. Runs, R(102, -10, "SUCCESS")] })
            Is(Step.Done, Eval(new(), runs), "main is not red");
        Is(Step.Done, Eval(new(), [R(100, 60, "success"), R(101, 14)]), "red for 14 of 15 minutes");
        Is(Step.MainIssues, Eval(new(), [R(100, 60, "success"), R(101, 15)]));
    }

    [Fact]
    public void Duration_and_culprit_selection_keep_distinct_future_window_and_tie_rules()
    {
        var future = Eval(runs: [.. Runs, R(102, -10, "success"), R(103, -20)]);
        Is(Step.Done, future, "no main-red entry for the newest run");
        Assert.Equal(103, future.FirstRed!.Id);
        Assert.Equal(20, future.RedMinutes);
        var closed = Eval(new(), [R(1, 80), R(100, 70, "success"), R(101, -5)]);
        Assert.Equal(80, closed.RedMinutes); // Now minus the last closed spell's start, not its end.
        Assert.Throws<InvalidOperationException>(() => Eval(runs: [R(101, -5)]));
        Assert.Throws<InvalidOperationException>(() => Eval(runs: [R(1, 1600), R(100, 1500, "success"), R(101, -5)]));
        var tied = Eval(runs: [R(100, 20, "success"), R(101, 20)]);
        Is(Step.Revert, tied);
        Is(Step.MainIssues, Eval(new(), [R(101, 20), R(100, 20, "success")]));
        foreach (var conclusion in new[] { "FAILURE", "timed_out", "STARTUP_FAILURE" })
            Is(Step.Revert, Eval(runs: [R(101, 20, conclusion), R(100, 60, "SUCCESS")]));
    }

    // Main's CI runs overlap and can finish out of order: the newest run by id decides, and an older run's late finish neither clears nor restarts a red spell.
    [Fact]
    public void A_late_older_completion_neither_clears_nor_restarts_the_red_spell()
    {
        var cleared = Eval(runs: [R(100, 5, "success"), R(101, 20)]);
        Is(Step.Revert, cleared);
        Assert.Equal(20, cleared.RedMinutes);
        var restarted = Eval(Complete with { Comments = [Entry(102)] }, [R(100, 10, "success"), R(101, 40), R(102, 5)]);
        Is(Step.Revert, restarted);
        Assert.Equal(101, restarted.FirstRed!.Id);
        Assert.Equal(40, restarted.RedMinutes);
        Is(Step.Done, Eval(new(), [R(99, 5), R(100, 30, "success")]), "main is not red");
    }

    [Fact]
    public void Entries_require_trusted_bots_exact_marker_prefix_and_latest_current_attempt()
    {
        Is(Step.Done, Eval(Complete with { MainIssues = [] }), "no main-red entry for the newest run");
        Is(Step.Done, Eval(Complete with { MainIssues = [Entry(author: "danswett")] }), "no main-red entry for the newest run");
        foreach (var body in new[] { Entry(10).Body, Entry(attempt: 10).Body, Entry().Body.ToUpperInvariant(), " " + Entry().Body })
            Is(Step.Done, Eval(Complete with { MainIssues = [Entry() with { Body = body }] }), "no main-red entry for the newest run");
        var replacement = Entry(test: "Replacement");
        var e = Complete with
        {
            MainIssues = [Entry(author: "outsider"), Entry(author: "APP/GITHUB-ACTIONS")],
            Comments = [replacement with { Body = replacement.Body.Replace("\n", "\r\n") }, Entry(test: "Ignored", author: "danswett")]
        };
        Assert.Equal(new[] { "Replacement" }, Eval(e).Tests);
        Is(Step.Done, Eval(e with { Comments = [Entry(test: "log was unreadable")] }),
            "no failed test that is neither infra nor quarantined");
    }

    [Theory]
    [InlineData("no test name was found")]
    [InlineData("LOG WAS UNREADABLE")]
    public void Sentinel_only_entries_do_not_request_dedup_or_proof(string sentinel) =>
        Is(Step.Done, Eval(Complete with { MainIssues = [Entry(test: sentinel)], HeadPullExists = null }),
            "no failed test that is neither infra nor quarantined");

    [Theory]
    [InlineData("A.B.Test", true)]
    [InlineData("`a.b.test`", true)]
    [InlineData("A.B.Test.Other", false)]
    [InlineData("A.B.Test-other", false)]
    [InlineData("prefix/A.B.Test", false)]
    [InlineData("prefix-A.B.Test", false)]
    [InlineData("A.B.Test/path", false)]
    [InlineData("Prefix.A.B.Test", false)]
    public void Quarantine_requires_a_standalone_name_in_title_or_body(string text, bool quarantined)
    {
        foreach (var author in new[] { "danswett", "app/github-actions", "GITHUB-ACTIONS", "github-actions[bot]", "outsider" })
            foreach (var title in new[] { true, false })
            {
                var e = Complete with { Quarantines = [new(3, author, title ? "" : text, title ? text : "")] };
                Assert.Equal(quarantined && author != "outsider" ? Step.Done : Step.Revert, Eval(e).Step);
            }
        Assert.Equal(Step.Revert, Eval(Complete with
        {
            MainIssues = [Entry(test: "file.spec.mjs:43")],
            Quarantines = [new(3, "danswett", "file.spec.mjs:430")]
        }).Step);
    }

    [Theory]
    [InlineData("A.B.Test", true)]
    [InlineData("a.b.test", false)]
    [InlineData("A.B.Test.Other", false)]
    [InlineData("A.B.Te\u200bst", true)]
    [InlineData(null, false)]
    public void Every_run_requires_its_current_attempt_and_case_sensitive_test_intersection(string? middle, bool revert)
    {
        var e = Complete with { Comments = [Entry(102, middle ?? "obsolete", attempt: middle is null ? 1 : 2), Entry(103)] };
        var result = Eval(e, [R(103, 1), .. Runs, R(102, 10, attempt: 2)]);
        Assert.Equal(revert ? Step.Revert : Step.Issue, result.Step);
        if (middle is null) Assert.Contains("run 102 has no main-red entry", result.Reason);
        else if (!revert) Assert.Contains("no failing test", result.Reason);
    }

    [Fact]
    public void Intersection_retains_newest_order_duplicates_and_real_tests_for_fallback()
    {
        var e = Complete with { MainIssues = [Entry(test: "B\n  A\n  A")], Comments = [Entry(102, "A\n  B\n  A")] };
        Assert.Equal(new[] { "A", "B", "A" }, Eval(e, [.. Runs, R(102, 1)]).Tests);
        var missing = Eval(e with { Comments = [Entry(103, "C")] }, [.. Runs, R(102, 10), R(103, 1)]);
        Assert.Equal(new[] { "C" }, missing.Tests);
        Assert.Contains("run 102", missing.Reason);
        Is(Step.Issue, Eval(Complete, [R(101, 20)]), "no green main run precedes the red spell");
    }

    [Theory]
    [InlineData("https://github.com/o/r/issues/9", true)]
    [InlineData("HTTPS://GITHUB.COM/O/R/ISSUES/9#anchor", true)]
    [InlineData("https://github.com/o/r/issues/90", false)]
    [InlineData("marker", true)]
    [InlineData("upper-marker", false)]
    [InlineData("substring-marker", false)]
    public void Dedup_is_bot_only_links_use_digit_boundaries_and_markers_are_exact_lines(string text, bool matches)
    {
        var marker = "revert-culprit: first-red=" + Red;
        var body = text switch
        {
            "marker" => "x\r\n" + marker + "\r\n",
            "upper-marker" => marker.ToUpperInvariant(),
            "substring-marker" => marker + " extra",
            _ => text
        };
        foreach (var author in new[] { "GITHUB-ACTIONS[BOT]", "danswett" })
        {
            var item = new Issue(88, author, body);
            var e = Complete with { RevertPulls = [item] };
            Is(matches && author != "danswett" ? Step.Done : Step.Revert, Eval(e),
                matches && author != "danswett" ? "revert PR already exists" : null);
            Is(matches && author != "danswett" ? Step.Done : Step.Revert,
                Eval(Complete with { CulpritIssues = [item] }), matches && author != "danswett" ? "culprit issue already exists" : null);
        }
        Is(Step.Done, Eval(new() { MainIssues = [Entry()], Comments = [], Quarantines = [], HeadPullExists = true }),
            "revert PR already exists");
    }

    [Theory]
    [InlineData(new int[0])]
    [InlineData(new[] { 1, 2 })]
    [InlineData(new[] { 2 })]
    [InlineData(new[] { 0 })]
    public void Only_one_nonmerge_nonroot_commit_reaches_pull_evidence(int[] parents) =>
        Assert.Contains("commits (or a merge commit)", Eval(Complete with { CommitParentCounts = parents, Pulls = null }).Reason);

    // #8282 slice 3: a merge-queue batch lands several squash commits at once. It is never reverted automatically: the issue
    // names each batch pull request (oldest first) so a person reverts them one at a time.
    [Fact]
    public void A_queue_batch_names_each_pull_request_and_is_never_reverted()
    {
        string c = new('c', 40);
        var batch = Complete with { CommitParentCounts = [1, 1], CommitShas = [c, Red], Pulls = null };
        Is(Step.Commits, Eval(batch with { CommitShas = null }));
        Is(Step.Pulls, Eval(batch));
        Assert.Equal([c, Red], Eval(batch).Batch);
        var named = Eval(batch with { Pulls = [Complete.Pulls![0], new(41, true, "main", c.ToUpperInvariant())] });
        Is(Step.Issue, named, "a merge-queue batch of 2 commits (#41, #42) landed between the last green run and the first red run; none is reverted automatically: revert them one at a time");
        Assert.Null(named.Culprit);
        Assert.Contains("(commit cccccccccccc, #42)", Eval(batch with { Pulls = Complete.Pulls }).Reason);
        Assert.Contains("(commit cccccccccccc, #42)", Eval(batch with { Pulls = [Complete.Pulls![0], new(41, false, "main", c)] }).Reason);
        Assert.Contains("21 commits (or a merge commit)", Eval(Complete with { CommitParentCounts = Enumerable.Repeat(1, 21).ToArray(), Pulls = null }).Reason);
    }

    [Fact]
    public void Only_one_matching_merged_main_pull_proves_the_culprit()
    {
        var p = Complete.Pulls![0];
        foreach (var pulls in new Pull[][] { [], [p, p], [p with { Merged = false }],
            [p with { Base = "other" }], [p with { Sha = Green }] })
            Assert.Contains("merged pull requests", Eval(Complete with { Pulls = pulls }).Reason);
        Is(Step.Revert, Eval(Complete with { Pulls = [p with { Base = "MAIN", Sha = Red.ToUpperInvariant() }] }));
        var moved = Eval(Complete with
        {
            MainIssues = [Entry(102)],
            RevertPulls = [new(2, "github-actions", "Main red: https://github.com/o/r/issues/9")]
        },
            [R(100, 60, "success"), R(102, 16) with { Sha = Green }]);
        Is(Step.Done, moved, "revert PR already exists");
    }

    [Fact]
    public void Regex_case_matching_uses_current_culture_but_operators_keep_invariant_comparisons()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
            var e = Complete with { MainIssues = [Entry(test: "File.Test")], Quarantines = [new(3, "DANSWETT", "FILE.TEST")] };
            Is(Step.Revert, Eval(e));
            Is(Step.Revert, Eval(Complete with { RevertPulls = [new(4, "GITHUB-ACTIONS[BOT]", "HTTPS://GITHUB.COM/O/R/ISSUES/9")] }));
            Is(Step.Revert, Eval(Complete with { Pulls = [Complete.Pulls![0] with { Base = "MAIN" }] }));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }
}

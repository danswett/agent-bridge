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
    [InlineData(new[] { 1, 1 })]
    [InlineData(new[] { 2 })]
    [InlineData(new[] { 0 })]
    public void Only_one_nonmerge_nonroot_commit_reaches_pull_evidence(int[] parents) =>
        Assert.Contains("commits (or a merge commit)", Eval(Complete with { CommitParentCounts = parents, Pulls = null }).Reason);

    static readonly string[] Batch = [new('c', 40), new('d', 40), Red];
    static Evidence BatchEvidence(params string[][] files) => Complete with
    {
        CommitParentCounts = [1, 1, 1],
        CommitShas = Batch,
        Pulls = null,
        BatchPulls = Batch.Select((sha, i) => (IReadOnlyList<Pull>)[new(40 + i, true, "main", sha)]).ToArray(),
        Suites = [new() { Id = "product", Triggers = ["src/**"], Command = "dotnet test --filter \"FullyQualifiedName~A.B|FullyQualifiedName~Other\"" },
            new() { Id = "docs", Triggers = ["docs/**"], Command = "dotnet test --filter FullyQualifiedName~Docs" }],
        PullFiles = files.Select((f, i) => (40 + i, (IReadOnlyList<string>)f)).ToDictionary(p => p.Item1, p => p.Item2)
    };

    [Fact]
    public void A_batch_names_the_one_member_whose_files_the_failing_suites_own()
    {
        var e = BatchEvidence(["docs/a.md"], ["SRC/X.cs", "docs/b.md"], ["quality/c.yml"]);
        Is(Step.BatchPulls, Eval(e with { BatchPulls = null }));
        Is(Step.Suites, Eval(e with { Suites = null }));
        Is(Step.PullFiles, Eval(e with { PullFiles = null }));
        var result = Eval(e);
        Is(Step.Revert, result);
        Assert.Equal((41, Batch[1], Batch[0]), (result.Culprit!.Number, result.CulpritSha, result.CulpritParent));
        result = Eval(BatchEvidence(["src/x.cs"], [], []));
        Assert.Equal((40, Batch[0], Green), (result.Culprit!.Number, result.CulpritSha, result.CulpritParent));
        Assert.Equal((42, Red, Green), (Eval().Culprit!.Number, Eval().CulpritSha, Eval().CulpritParent));
    }

    [Fact]
    public void An_ambiguous_batch_reverts_nothing_and_lists_the_candidates()
    {
        const string batch = "a merge-queue batch of 3 pull requests (#40, #41, #42) landed between the last green run and the first red run";
        Is(Step.Issue, Eval(BatchEvidence(["docs/a.md"], [], ["quality/c.yml"])), $"{batch}, and none changed files owned by the failing suites (product)");
        Is(Step.Issue, Eval(BatchEvidence(["src/a.cs"], [], ["src/b.cs"])), $"{batch}, and #40, #42 changed files owned by the failing suites (product)");
        Is(Step.Issue, Eval(BatchEvidence(["src/a.cs"], [], []) with { MainIssues = [Entry(test: "Z.Unowned")] }),
            $"{batch}, and no catalog suite's test filter names a failing test");
        var e = BatchEvidence(["src/a.cs"], [], []);
        Is(Step.Issue, Eval(e with { BatchPulls = [e.BatchPulls![0], [], e.BatchPulls[2]] }), $"batch commit {Batch[1][..12]} has 0 merged pull requests");
        Assert.Contains("6 commits (or a merge commit)", Eval(e with { CommitParentCounts = [1, 1, 1, 1, 1, 1], CommitShas = [.. Batch, .. Batch] }).Reason);
        Assert.Contains("3 commits (or a merge commit)", Eval(e with { CommitParentCounts = [1, 2, 1] }).Reason);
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

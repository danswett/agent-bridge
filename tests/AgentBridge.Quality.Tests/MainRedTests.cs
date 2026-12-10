using static AgentBridge.Quality.MainRed;

namespace AgentBridge.Quality.Tests;

public class MainRedTests
{
    const string Test = "A.B.C.Method", Bot = "github-actions";
    static Run R(long id = 100, int n = 1, string? conclusion = "failure", string status = "completed") =>
        new(id, id, n, conclusion, "abcdef0123456789", status);
    static Job J(string name = "pwa-e2e", string test = Test) => new(name, "failure", [test]);
    static Evidence E => new([], [], [J()], [new() { Tier = "post-merge", TierJobs = ["pwa-e2e", "probe, light"] }]);
    static Plan Eval(Evidence? e = null, Run? run = null, Run? recovery = null) => Evaluate(run ?? R(), "o/r", recovery, e ?? E);
    static Issue Entry(string body = "", string author = Bot, string state = "OPEN", string title = "") =>
        new(9, author, body == "" ? Eval().Body! : body, state, title);
    static Evidence Pair => E with { Issues = [Entry()] };
    static DateTimeOffset At(int second) => DateTimeOffset.Parse("2026-11-20T12:00:00Z").AddSeconds(second);
    static Comment C(string body, int second = 1, string author = Bot) => new(author, body, At(second));
    static string Mark(int n) => Eval().Body!.Replace("attempt=1", $"attempt={n}");

    [Fact]
    public void Stages_stop_before_missing_evidence_and_select_only_guardian_issues()
    {
        Assert.Equal(Step.Issues, Eval(new()).Step);
        Assert.Equal(Step.Comments, Eval(new([Entry()])).Step);
        Assert.Equal(Step.Jobs, Eval(new([], [])).Step);
        Assert.Equal(Step.Create, Eval(E with { Issues = [Entry(author: "stranger")] }).Step);
        Assert.Equal(10, Eval(Pair with { Issues = [Entry(state: "CLOSED"), Entry() with { Number = 10 }] }, R(n: 2)).Issue!.Number);
        Assert.Equal(Step.Create, Eval(Pair with { Issues = [Entry(state: "CLOSED")] }, R(n: 2)).Step);
        Assert.Equal(Step.Done, Eval(Pair with { Issues = [Entry(state: "CLOSED")] }, R(n: 1)).Step);
        Assert.Equal(Step.Comment, Eval(Pair with { Issues = [Entry(author: "APP/GITHUB-ACTIONS")] }, R(n: 2)).Step);
    }

    [Theory]
    [InlineData("cancelled", "Done")] [InlineData("skipped", "Done")] [InlineData(null, "Done")]
    [InlineData("startup_failure", "Create")] [InlineData("timed_out", "Create")] [InlineData("FAILURE", "Create")]
    public void Only_decisive_conclusions_publish(string? conclusion, string step) => Assert.Equal(step, Eval(run: R(conclusion: conclusion)).Step.ToString());

    [Fact]
    public void Recovery_retries_close_without_duplicate_comments_but_never_over_newer_evidence()
    {
        Assert.Equal(Step.Done, Eval(run: R(conclusion: "success")).Step);
        var close = Eval(Pair, R(n: 2, conclusion: "success"));
        Assert.Equal(Step.Close, close.Step);
        Assert.Equal("main-red: green again, run=100 attempt=2, sha=abcdef01", close.Body);
        var saved = Pair with { Comments = [C(close.Body!)] };
        Assert.Null(Eval(saved, R(n: 2, conclusion: "success")).Body);
        Assert.Equal(Step.Done, Eval(saved with { Comments = [.. saved.Comments!, C(Mark(3))] }, R(n: 2, conclusion: "success")).Step);
        Assert.Equal(Step.Done, Eval(Pair).Step);
        Assert.Equal(Step.Done, Eval(Pair with { Comments = [C(Mark(3))] }, R(n: 2)).Step);
        Assert.Equal(Step.Comment, Eval(Pair with { Comments = [C(Mark(3), author: "stranger")] }, R(n: 2)).Step);
    }

    [Fact]
    public void Newest_decisive_attempt_wins_over_stale_neutral_and_running_events()
    {
        foreach (var neutral in new[] { "cancelled", "skipped", "running" })
            foreach (var conclusion in new[] { "failure", "success" })
            {
                var newer = R(102, conclusion: neutral, status: neutral == "running" ? "in_progress" : "completed");
                var selected = Select(R(), "o/r", [R(), R(101, conclusion: conclusion), newer], []);
                Assert.Equal(101, Assert.Single(selected.Publish).Id);
                Assert.Equal(conclusion, selected.Publish[0].Conclusion);
            }
        var latest = R(n: 4, conclusion: null, status: "in_progress");
        Assert.Equal(3, Select(R(), "o/r", [latest], []).MissingAttempt!.Attempt);
        var attempts = new[] { R(), R(n: 2, conclusion: "success"), R(n: 3, conclusion: "cancelled") };
        var result = Select(R(), "o/r", [latest], attempts);
        Assert.Equal(new[] { 1, 2 }, result.Publish.Select(r => r.Attempt));
        Assert.Equal(2, result.Recovery!.Attempt);
        Assert.Equal(2, Select(R(), "o/r", [R(n: 3)], []).MissingAttempt!.Attempt);
        Assert.Equal(2, Select(R(), "o/r", [R(n: 3)], attempts).Recovery!.Attempt);
        Assert.Equal(100, Assert.Single(Select(R(), "o/r", [R(101, status: "in_progress")], []).Publish).Id);
        Assert.Empty(Select(R(conclusion: "skipped"), "o/r", [], []).Publish);
        Assert.Empty(Select(R(status: "in_progress"), "o/r", [], []).Publish);
        foreach (var bad in new[] { R() with { Path = "other.yml" }, R() with { Event = "pull_request" },
            R() with { Branch = "topic" }, R() with { Repository = "fork/r" }, R(n: 0) })
            Assert.Empty(Select(bad, "o/r", [R(101, conclusion: "success")], []).Publish);
        Assert.Throws<ArgumentException>(() => Select(R(0), "o/r", [], []));
        Assert.Throws<ArgumentException>(() => Select(R(), "bad", [], []));
    }

    [Fact]
    public void Every_event_delivery_order_converges_on_the_same_closed_incident()
    {
        var attempts = new[] { R(99), R(), R(n: 2), R(n: 3, conclusion: "success"), R(n: 4, conclusion: "cancelled"), R(101, conclusion: "skipped") };
        var events = new[] { attempts[0], attempts[1], attempts[3], attempts[4] };
        for (var order = 0; order < 24; order++)
        {
            var remaining = events.ToList(); var index = order; Issue? issue = null; var comments = new List<Comment>();
            for (var count = 4; count > 0; count--)
            {
                var trigger = remaining[index % count]; remaining.RemoveAt(index % count); index /= count;
                var selection = Select(trigger, "o/r", [attempts[4], attempts[5]], attempts);
                foreach (var run in selection.Publish)
                {
                    var plan = Eval(E with { Issues = issue is null ? [] : [issue], Comments = comments }, run, selection.Recovery);
                    if (plan.Step == Step.Create) issue = Entry(plan.Body!);
                    if (plan.Step == Step.Close) issue = issue! with { State = "CLOSED" };
                    if (plan.Step is Step.Comment or Step.Close && plan.Body is not null) comments.Add(C(plan.Body!));
                }
            }
            Assert.Equal("CLOSED", issue!.State);
            Assert.Contains("green again, run=100 attempt=3", comments[^1].Body);
        }
    }

    [Fact]
    public void Tier_jobs_are_exact_fail_closed_and_the_gate_is_only_an_echo()
    {
        Assert.Contains("post-merge tier only", Eval().Title);
        Assert.Contains("never counts these jobs", Eval().Body);
        Assert.Contains("post-merge tier only", Eval(E with { Tiers = [new() { Tier = "POST-MERGE", TierJobs = ["pwa-e2e"] }] }).Title);
        foreach (var jobs in new Job[][] { [J(), J("probe, light")] })
            Assert.Contains("post-merge tier only", Eval(E with { Jobs = jobs }).Title);
        foreach (var jobs in new Job[][] { [], [J("quality-gate")], [J(), J("quality-gate")], [J("product"), J()], [J("light")], [J("PWA-E2E")] })
            Assert.Contains("CI failing", Eval(E with { Jobs = jobs }).Title);
        foreach (var tiers in new IReadOnlyList<Suite>?[] { null, [], [new() { Tier = "blocking", TierJobs = ["pwa-e2e"] }] })
            Assert.Contains("CI failing", Eval(E with { Tiers = tiers }).Title);
        Assert.Equal(Step.Create, Eval(E with { Jobs = [J() with { Conclusion = "timed_out" }] }).Step);
        Assert.Contains("No failed jobs", Eval(E with { Jobs = [J() with { Conclusion = "success" }] }).Body);
        var issue = Entry(title: "Main red, post-merge tier only (abcdef01)");
        Assert.True(Eval(Pair with { Issues = [issue], Jobs = [J("product")] }, R(n: 2)).Rename);
        Assert.False(Eval(Pair with { Issues = [issue] }, R(n: 2)).Rename);
    }

    [Fact]
    public void Evidence_is_bounded_sanitized_and_unreadable_logs_are_not_test_names()
    {
        var body = Eval(E with { Jobs = [J("@someone `\n# injected", "login\u200b.spec.mjs:43")] }).Body!;
        Assert.DoesNotContain("@", body); Assert.Contains("[at]someone", body); Assert.Contains("[sanitized]", body);
        Assert.DoesNotContain("\u200b", body, StringComparison.Ordinal);
        Assert.Equal(2, body.Split('\n').Count(l => l == "```"));
        body = Eval(E with { Jobs = [new(new string('x', 20000), "failure", Enumerable.Repeat(new string('x', 20000), 100).ToArray())] }).Body!;
        Assert.True(body.Length <= 12000); Assert.EndsWith("```", body); Assert.Null(SingleTest(body));
        Assert.Contains("log was unreadable", Eval(E with { Jobs = [J() with { LogReadable = false }] }).Body);
        Assert.Contains("no test name was found", Eval(E with { Jobs = [J() with { Tests = [] }] }).Body);
    }

    [Theory]
    [InlineData("app (win-arm64)", true)]
    [InlineData("app-installer (win-x64)", true)]
    [InlineData("app-pack (win-arm64)", true)]
    [InlineData("app-pack (win-x64)", false)]
    [InlineData("app (win-x64)", false)]
    [InlineData("pwa-e2e", false)]
    public void Packaging_gate_echoes_preserve_post_merge_classification_without_hiding_its_own_failure(string job, bool postOnly)
    {
        var evidence = E with
        {
            Jobs = [J(job), J("app-gate") with { Tests = [] }],
            Tiers = [new() { Tier = "post-merge", TierJobs = ["app-pack (win-arm64)", "app (win-arm64)", "app-installer (win-x64)", "pwa-e2e"] }]
        };
        var plan = Eval(evidence);
        Assert.Contains(postOnly ? "post-merge tier only" : "CI failing", plan.Title);
        Assert.Equal(postOnly ? Test : null, SingleTest(plan.Body!));
        Assert.Contains("CI failing", Eval(evidence with { Jobs = [J("app-gate")] }).Title);
        var unexplained = Eval(evidence with { Jobs = [.. evidence.Jobs!, J("quality-gate") with { Tests = [] }] });
        Assert.Contains("CI failing", unexplained.Title);
        Assert.Null(SingleTest(unexplained.Body!));
    }

    [Theory]
    [InlineData("A.B.C.Method", true)] [InlineData("login.spec.mjs:43", true)] [InlineData("path/a.spec.mjs:1", true)]
    [InlineData("A.B.C.M\u200beth", false)] [InlineData("login.spec.mjs:0", false)] [InlineData("log was unreadable", false)]
    [InlineData("A.B", false)] [InlineData("A.B.C\n  A.B.Other", false)] [InlineData("A.B.C [sanitized]", false)]
    public void Only_one_supported_ordinal_test_per_post_merge_job_can_request(string test, bool valid)
    {
        var entry = $"Job (post-merge-tier): light\n  {test}\nJob: quality-gate\n  ignored";
        Assert.Equal(valid ? test : null, SingleTest(entry));
        Assert.Null(SingleTest(entry + "\nJob: product\n  " + test));
        Assert.Null(SingleTest(entry + "\nJob (post-merge-tier): other\n  Other.Test.Name"));
    }

    [Fact]
    public void A_pair_records_one_intent_retries_refusals_and_stops_after_completion_or_other_intent()
    {
        Assert.Null(Eval().QuarantineTest);
        var pair = Eval(Pair, R(n: 2));
        Assert.Equal(Test, pair.QuarantineTest); Assert.Contains("quality/quarantine-pr.ps1 -RunId 100", pair.Body);
        Assert.Equal($"quarantine-completed: test={Test} run=100 attempt=2", pair.Completion);
        var pending = Pair with { Comments = [C(pair.Body!)] };
        Assert.Equal(Test, Eval(pending, R(n: 3)).QuarantineTest);
        Assert.DoesNotContain("quarantine-request:", Eval(pending, R(n: 3)).Body);
        Assert.Null(Eval(pending with { Comments = [C(pair.Body!), C(pair.Completion!)] }, R(n: 3)).QuarantineTest);
        Assert.Null(Eval(pending, R(n: 3), R(n: 2, conclusion: "success")).QuarantineTest);
        Assert.Null(Eval(Pair with { Jobs = [J(test: "A.B.C.Other")] }, R(n: 2)).QuarantineTest);
        Assert.Null(Eval(Pair with { Comments = [C(pair.Body!.Replace(Test, "A.B.C.Other"))] }, R(n: 3)).QuarantineTest);
        Assert.Null(Eval(Pair with { Comments = [C(pair.Body!.Replace($"quarantine-request: test={Test}", "quarantine-request: test=A.B.C.Other"))] }, R(n: 3)).QuarantineTest);
        Assert.Null(Eval(Pair with { Comments = [C(pair.Body! + $"\nquarantine-completed: test={Test}")] }, R(n: 3)).QuarantineTest);
        Assert.Equal(Test, Eval(Pair with { Comments = [C(pair.Completion!, author: "stranger")] }, R(n: 3)).QuarantineTest);
        foreach (var jobs in new Job[][] { [J(), J("probe, light")] })
            Assert.Equal(Test, Eval(Pair with { Jobs = jobs }, R(n: 2)).QuarantineTest);
        foreach (var jobs in new Job[][] { [J() with { LogReadable = false }], [J() with { Tests = [] }], [J(test: "A.B.C.M\u200beth")],
            [J(), J("probe, light", "a.B.C.Method")], [J() with { Tests = [Test, Test] }], [J(), J("quality-gate")], [J("quality-gate")], [J("product")] })
            Assert.Null(Eval(Pair with { Jobs = jobs }, R(n: 2)).QuarantineTest);
        foreach (var enabled in new[] { null, "", "ON", "o\u200bn" }) Assert.False(CanRequest(enabled, true));
        Assert.False(CanRequest("on", false)); Assert.True(CanRequest("on", true));
    }

    [Fact]
    public void Recovery_streaks_and_legacy_completions_are_placed_or_refused_before_any_write()
    {
        var recovered = Pair with { Comments = [C(Mark(4), 4)] };
        Assert.Equal(Test, Eval(recovered, R(n: 5), R(n: 3, conclusion: "success")).QuarantineTest);
        var oldIntent = Mark(2) + $"\nquarantine-request: test={Test}\nquarantine-completed: test={Test}";
        var newStreak = Eval(recovered with { Issues = [Entry(oldIntent)] }, R(n: 5), R(n: 3, conclusion: "success"));
        Assert.Equal(Test, newStreak.QuarantineTest);
        Assert.Contains("quarantine-request: test=" + Test, newStreak.Body);
        foreach (var completion in new[] { $"quarantine-completed: test={Test} run=100 attempt=2", $"quarantine-completed: test={Test}" })
        {
            var old = recovered with { Comments = [C(Mark(2), 1), C(completion, 2), C(Mark(4), 4)] };
            Assert.Equal(Test, Eval(old, R(n: 5), R(n: 3, conclusion: "success")).QuarantineTest);
            Assert.Null(Eval(Pair with { Comments = [C(completion)] }, R(n: 2)).QuarantineTest);
        }
        foreach (var bad in new[] { new Comment(Bot, $"quarantine-completed: test={Test}"),
            C($"quarantine-completed: test={Test} run=100"), C($"quarantine-completed: test={Test}", 4) })
            Assert.Throws<InvalidOperationException>(() => Eval(recovered with { Comments = [C(Mark(2), 1), C(Mark(4), 4), bad] }, R(n: 5), R(n: 3, conclusion: "success")));
        Assert.Throws<InvalidOperationException>(() => Eval(Pair with { Issues = [Entry("unplaceable")], Comments = [C(Eval().Body!), C($"quarantine-completed: test={Test}", 0)] }, R(n: 2)));
    }
}

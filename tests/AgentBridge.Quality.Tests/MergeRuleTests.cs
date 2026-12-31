using YamlDotNet.RepresentationModel;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

public partial class MergeRuleTests
{
    const string Head = "abcdef0123456789abcdef0123456789abcdef01";
    const string Older = "0000000123456789abcdef0123456789abcdef01";

    static (GhCli Client, List<IReadOnlyList<string>> Calls, List<TimeSpan> Delays, List<string> Log) ScriptedRead(
        params (int Exit, string Out, string Err)[] answers)
    {
        var calls = new List<IReadOnlyList<string>>();
        var delays = new List<TimeSpan>();
        var log = new List<string>();
        var client = new GhCli((args, _) =>
        {
            calls.Add(args);
            return answers[Math.Min(calls.Count - 1, answers.Length - 1)];
        }, delays.Add, log.Add);
        return (client, calls, delays, log);
    }

    [Theory]
    [InlineData("gh: HTTP 500")]
    [InlineData("gh: HTTP 501")]
    [InlineData("gh: HTTP 502")]
    [InlineData("gh: HTTP 503")]
    [InlineData("gh: HTTP 504")]
    [InlineData("gh: HTTP 429")]
    [InlineData("You have exceeded a secondary rate limit")]
    [InlineData("read: connection reset by peer")]
    [InlineData("i/o timeout")]
    [InlineData("connection timed out")]
    [InlineData("context deadline exceeded")]
    [InlineData("net/http: TLS handshake timeout")]
    [InlineData("remote error: tls: handshake failure")]
    [InlineData("EOF")]
    public void A_transient_body_read_uses_the_second_answer_and_logs_its_attempt_count(string error)
    {
        var (client, calls, delays, log) = ScriptedRead((1, "", error), (0, """{"total_count":1}""", ""));

        using var doc = client.Rest("repos/o/r/actions/workflows/ci.yml/runs");

        Assert.Equal(1, doc.RootElement.GetProperty("total_count").GetInt32());
        Assert.Equal(2, calls.Count);
        Assert.Equal([TimeSpan.FromSeconds(2)], delays);
        Assert.Contains("after 2 attempts", Assert.Single(log), StringComparison.Ordinal);
    }

    [Fact]
    public void Three_transient_answers_stop_with_the_attempt_count_and_bounded_backoff()
    {
        var (client, calls, delays, log) = ScriptedRead((1, "", "gh: HTTP 502"));

        var error = Assert.Throws<InvalidOperationException>(() => client.Rest("repos/o/r/actions/workflows/ci.yml/runs"));

        Assert.Contains("after 3 attempts", error.Message, StringComparison.Ordinal);
        Assert.Equal(3, calls.Count);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)], delays);
        Assert.Empty(log);
    }

    [Fact]
    public void The_third_answer_can_recover_after_a_truncated_answer_and_a_transient_error()
    {
        var (client, calls, delays, log) = ScriptedRead((1, "", "unexpected EOF"), (1, "", "gh: HTTP 503"), (0, "{}", ""));

        using var doc = client.Rest("repos/o/r/actions/workflows/ci.yml/runs");

        Assert.Equal(3, calls.Count);
        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
        Assert.Contains("after 3 attempts", Assert.Single(log), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "", "")]
    [InlineData(0, " \t", "")]
    [InlineData(1, "", "unexpected EOF")]
    [InlineData(1, "", "unexpected end of JSON input")]
    public void The_third_answer_can_recover_after_a_transient_error_and_a_truncated_answer(int exit, string stdout, string stderr)
    {
        var (client, calls, delays, log) = ScriptedRead((1, "", "gh: HTTP 503"), (exit, stdout, stderr), (0, """{"total_count":1}""", ""));

        using var doc = client.Rest("repos/o/r/actions/workflows/ci.yml/runs");

        Assert.Equal(1, doc.RootElement.GetProperty("total_count").GetInt32());
        Assert.Equal(3, calls.Count);
        Assert.Equal([TimeSpan.FromSeconds(2)], delays);
        Assert.Contains("after 3 attempts", Assert.Single(log), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "", "")]
    [InlineData(1, "", "unexpected EOF")]
    public void A_truncated_third_answer_does_not_extend_the_overall_attempt_cap(int exit, string stdout, string stderr)
    {
        var (client, calls, delays, log) = ScriptedRead(
            (1, "", "gh: HTTP 503"), (1, "", "gh: HTTP 503"), (exit, stdout, stderr), (0, "{}", ""));

        var error = Assert.Throws<InvalidOperationException>(() => client.Rest("repos/o/r/actions/workflows/ci.yml/runs"));

        Assert.Contains("after 3 attempts", error.Message, StringComparison.Ordinal);
        Assert.Equal(3, calls.Count);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)], delays);
        Assert.Empty(log);
    }

    [Theory]
    [InlineData("gh: HTTP 401")]
    [InlineData("gh: HTTP 403: secondary rate limit")]
    [InlineData("gh: HTTP 404: unexpected EOF")]
    [InlineData("gh: HTTP 422")]
    [InlineData("gh: HTTP 400")]
    [InlineData("gh: HTTP 505: timeout")]
    [InlineData("x509: certificate signed by unknown authority")]
    [InlineData("unknown error")]
    public void Permanent_or_unrecognized_errors_are_not_retried(string message)
    {
        var (client, calls, delays, log) = ScriptedRead((1, "", message));

        Assert.Throws<InvalidOperationException>(() => client.Rest("repos/o/r/actions/runs/7/jobs"));

        Assert.Single(calls);
        Assert.Empty(delays);
        Assert.Empty(log);
    }

    [Fact]
    public void A_status_post_with_a_502_is_never_retried()
    {
        var (client, calls, delays, _) = ScriptedRead((1, "", "gh: HTTP 502"));

        Assert.Throws<InvalidOperationException>(() => client.PostStatus("o/r", Head, "success", "merge-rule", "ok", null));

        Assert.Single(calls);
        Assert.Empty(delays);
    }

    [Theory]
    [InlineData("7", 7)]
    [InlineData("120", 30)]
    [InlineData("0", 0)]
    [InlineData("invalid", 2)]
    [InlineData("future", 30)]
    [InlineData("past", 0)]
    public void Rate_limit_retry_after_is_honored_and_capped_through_the_delay_seam(string header, int seconds)
    {
        header = header switch
        {
            "future" => DateTimeOffset.UtcNow.AddMinutes(2).ToString("r"),
            "past" => DateTimeOffset.UtcNow.AddMinutes(-2).ToString("r"),
            _ => header,
        };
        var (client, calls, delays, _) = ScriptedRead((1, "", $"gh: HTTP 429\nRetry-After: {header}"), (0, "{}", ""));

        using var doc = client.Rest("repos/o/r/actions/workflows/ci.yml/runs");

        Assert.Equal(2, calls.Count);
        Assert.Equal([TimeSpan.FromSeconds(seconds)], delays);
    }

    [Fact]
    public void A_truncated_rate_limit_response_still_honors_retry_after()
    {
        var (client, _, delays, _) = ScriptedRead((1, "", "gh: HTTP 429: unexpected EOF\nRetry-After: 9"), (0, "{}", ""));

        using var doc = client.Rest("repos/o/r/actions/workflows/ci.yml/runs");

        Assert.Equal([TimeSpan.FromSeconds(9)], delays);
    }

    const string ConfigYaml = """
        base: main
        status_poster: github-actions
        copilot_reviewer: copilot-pull-request-reviewer
        hold_labels: [hold, do-not-merge]
        independent_review:
          context: independent-review
          posters: [danswett]
        security_marks:
          title_prefix: Security
          labels: [security]
        codeql:
          workflow: CodeQL
          check: CodeQL
        ignore_workflows: [Merge rule]
        ignore_workflow_paths: [.github/workflows/auto-arm.yml]
        main_green:
          workflow: ci.yml
          jobs: [quality-gate]
          exempt_labels: [fixes-main]
          exempt_paths: [tests/AgentBridge.*.Tests/**, pwa/test/**]
        copilot_waiver:
          labels: [copilot-waived]
          second_review: independent-review-2
          one_review_paths: [docs/status.md]
        codex_waiver:
          switch: CODEX_WAIVER
          description: "owner-waiver (Nov 22 15:25)"
        sensitive_paths:
          - .github/**
          - src/AgentBridge.Transport/**
          - src/**pair**
        """;

    static readonly MergeRuleConfig Config = MergeRuleConfig.Parse(ConfigYaml);

    const string SizeYaml = """

        size_cap:
          sensitive: { soft: 400, hard: 460 }
          non_sensitive: { soft: 800, hard: 920 }
          exceptions: []
        """;

    [Theory]
    [InlineData(true, 399, "success", 0)]
    [InlineData(true, 400, "success", 0)]
    [InlineData(true, 401, "success", 1)]
    [InlineData(true, 460, "success", 60)]
    [InlineData(true, 461, "failure", 0)]
    [InlineData(false, 799, "success", 0)]
    [InlineData(false, 800, "success", 0)]
    [InlineData(false, 801, "success", 1)]
    [InlineData(false, 920, "success", 120)]
    [InlineData(false, 921, "failure", 0)]
    public void Size_bands_gate_both_classes_and_report_exact_numbers(bool sensitive, long whole, string state, int overage)
    {
        var config = MergeRuleConfig.Parse(ConfigYaml + SizeYaml);
        var pr = Pr(files: [sensitive ? ".github/test" : "docs/test"], statuses: [First(), Second()]) with { Whole = whole };
        var verdict = MergeRule.Evaluate(config, MainGreen, pr)!;
        var numbers = $"size WHOLE={whole} class={(sensitive ? "sensitive" : "non-sensitive")} soft={(sensitive ? 400 : 800)} hard={(sensitive ? 460 : 920)} head={Head}";
        Assert.Equal(state, verdict.State);
        if (state == "failure")
        {
            Assert.Equal(numbers, Assert.Single(verdict.Reasons));
            Assert.Equal("S" + numbers[1..], verdict.Description);
        }
        if (overage > 0)
        {
            Assert.StartsWith(numbers, verdict.Description, StringComparison.Ordinal);
            Assert.Contains($"over soft by {overage}", verdict.Description, StringComparison.Ordinal);
            Assert.Contains($"{numbers}: over soft by {overage}", verdict.Reasons);
        }
        else if (state == "success")
            Assert.Empty(verdict.Reasons);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_band_decision_needs_only_config_changes(bool sensitive)
    {
        var config = MergeRuleConfig.Parse(ConfigYaml + SizeYaml);
        var band = sensitive ? config.SizeCap!.Sensitive : config.SizeCap!.NonSensitive;
        (band.Soft, band.Hard) = (10, 15);
        var pr = Pr(files: [sensitive ? ".github/test" : "docs/test"], statuses: [First(), Second()]);
        Assert.Equal("success", MergeRule.Evaluate(config, MainGreen, pr with { Whole = 15 })!.State);
        Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen, pr with { Whole = 16 })!.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_committed_rules_enforce_size_not_only_the_test_config(bool sensitive)
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        var cap = Assert.IsType<SizeCapConfig>(config.SizeCap);
        var band = sensitive ? cap.Sensitive : cap.NonSensitive;
        var pr = Pr(files: [sensitive ? "quality/test" : "docs/test"], statuses: [First(), Second()]);
        Assert.Equal("success", MergeRule.Evaluate(config, MainGreen, pr with { Whole = band.Soft })!.State);
        Assert.Contains(MergeRule.Evaluate(config, MainGreen, pr with { Whole = band.Hard + 1 })!.Reasons,
            r => r.Contains($"soft={band.Soft} hard={band.Hard} head={Head}", StringComparison.Ordinal));
        Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen, pr with { Whole = band.Hard + 1 })!.State);
    }

    [Fact]
    public void Size_failure_keeps_main_draft_and_hold_visible_alongside_exact_numbers()
    {
        var config = MergeRuleConfig.Parse(ConfigYaml + SizeYaml);
        var verdict = MergeRule.Evaluate(config, new("failure", "main is red"), Pr(
            files: [".github/test"], statuses: [First(), Second()], draft: true, labels: ["hold"]) with { Whole = 461 })!;
        Assert.Equal("failure", verdict.State);
        Assert.Equal($"main failure; draft; held; Size WHOLE=461 class=sensitive soft=400 hard=460 head={Head}", verdict.Description);
        Assert.Equal("main is red", verdict.Reasons[0]);
        Assert.Contains("draft: mark it ready for review", verdict.Reasons);
        Assert.Contains("held by the label 'hold'", verdict.Reasons);
    }

    const string GuardYaml = """

        outcome_guard:
          paths: [src/AgentBridge.Host/DeliveryDispatchPump.cs, src/AgentBridge.Host.Delivery/AgentReplies/**]
          tests: [tests/AgentBridge.Host.Tests/TypedDelivery/**]
          statement: no outcome change
        """;

    [Theory]
    [InlineData("src/AgentBridge.Host/DeliveryDispatchPump.cs", "", true, "failure")]
    [InlineData("src/agentbridge.host.delivery/AgentReplies/Inbox.cs", "", true, "failure")]
    [InlineData("src/AgentBridge.Host/DeliveryDispatchPump.cs", "tests/AgentBridge.Host.Tests/TypedDelivery/New.cs", true, "success")]
    [InlineData("src/AgentBridge.Host/DeliveryDispatchPump.cs", "", false, "success")]
    [InlineData("docs/test", "", true, "success")]
    public void Outcome_guard_needs_a_typed_delivery_test_or_the_statement(string file, string test, bool silent, string state)
    {
        var config = MergeRuleConfig.Parse(ConfigYaml + GuardYaml);
        var pr = Pr(files: test.Length == 0 ? [file] : [file, test], statuses: [First()]) with { Body = silent ? "Moves a lane." : "Refactor only.\nNo Outcome Change." };
        var verdict = MergeRule.Evaluate(config, MainGreen, pr)!;
        Assert.Equal(state, verdict.State);
        if (state == "failure")
            Assert.Equal($"it touches {file} with no typed-delivery test change: change one or state 'no outcome change' in the description", Assert.Single(verdict.Reasons));
    }

    [Fact]
    public void Outcome_guard_fails_closed_on_an_incomplete_file_list_and_skips_the_light_read()
    {
        var config = MergeRuleConfig.Parse(ConfigYaml + GuardYaml);
        var cut = Pr(files: ["docs/test", "tests/AgentBridge.Host.Tests/TypedDelivery/New.cs"], filesComplete: false, statuses: [First(), Second()]);
        Assert.Contains(MergeRule.Evaluate(config, MainGreen, cut)!.Reasons, r => r.StartsWith("its file list is incomplete with no typed-delivery test", StringComparison.Ordinal));
        Assert.Equal("success", MergeRule.Evaluate(config, MainGreen, cut with { Body = "no outcome change" })!.State);
        var light = Pr(files: ["src/AgentBridge.Host/DeliveryDispatchPump.cs"]) with { FullyRead = false };
        Assert.DoesNotContain(MergeRule.Evaluate(config, MainGreen, light)!.Reasons, r => r.Contains("typed-delivery", StringComparison.Ordinal));
        Assert.Throws<FormatException>(() => MergeRuleConfig.Parse(ConfigYaml + GuardYaml.Replace("statement: no outcome change", "statement: ''", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_committed_rules_guard_every_delivery_file_and_make_it_sensitive()
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        Assert.NotNull(config.OutcomeGuard);
        string[] delivery = ["src/AgentBridge.Host/DeliveryLaneScheduler.Lanes.cs", "src/AgentBridge.Host/DeliveryDispatchPump.cs",
            "src/AgentBridge.Host/Lite/LaneScreens.cs", "src/AgentBridge.Host/Lite/LiteDeliver.cs", "src/AgentBridge.Host.Delivery/ReplyService.cs",
            "src/AgentBridge.Host.Delivery/SubmitGuard.cs", "src/AgentBridge.Host.Delivery/AgentReplies/AgentReplyStore.cs"];
        foreach (var file in delivery)
        {
            var pr = Pr(files: [file], statuses: [First(), Second()]);
            Assert.Contains(MergeRule.Evaluate(config, MainGreen, pr)!.Reasons, r => r.StartsWith($"it touches {file} with no typed-delivery test", StringComparison.Ordinal));
            Assert.Equal(file, Assert.Single(MergeRule.Evaluate(config, MainGreen, pr with { Body = "no outcome change" })!.SensitiveFiles));
        }
    }

    [Theory]
    [InlineData(401, "IN_PROGRESS", null, "pending", false)]
    [InlineData(401, "IN_PROGRESS", null, "pending", true)]
    [InlineData(401, "COMPLETED", "FAILURE", "failure", false)]
    [InlineData(401, "COMPLETED", "FAILURE", "failure", true)]
    [InlineData(461, "COMPLETED", "FAILURE", "failure", false)]
    [InlineData(461, "COMPLETED", "FAILURE", "failure", true)]
    public void Mixed_size_and_CodeQL_gates_report_every_reason_in_order_without_changing_the_status(
        int whole, string status, string? conclusion, string state, bool summary)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head, extraSuites:
            [Suite("github-actions", Workflow(9, "CodeQL"), status, conclusion)]),
            files: JsonSerializer.Serialize(new { files = new[] { new { filename = "docs/old.md", additions = whole, deletions = 0 } } }));
        var config = WriteConfig();
        var summaryPath = config + ".md";
        File.AppendAllText(config, SizeYaml);
        try
        {
            var output = new StringWriter();
            Assert.Equal(0, MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post", "--summary", summaryPath], output, github, OnMain));
            var codeql = status == "IN_PROGRESS" ? "CodeQL is running on abcdef0" : "CodeQL ended failure on abcdef0";
            var numbers = $"size WHOLE={whole} class=sensitive soft=400 hard=460 head={Head}";
            var description = whole > 460 ? "S" + numbers[1..] : codeql;
            Assert.Equal($"{Head} {state} merge-rule {description} ", Assert.Single(github.Posted));
            var report = summary ? File.ReadAllText(summaryPath) : output.ToString();
            var reasons = whole > 460 ? new[] { numbers, codeql } : [codeql, $"{numbers}: over soft by 1"];
            var details = string.Join(summary ? "<br>" : Environment.NewLine, reasons.Select(r => summary ? r : $"    reason: {r}"));
            Assert.Contains(summary ? $"| {details} |" : details, report, StringComparison.Ordinal);
            Assert.Equal(1, github.RestPaths.Count(p => p == $"repos/danswett/agent-bridge/compare/main...{Head}"));
        }
        finally { File.Delete(config); File.Delete(summaryPath); }
    }

    [Fact]
    public void Detailed_reasons_keep_long_check_names_and_escape_each_output_format()
    {
        var name = $"gate|{new string('x', 160)}\nend\u001b[31m";
        var github = new FakeGitHub(GraphQLPullRequest(Head, extraStatuses:
            [new { context = name, state = "FAILURE", description = "failed", createdAt = "2026-11-03T20:01:00Z", creator = new { login = "checks" } }]));
        var config = WriteConfig();
        var summary = config + ".md";
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post", "--summary", summary], output, github, OnMain);
            var reason = $"check {name} ended failure on abcdef0";
            Assert.Contains($"    reason: check gate|{new string('x', 160)}\\u000aend\\u001b[31m ended failure on abcdef0", output.ToString(), StringComparison.Ordinal);
            Assert.Contains($"check gate\\|{new string('x', 160)}\\u000aend\\u001b[31m ended failure on abcdef0", File.ReadAllText(summary), StringComparison.Ordinal);
            Assert.DoesNotContain(reason, output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(reason, File.ReadAllText(summary), StringComparison.Ordinal);
        }
        finally { File.Delete(config); File.Delete(summary); }
    }

    [Theory]
    [InlineData(42, true, "success")]
    [InlineData(42, false, "failure")]
    [InlineData(43, true, "failure")]
    public void Size_exceptions_lift_only_the_named_PR_and_exact_head(int number, bool sameHead, string state)
    {
        var config = MergeRuleConfig.Parse((ConfigYaml + SizeYaml).Replace("exceptions: []",
            $"exceptions: [{{ pr: 42, head: {Head}, reason: Chief written ruling }}]", StringComparison.Ordinal));
        var pr = Pr(files: [".github/test"], statuses: [First(), Second()]) with
        { Number = number, HeadSha = sameHead ? Head : Older, Whole = 1000 };
        var verdict = MergeRule.Evaluate(config, MainGreen, pr)!;
        Assert.Equal(state, verdict.State);
        if (state == "success")
        {
            Assert.Contains(verdict.Reasons, r => r.Contains("written exception: Chief written ruling", StringComparison.Ordinal));
            Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen, pr with { FilesComplete = false })!.State);
            Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen, pr with { IsDraft = true })!.State);
        }
    }

    [Theory]
    [InlineData("soft: 400", "soft: 0")]
    [InlineData("hard: 460", "hard: 399")]
    [InlineData("non_sensitive: { soft: 800, hard: 920 }", "non_sensitive: null")]
    [InlineData("exceptions: []", "exceptions: [{ pr: 42, head: short, reason: ruling }]")]
    [InlineData("exceptions: []", "exceptions: [null]")]
    public void Invalid_size_bands_and_unbound_exceptions_refuse_config(string before, string after) =>
        Assert.Throws<FormatException>(() => MergeRuleConfig.Parse((ConfigYaml + SizeYaml).Replace(before, after, StringComparison.Ordinal)));

    [Theory]
    [InlineData(200, 201, false, false, "success", "over soft by 1")]
    [InlineData(200, 261, false, false, "failure", "WHOLE=461")]
    [InlineData(200, 201, true, false, "failure", "WHOLE=unknown")]
    [InlineData(200, 201, false, true, "failure", "WHOLE=unknown")]
    [InlineData(-1, 0, false, false, "failure", "WHOLE=unknown")]
    [InlineData(long.MaxValue, 1, false, false, "failure", "WHOLE=unknown")]
    public void Size_uses_the_merge_base_delta_once_including_rename_sensitivity_and_fails_closed(
        long additions, long deletions, bool missingCount, bool truncated, string state, string detail)
    {
        var file = new Dictionary<string, object> { ["filename"] = "docs/moved", ["previous_filename"] = "docs/old.md",
            ["additions"] = additions, ["deletions"] = deletions };
        if (missingCount) file.Remove("deletions");
        var files = truncated ? Enumerable.Repeat(file, 300) : [file];
        // Commit/main-merge totals are deliberately huge; only the exact-head compare's own files count.
        var github = new FakeGitHub(GraphQLPullRequest(Head), files: JsonSerializer.Serialize(new
        { additions = 99999, deletions = 99999, files })) { RespectLightQueries = true };
        var config = WriteConfig();
        File.AppendAllText(config, SizeYaml);
        try
        {
            RecordMain(github, config);
            var output = new StringWriter();
            MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post"], output, github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Contains(detail, output.ToString(), StringComparison.Ordinal);
            Assert.Equal(1, github.RestPaths.Count(p => p == $"repos/danswett/agent-bridge/compare/main...{Head}"));
        }
        finally { File.Delete(config); }
    }

    static readonly MainFact MainGreen = new("success", "main's CI 2222222 passed");

    // Barrier slice 3: merge-rule posts success only on a main generation recorded by a checkpoint. A sweep of no pull
    // requests over the same main records it; a scoped test that expects success starts from that record.
    static List<(string Sha, string State, string Generation)> RecordMain(FakeGitHub github, string config, string? mainRuns = null)
    {
        var seed = new FakeGitHub(GraphQLPullRequest(Head), listed: [], mainRuns: mainRuns);
        MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--config", config], new StringWriter(), seed, OnMain);
        Assert.NotEmpty(seed.Checkpoints);
        github.Checkpoints.AddRange(seed.Checkpoints);
        return seed.Checkpoints;
    }

    // Bodies as Copilot posted them on this repository's pull requests.
    const string GenuineReview = """
        <!-- ccr-overview-v2 -->

        ### 🟢 Approval recommended

        No active review issues require changes.

        **No open issues** 🎉

        <sub>Review effort: Balanced</sub>
        """;

    // #406's review 5774609210 on 73e3cca0 and #358's 5774844846 on 473c1db9: a COMMENTED review
    // by the bot on the exact head, which the rule once counted as Copilot's review.
    const string BillingError = "Copilot encountered an error: Your billing is not configured or you have Copilot licenses from multiple standalone organizations or enterprises. To use premium requests, select a billing entity via the GitHub site, under [Settings > Copilot > Features](/settings/copilot/features).";

    static readonly ReviewFact Copilot = new("copilot-pull-request-reviewer", IsBot: true, "COMMENTED", Head, GenuineReview);
    static readonly RunFact Green = new("COMPLETED", "SUCCESS");
    const string MainCommit = "1111111123456789abcdef0123456789abcdef01";

    // The command's checkout as on a freshly fetched origin/main: its evaluator and rules are main's.
    static readonly Func<string, MergeRuleCommand.CheckoutFacts> OnMain = _ => new(MainCommit, MainCommit, Dirty: false);

    static PullRequestFacts Pr(
        string[]? files = null,
        ReviewFact[]? reviews = null,
        StatusFact[]? statuses = null,
        string[]? labels = null,
        bool draft = false,
        bool filesComplete = true,
        RunFact? codeqlRun = null,
        RunFact? codeqlCheck = null,
        bool noCodeqlRun = false) =>
        new(42, "OPEN", draft, "main", Head, labels ?? [], files ?? ["docs/status.md"], filesComplete,
            reviews ?? [Copilot], statuses ?? [], noCodeqlRun ? null : codeqlRun ?? Green, codeqlCheck) { Whole = 1 };

    static StatusFact Receipt(string state, string creator = "danswett", int minute = 0) =>
        new("independent-review", state, $"sec-42 {state}", creator, new DateTimeOffset(2026, 11, 3, 12, minute, 0, TimeSpan.Zero));

    // Receipts as Engineering words them, naming the agent and its model.
    static StatusFact First(string model = "claude-opus-5.5", string state = "success") =>
        new("independent-review", state, $"CLEAN ENTIRE: security-review, {model} (Engineering)", "danswett", new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero));

    static StatusFact Second(string model = "gpt-6.1-sol", string state = "success", string creator = "danswett") =>
        new("independent-review-2", state, $"sr-42b {(state == "success" ? "CLEAN" : "HIGH")}: security-review, {model}", creator, new DateTimeOffset(2026, 11, 3, 12, 1, 0, TimeSpan.Zero));

    [Fact]
    public void A_reviewed_change_with_green_CodeQL_and_nothing_sensitive_passes()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(statuses: [First()]))!;

        Assert.Equal("success", verdict.State);
        Assert.Equal("Copilot reviewed abcdef0; every check passed; independent review on file", verdict.Description);
    }

    [Fact]
    public void A_completed_Copilot_review_alone_never_replaces_the_receipt()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr())!;

        Assert.Equal(("pending", "Waiting for an independent review of abcdef0"), (verdict.State, verdict.Description));
    }

    [Fact]
    public void A_completed_Copilot_review_never_counts_as_the_other_family_on_a_sensitive_change()
    {
        string[] files = [".github/workflows/ci.yml"];

        var copilotOnly = MergeRule.Evaluate(Config, MainGreen, Pr(files))!;
        var withReceipt = MergeRule.Evaluate(Config, MainGreen, Pr(files, statuses: [First()]))!;
        var twoFamilies = MergeRule.Evaluate(Config, MainGreen, Pr(files, statuses: [First(), Second()]))!;

        Assert.Equal("failure", copilotOnly.State);
        Assert.Equal("failure", withReceipt.State);
        Assert.Equal(["It touches .github/workflows/ci.yml, so it needs a second review's receipt (independent-review-2) on abcdef0, from another model family"], withReceipt.Reasons);
        Assert.Equal(("success", "Copilot reviewed abcdef0; every check passed; independent review on file"), (twoFamilies.State, twoFamilies.Description));
    }

    [Fact]
    public void A_Copilot_review_of_an_earlier_commit_or_by_a_user_with_the_bots_name_leaves_it_waiting()
    {
        var earlier = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [Copilot with { CommitOid = Older }]))!;
        var impostor = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [Copilot with { IsBot = false }]))!;

        Assert.Equal(("pending", "Waiting for an independent review of abcdef0"), (earlier.State, earlier.Description));
        Assert.Equal("pending", impostor.State);
    }

    [Fact]
    public void Copilots_billing_error_on_the_exact_head_neither_passes_nor_blocks_it_and_the_receipt_is_awaited()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [Copilot with { Body = BillingError }]))!;

        Assert.Equal(("pending", "Waiting for an independent review of abcdef0"), (verdict.State, verdict.Description));
    }

    [Theory]
    [InlineData("Copilot encountered an error and was unable to review this pull request. You can try again by re-requesting a review.", "it reported an error")]
    [InlineData("Copilot wasn't able to review any files in this pull request. Copilot's per-file or total diff limits were exceeded.", "it couldn't review the change")]
    [InlineData("Copilot wasn't able to review this pull request because it exceeds the maximum number of lines (20,000).", "it couldn't review the change")]
    [InlineData("> [!WARNING]\n> Copilot encountered an error partway.\n\n<!-- ccr-overview-v2 -->\n\n### 🟢 Approval recommended", "it reported an error")]
    [InlineData("<!-- ccr-overview-v2 -->\n\n", "its overview is empty")]
    [InlineData("## Pull request overview\n\nLooks good.", "its outcome isn't recognized")]
    [InlineData("", "its outcome isn't recognized")]
    [InlineData(null, "its outcome isn't recognized")]
    public void An_error_unavailable_incomplete_or_unrecognized_Copilot_outcome_on_the_head_is_not_a_review(string? body, string why)
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [Copilot with { Body = body }]))!;

        Assert.Equal(why, MergeRule.CopilotReviewFailure(body));
        Assert.Equal("pending", verdict.State);
    }

    [Fact]
    public void A_completed_review_counts_even_beside_a_failed_retry_on_the_same_head()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [Copilot with { Body = BillingError }, Copilot], statuses: [First()]))!;

        Assert.Equal(("success", "Copilot reviewed abcdef0; every check passed; independent review on file"), (verdict.State, verdict.Description));
    }

    // As Copilot posted them on #632 (5767545859) and #558 (5767406640): an overview and findings
    // below, but the review says itself that it didn't run in full.
    [Theory]
    [InlineData("> [!WARNING]\n> Copilot couldn't run its full agentic review because it didn't start before the timeout. Make sure your repository has a runner available, or add a `copilot-code-review.yml` file specifying one with the `runs-on` attribute. See the [docs](https://gh.io/AA11tgch) for more details.\n\n")]
    [InlineData("> [!NOTE]\n> Copilot was unable to run its full agentic suite in this review.\n\n")]
    public void A_review_that_says_it_didnt_run_in_full_is_not_a_review_even_with_an_overview_and_findings(string notice)
    {
        const string overview = "<!-- ccr-overview-v2 -->\n\n## Copilot review overview\n\n<details open>\n<summary><strong>2 open issues</strong></summary>\n\n- [Encode the default iOS app icon without an alpha channel](https://github.com/danswett/agent-bridge/pull/558#discussion_r4463254963)\n</details>";

        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [Copilot with { Body = notice + overview }]))!;

        Assert.Equal("pending", verdict.State);
    }

    [Fact]
    public void A_completed_review_of_an_earlier_commit_doesnt_stand_in_for_an_error_on_the_head()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [Copilot with { CommitOid = Older }, Copilot with { Body = BillingError }]))!;

        Assert.Equal("pending", verdict.State);
    }

    [Fact]
    public void An_error_review_still_needs_the_independent_review_of_a_sensitive_change()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr([".github/workflows/ci.yml"], reviews: [Copilot with { Body = BillingError }]))!;

        Assert.Equal(["needs an independent review of abcdef0: it touches .github/workflows/ci.yml"], verdict.Reasons);
    }

    // What every Copilot review ended with from 2026-11-05 18:02 PT (#955).
    const string QuotaError = "Copilot was unable to review this pull request because the user who requested the review has insufficient remaining quota.";

    [Fact]
    public void A_quota_failed_or_absent_Copilot_review_needs_no_label_with_a_posters_success_receipt()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [Copilot with { Body = QuotaError }], statuses: [Receipt("success")]))!;
        var noReview = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [], statuses: [Receipt("success")]))!;
        var labelled = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [], labels: ["copilot-waived"], statuses: [Receipt("success")]))!;

        Assert.Equal(("success", "Independent review on file; every check passed"), (verdict.State, verdict.Description));
        Assert.Equal((verdict.State, verdict.Description), (noReview.State, noReview.Description));
        Assert.Equal((verdict.State, verdict.Description), (labelled.State, labelled.Description));
    }

    [Fact]
    public void Without_a_receipt_the_label_waives_nothing_and_the_receipt_is_awaited()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [Copilot with { Body = QuotaError }], labels: ["copilot-waived"]))!;

        Assert.Equal(["waiting for an independent review of abcdef0"], verdict.Reasons);
        Assert.Equal("pending", verdict.State);
    }

    [Fact]
    public void A_receipt_from_someone_not_a_poster_doesnt_count()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [], statuses: [Receipt("success", creator: "github-actions")]))!;

        Assert.Equal(["waiting for an independent review of abcdef0"], verdict.Reasons);
    }

    [Fact]
    public void The_default_doesnt_lift_a_red_main_a_hold_a_draft_or_a_failed_receipt()
    {
        var red = new MainFact("failure", "main is red (CI c500000): waiting for main to be fixed");
        ReviewFact[] quota = [Copilot with { Body = QuotaError }];
        StatusFact[] clean = [Receipt("success")];

        var onRedMain = MergeRule.Evaluate(Config, red, Pr(reviews: quota, statuses: clean))!;
        var held = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: quota, labels: ["hold"], statuses: clean))!;
        var draft = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: quota, statuses: clean, draft: true))!;
        var failed = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: quota, statuses: [Receipt("success", minute: 0), Receipt("failure", minute: 5)]))!;

        Assert.Equal(["main is red (CI c500000): waiting for main to be fixed"], onRedMain.Reasons);
        Assert.Equal(["held by the label 'hold'"], held.Reasons);
        Assert.Equal(["draft: mark it ready for review"], draft.Reasons);
        Assert.All(new[] { onRedMain, held, draft, failed }, v => Assert.Equal("failure", v.State));
        Assert.Equal(["the independent review of abcdef0 failed: sec-42 failure"], failed.Reasons);
    }

    const string RedMain = "main is red (CI c500000): waiting for main to be fixed";

    [Fact]
    public void The_fixes_main_label_lifts_a_red_main_for_a_tests_only_change_and_logs_the_use()
    {
        var red = new MainFact("failure", RedMain);
        var verdict = MergeRule.Evaluate(Config, red, Pr(["tests/AgentBridge.Quality.Tests/MergeRuleTests.cs", "pwa/test/e2e/sign-in.spec.ts"],
            labels: ["fixes-main"], statuses: [First()]))!;

        Assert.Equal("success", verdict.State);
        Assert.Contains("fixes-main bypass used", verdict.Description);
    }

    [Fact]
    public void The_fixes_main_label_lifts_only_the_main_gate_even_when_the_fix_changes_source()
    {
        var red = new MainFact("failure", RedMain);
        var verdict = MergeRule.Evaluate(Config, red, Pr(["tests/AgentBridge.Quality.Tests/MergeRuleTests.cs", "src/AgentBridge.App/Program.cs"],
            labels: ["fixes-main"], statuses: [First()]))!;

        Assert.Equal("success", verdict.State);
        Assert.Contains("fixes-main bypass used", verdict.Description);
    }

    [Fact]
    public void The_fixes_main_label_does_not_waive_the_incomplete_file_list_gate()
    {
        var red = new MainFact("failure", RedMain);
        var verdict = MergeRule.Evaluate(Config, red, Pr(["tests/AgentBridge.Quality.Tests/MergeRuleTests.cs"],
            reviews: [], labels: ["fixes-main"], statuses: [First()], filesComplete: false))!;

        Assert.Equal("failure", verdict.State);
        Assert.DoesNotContain(RedMain, verdict.Reasons);
        Assert.Contains("second review's receipt", verdict.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void A_tests_only_change_without_the_fixes_main_label_waits_on_a_red_main()
    {
        var red = new MainFact("failure", RedMain);
        var verdict = MergeRule.Evaluate(Config, red, Pr(["tests/AgentBridge.Quality.Tests/MergeRuleTests.cs"], statuses: [First()]))!;

        Assert.Equal("failure", verdict.State);
        Assert.Equal([RedMain], verdict.Reasons);
    }

    [Theory]
    [InlineData("first receipt")]
    [InlineData("second receipt")]
    [InlineData("unresolved threads")]
    [InlineData("size")]
    [InlineData("own CI")]
    [InlineData("hold")]
    public void The_fixes_main_label_never_waives_the_fix_s_other_gates(string gate)
    {
        var config = MergeRuleConfig.Parse(ConfigYaml + SizeYaml);
        var pr = Pr(["src/AgentBridge.Transport/Relay.cs"], reviews: [], labels: ["fixes-main"],
            statuses: [First(), Second()]);
        pr = gate switch
        {
            "first receipt" => pr with { Statuses = [Second()] },
            "second receipt" => pr with { Statuses = [First()] },
            "unresolved threads" => pr with { Checks = [new("unresolved-threads", "failure", "unresolved review thread")] },
            "size" => pr with { Whole = 461 },
            "own CI" => pr with { CodeQlRun = new("COMPLETED", "FAILURE") },
            _ => pr with { Labels = ["fixes-main", "hold"] },
        };

        var verdict = MergeRule.Evaluate(config, new("failure", RedMain), pr)!;

        Assert.Equal("failure", verdict.State);
        Assert.DoesNotContain(RedMain, verdict.Reasons);
        Assert.NotEmpty(verdict.Reasons);
    }

    [Theory]
    [InlineData("--pr")]
    [InlineData("--sha")]
    [InlineData("--all")]
    public void Re_evaluation_reads_the_live_fixes_main_label_after_a_rerun_or_a_new_head(string mode)
    {
        var initial = GraphQLPullRequest(Head);
        var current = new Dictionary<int, string> { [42] = initial };
        var github = new FakeGitHub(initial, byNumber: current,
            files: """{"files":[{"filename":"src/AgentBridge.App/Program.cs","additions":1,"deletions":1}]}""",
            mainRuns: MainRuns((5, "completed", "failure", 1)));
        var config = WriteConfig();
        try
        {
            void Evaluate(string head, bool labelled, string state)
            {
                current[42] = GraphQLPullRequest(head, labels: labelled ? ["fixes-main"] : []);
                github.CurrentListed = [current[42]];
                github.Posted.Clear();
                MergeRuleCommand.Run([mode, .. mode == "--all" ? Array.Empty<string>() : [mode == "--pr" ? "42" : head],
                    "--config", config, "--post"], new StringWriter(), github, OnMain);
                Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            }
            Evaluate(Head, false, "failure");
            Evaluate(Head, true, "success");
            Evaluate(Older, true, "success");
            Evaluate(Older, false, "failure");
        }
        finally { File.Delete(config); }
    }

    // Owner decision (#2454): while Codex is down, a second receipt whose description is EXACTLY the token stands in for the
    // second model family, next to a clean first receipt that names a family, and only with the CODEX_WAIVER switch on.
    const string OwnerWaiver = "owner-waiver (Nov 22 15:25)";
    static readonly string[] WorkflowFiles = [".github/workflows/ci.yml"];
    static readonly ReviewFact[] Quota = [Copilot with { Body = QuotaError }];

    static StatusFact Token(string description = OwnerWaiver, string state = "success", string creator = "danswett") =>
        new("independent-review-2", state, description, creator, new DateTimeOffset(2026, 11, 3, 12, 1, 0, TimeSpan.Zero));

    static MergeVerdict Judge(StatusFact[] statuses, bool switchOn = true) =>
        MergeRule.Evaluate(Config, MainGreen, Pr(WorkflowFiles, reviews: Quota, statuses: statuses) with { CodexWaiverOn = switchOn })!;

    [Fact]
    public void The_owner_waiver_stands_in_for_the_second_family_next_to_a_clean_first_receipt_when_the_switch_is_on()
    {
        var verdict = Judge([First("claude-sonnet-5.5"), Token()]);

        Assert.Equal("success", verdict.State);
        Assert.Contains(OwnerWaiver, verdict.Description);
        Assert.Contains("every check passed", verdict.Description);
    }

    [Fact]
    public void With_the_switch_off_the_waiver_changes_nothing_and_a_real_second_family_still_passes()
    {
        var off = Judge([First("claude-sonnet-5.5"), Token()], switchOn: false);
        Assert.Equal("failure", off.State);
        Assert.DoesNotContain(OwnerWaiver, off.Description);

        foreach (var on in new[] { true, false })
        {
            var real = Judge([First(), Second()], switchOn: on);
            Assert.Equal(("success", "Two model families' reviews on file; every check passed"), (real.State, real.Description));
        }
    }

    [Theory]
    [InlineData("owner-waiver (Nov 22 15:25) and more")]
    [InlineData("see owner-waiver (Nov 22 15:25)")]
    [InlineData("Owner-waiver (Nov 22 15:25)")]
    [InlineData("owner-waiver (Nov 22 15:25) ")]
    [InlineData("owner-waiver (nov 22 15:25)")]
    [InlineData("owner-waiver")]
    [InlineData("")]
    public void Only_the_whole_description_matching_exactly_counts_never_one_that_contains_it(string description)
    {
        Assert.Equal("failure", Judge([First("claude-sonnet-5.5"), Token(description)]).State);
    }

    [Fact]
    public void The_waiver_never_stands_in_for_the_first_receipt_and_needs_a_clean_first_that_names_a_family()
    {
        // No first receipt at all.
        Assert.Equal("failure", Judge([Token()]).State);
        // The token as the FIRST receipt's description.
        Assert.Equal("failure", Judge([new StatusFact("independent-review", "success", OwnerWaiver, "danswett", new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero)), Token()]).State);
        // A first receipt that is not a success.
        Assert.Equal("failure", Judge([First("claude-sonnet-5.5", state: "failure"), Token()]).State);
        Assert.Equal("failure", Judge([First("claude-sonnet-5.5", state: "pending"), Token()]).State);
        // A first receipt that names no model family.
        Assert.Equal("failure", Judge([new StatusFact("independent-review", "success", "CLEAN ENTIRE: security-review (Engineering)", "danswett", new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero)), Token()]).State);
    }

    [Fact]
    public void A_waiver_from_a_poster_who_may_not_review_or_in_a_failed_state_does_not_count()
    {
        Assert.Equal("failure", Judge([First("claude-sonnet-5.5"), Token(creator: "someone-else")]).State);
        Assert.Equal("failure", Judge([First("claude-sonnet-5.5"), Token(state: "failure")]).State);
        Assert.Equal("failure", Judge([First("claude-sonnet-5.5"), Token(state: "pending")]).State);
    }

    [Fact]
    public void The_codex_waiver_block_needs_its_switch_and_a_description_or_the_config_refuses_to_load()
    {
        var yaml = ConfigYaml;
        Assert.NotNull(MergeRuleConfig.Parse(yaml).CodexWaiver);
        Assert.Throws<FormatException>(() => MergeRuleConfig.Parse(yaml.Replace("switch: CODEX_WAIVER", "switch: ARM64_WAIVER")));
        Assert.Throws<FormatException>(() => MergeRuleConfig.Parse(yaml.Replace("description: \"owner-waiver (Nov 22 15:25)\"", "description: \"\"")));
    }

    [Fact]
    public void A_sensitive_change_without_Copilot_needs_a_second_receipt_from_another_model_family()
    {
        string[] files = [".github/workflows/ci.yml"];
        ReviewFact[] quota = [Copilot with { Body = QuotaError }];

        var oneFamily = MergeRule.Evaluate(Config, MainGreen, Pr(files, reviews: quota, statuses: [First()]))!;
        var twoFamilies = MergeRule.Evaluate(Config, MainGreen, Pr(files, reviews: quota, statuses: [First(), Second()]))!;

        Assert.Equal("failure", oneFamily.State);
        Assert.Equal(["It touches .github/workflows/ci.yml, so it needs a second review's receipt (independent-review-2) on abcdef0, from another model family"], oneFamily.Reasons);
        Assert.Equal(("success", "Two model families' reviews on file; every check passed"), (twoFamilies.State, twoFamilies.Description));
    }

    [Fact]
    public void Two_receipts_from_one_model_family_or_naming_no_model_dont_satisfy_a_sensitive_change()
    {
        string[] files = ["src/AgentBridge.Host/Pairing/Codes.cs"];
        ReviewFact[] quota = [Copilot with { Body = QuotaError }];
        const string why = "the two receipts on abcdef0 must each name a model, from different families";

        var sameFamily = MergeRule.Evaluate(Config, MainGreen, Pr(files, reviews: quota, statuses: [First(), Second("claude-sonnet-5.5")]))!;
        var unnamed = MergeRule.Evaluate(Config, MainGreen, Pr(files, reviews: quota, statuses: [Receipt("success"), Second()]))!;

        Assert.Equal([why], sameFamily.Reasons);
        Assert.Equal([why], unnamed.Reasons);
    }

    [Fact]
    public void A_second_receipt_from_someone_not_a_poster_doesnt_count()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr([".github/workflows/ci.yml"], reviews: [], statuses: [First(), Second(creator: "github-actions")]))!;

        Assert.Equal("failure", verdict.State);
        Assert.Contains("needs a second review's receipt (independent-review-2)", verdict.Reasons[0]);
    }

    [Fact]
    public void A_security_marked_change_needs_the_second_family_even_when_it_touches_nothing_sensitive()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [], statuses: [First()]) with { Title = "Security: bind approvals to what was shown" })!;

        Assert.Equal(["It's marked as a security change, so it needs a second review's receipt (independent-review-2) on abcdef0, from another model family"], verdict.Reasons);
    }

    [Fact]
    public void A_failed_second_receipt_blocks_even_a_change_that_one_review_would_satisfy()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(reviews: [], statuses: [First(), Second(state: "failure")]))!;

        Assert.Equal("failure", verdict.State);
        Assert.Equal(["the second review of abcdef0 failed: sr-42b HIGH: security-review, gpt-6.1-sol"], verdict.Reasons);
    }

    [Fact]
    public void A_status_md_row_alone_is_waived_on_one_receipt_but_not_beside_another_sensitive_file()
    {
        var config = MergeRuleConfig.Parse("""
            base: main
            status_poster: github-actions
            copilot_reviewer: copilot-pull-request-reviewer
            independent_review:
              context: independent-review
              posters: [danswett]
            codeql:
              workflow: CodeQL
              check: CodeQL
            main_green:
              workflow: ci.yml
              jobs: [quality-gate]
            copilot_waiver:
              labels: [copilot-waived]
              second_review: independent-review-2
              one_review_paths: [docs/status.md]
            sensitive_paths:
              - docs/status.md
              - .github/**
            """);

        var rowAlone = MergeRule.Evaluate(config, MainGreen, Pr(["docs/status.md", "docs/design/ui.md"], reviews: [], statuses: [First()]))!;
        var withCi = MergeRule.Evaluate(config, MainGreen, Pr(["docs/status.md", ".github/workflows/ci.yml"], reviews: [], statuses: [First()]))!;

        Assert.Equal(("success", "Independent review on file; every check passed"), (rowAlone.State, rowAlone.Description));
        Assert.Equal("failure", withCi.State);
    }

    [Fact]
    public void A_config_with_no_second_review_context_refuses_to_load()
    {
        var error = Assert.Throws<FormatException>(() => MergeRuleConfig.Parse("""
            base: main
            status_poster: github-actions
            copilot_reviewer: copilot-pull-request-reviewer
            independent_review:
              context: independent-review
              posters: [danswett]
            codeql:
              workflow: CodeQL
              check: CodeQL
            main_green:
              workflow: ci.yml
              jobs: [quality-gate]
            copilot_waiver:
              labels: [copilot-waived]
            sensitive_paths: [.github/**]
            """));

        Assert.Contains("copilot_waiver.second_review", error.Message);
    }

    [Theory]
    [InlineData("CLEAN: code-review agent, claude-opus-5.5 (Engineering)", "sr-1b CLEAN: security-review, gpt-6.1-sol", true)]
    [InlineData("CLEAN: claude-opus-5.5", "CLEAN: Gemini-4-argon", true)]
    [InlineData("CLEAN: claude-opus-5.5", "CLEAN: claude-haiku-5.5", false)]
    [InlineData("CLEAN: claude-opus-5.5 and gpt-6.1-sol", "CLEAN: gpt-5.6-terra", false)]
    [InlineData("sec-42 CLEAN", "CLEAN: gpt-6.1-sol", false)]
    [InlineData("CLEAN: claude-opus-5.5", "CLEAN by Gptbot", false)]
    [InlineData(null, "CLEAN: gpt-6.1-sol", false)]
    public void Model_families_are_read_from_the_model_each_receipt_names(string? first, string second, bool different)
    {
        Assert.Equal(different, MergeRule.DifferentFamilies(first, second));
    }

    [Fact]
    public void Removing_the_waiver_label_doesnt_discard_a_failed_second_review()
    {
        // sr-962b: Copilot completed, the first receipt passed, the second family failed; taking the
        // label off used to read the second receipt as absent and pass.
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr([".github/workflows/ci.yml"], statuses: [First(), Second(state: "failure")]))!;

        Assert.Equal("failure", verdict.State);
        Assert.Equal(["the second review of abcdef0 failed: sr-42b HIGH: security-review, gpt-6.1-sol"], verdict.Reasons);
    }

    [Fact]
    public void The_copilot_waived_label_beside_a_completed_Copilot_review_changes_nothing()
    {
        var labelled = MergeRule.Evaluate(Config, MainGreen, Pr([".github/workflows/ci.yml"], labels: ["copilot-waived"], statuses: [First()]))!;
        var unlabelled = MergeRule.Evaluate(Config, MainGreen, Pr([".github/workflows/ci.yml"], statuses: [First()]))!;
        var both = MergeRule.Evaluate(Config, MainGreen, Pr([".github/workflows/ci.yml"], labels: ["copilot-waived"], statuses: [First(), Second()]))!;

        Assert.Equal("failure", labelled.State);
        Assert.Equal((labelled.State, labelled.Description), (unlabelled.State, unlabelled.Description));
        Assert.Equal(("success", "Copilot reviewed abcdef0; every check passed; independent review on file"), (both.State, both.Description));
    }

    [Theory]
    [InlineData("gemini-4-argon", "gpt-6.1-sol", "success")]
    [InlineData("claude-opus-5.5 and gpt-5.6-terra", "gpt-6.1-sol", "failure")]
    public void The_waiver_gate_passes_any_two_families_and_refuses_a_shared_one(string firstModel, string secondModel, string state)
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(["src/AgentBridge.Transport/Relay.cs"], reviews: [], statuses: [First(firstModel), Second(secondModel)]))!;

        Assert.Equal(state, verdict.State);
    }

    [Fact]
    public void A_sensitive_change_needs_a_listed_posters_receipt_on_the_head()
    {
        var files = new[] { "src/AgentBridge.Host/Pairing/Codes.cs", "docs/status.md" };

        var none = MergeRule.Evaluate(Config, MainGreen, Pr(files))!;
        // A workflow's token posting the receipt, as a pull request's own workflow could, counts for nothing.
        var byWorkflow = MergeRule.Evaluate(Config, MainGreen, Pr(files, statuses: [Receipt("success", "github-actions[bot]")]))!;
        var byReviewer = MergeRule.Evaluate(Config, MainGreen, Pr(files, statuses: [Receipt("success")]))!;
        var byTwoFamilies = MergeRule.Evaluate(Config, MainGreen, Pr(files, statuses: [First(), Second()]))!;

        Assert.Equal("failure", none.State);
        Assert.Equal("Needs an independent review of abcdef0: it touches src/AgentBridge.Host/Pairing/Codes.cs", none.Description);
        Assert.Equal(["src/AgentBridge.Host/Pairing/Codes.cs"], none.SensitiveFiles);
        Assert.Equal("failure", byWorkflow.State);
        Assert.Equal("failure", byReviewer.State);
        Assert.Equal(("success", "Copilot reviewed abcdef0; every check passed; independent review on file"), (byTwoFamilies.State, byTwoFamilies.Description));
    }

    // The receipts App posts as agent-bridge-receipts (GraphQL leaves off REST's "[bot]"); danswett stays
    // a poster as the fallback, and a workflow's own token still counts for nothing.
    [Theory]
    [InlineData("agent-bridge-receipts", "success")]
    [InlineData("danswett", "success")]
    [InlineData("agent-bridge-receipts[bot]", "failure")]
    [InlineData("github-actions", "failure")]
    public void The_receipts_app_and_danswett_are_the_listed_posters_in_the_real_config(string poster, string state)
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));

        var verdict = MergeRule.Evaluate(config, MainGreen, Pr(["AGENTS.md"], statuses: [First() with { Creator = poster }, Second(creator: poster)]))!;
        var oneFamily = MergeRule.Evaluate(config, MainGreen, Pr(["AGENTS.md"], statuses: [First() with { Creator = poster }]))!;

        Assert.Equal(state, verdict.State);
        Assert.Equal("failure", oneFamily.State);
    }

    // #4558, #6331 R6: a failed checkout or setup in a job split out of light is excused after one rerun; a step that runs the checks never is.
    [Theory]
    [InlineData("light-node", new[] { "Set up job", "Complete job", "Run actions/checkout@*", "Post Run actions/checkout@*", "Run actions/setup-node@*" })]
    [InlineData("light-pwa", new[] { "Set up job", "Complete job", "Run actions/checkout@*", "Post Run actions/checkout@*", "Run actions/setup-node@*" })]
    [InlineData("light-dotnet", new[] { "Set up job", "Complete job", "Run actions/checkout@*", "Post Run actions/checkout@*", "Run actions/setup-dotnet@*", "Run actions/setup-node@*", ".NET for the native Quality command callers" })]
    public void The_jobs_split_out_of_light_excuse_only_their_setup_and_teardown_steps(string job, string[] steps)
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));

        Assert.Equal(steps, config.MainGreen.InfraSteps[job]);
        Assert.Contains(job, config.MainGreen.Jobs);
        Assert.DoesNotContain("light", config.MainGreen.Jobs);
        Assert.DoesNotContain("light", config.MainGreen.InfraSteps.Keys);
    }

    // #6331 R6: each light-* job holds main on its own, and the old light job, green, stands for none of them.
    [Theory]
    [InlineData(false, "success")]
    [InlineData(true, "failure")]
    public void Main_green_needs_every_split_light_job_and_never_passes_on_the_old_one(bool oldLight, string state)
    {
        string[] names = oldLight ? ["light", "light-node", "light-pwa"] : ["light-node", "light-dotnet", "light-pwa"];
        var jobs = names.Concat(["app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)", "plan"])
            .Select((name, i) => new { id = i + 1, name, status = "completed", conclusion = "success", run_attempt = 1 }).ToList();
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns((5, "completed", "success", 1)),
            mainJobs: JsonSerializer.Serialize(new { total_count = jobs.Count, jobs }), mainHead: "c5".PadRight(40, '0'));
        var config = WriteConfig();
        try
        {
            File.WriteAllText(config, File.ReadAllText(config).Replace("jobs: [light,", "jobs: [light-node, light-dotnet, light-pwa,", StringComparison.Ordinal));
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            var posted = Assert.Single(github.Posted);
            Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
            Assert.Equal(oldLight, posted.Contains("named job light-dotnet is not green", StringComparison.Ordinal));
        }
        finally { File.Delete(config); }
    }

    // #6961's incident: main's newest run predates the split of light, so main_green as its own commit had it judges it, not the new list.
    // Its own list still holds a red job. Unreadable, unparsable, not base64 or for another workflow, today's list judges it (held), after
    // one retry. A valid but shorter own list is intentional historical policy: the run is judged by what was required when it ran.
    [Theory]
    [InlineData("own", "light", "success", "success", null)]
    [InlineData("own", "light", "failure", "failure", "named job light is not green")]
    [InlineData("reduced", "app (win-x64)", "failure", "success", null)]
    [InlineData(null, "light", "success", "failure", "named job light-node is not green")]
    [InlineData("jobs: [", "light", "success", "failure", "named job light-node is not green")]
    [InlineData("workflow: other.yml", "light", "success", "failure", "named job light-node is not green")]
    [InlineData("!base64 not*base64", "light", "success", "failure", "named job light-node is not green")]
    public void A_main_run_is_judged_with_main_green_at_its_own_commit(string? own, string job, string conclusion, string state, string? why)
    {
        var (posted, output, asked) = JudgedAtOwnCommit(new() { [5] = Jobs(OldJobs, j => j == job ? conclusion : "success") }, (_, original) => own switch
        {
            null => null,
            "own" => original,
            "reduced" => original.Replace("jobs: [light, app (win-x64), app (win-arm64),", "jobs: [light,", StringComparison.Ordinal),
            "jobs: [" => original.Replace("jobs: [light,", "jobs: light,", StringComparison.Ordinal),
            "workflow: other.yml" => original.Replace("workflow: ci.yml", own, StringComparison.Ordinal),
            _ => own,
        });
        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
        if (why is not null) { Assert.Contains(why, posted, StringComparison.Ordinal); }
        Assert.Equal(Enumerable.Repeat(C(5), own is "own" or "reduced" ? 1 : 2), asked);
        Assert.Equal(own is not ("own" or "reduced"), output.Contains("judged with today's main_green", StringComparison.Ordinal));
    }

    // A failed read is not kept: the next time the commit is judged it is read again, and its own list then judges the run.
    [Fact]
    public void A_failed_read_of_main_green_at_a_commit_is_retried_and_its_own_list_then_judges()
    {
        var (posted, output, asked) = JudgedAtOwnCommit(new() { [5] = Jobs(OldJobs) }, (read, original) => read == 1 ? null : original);
        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        Assert.Equal([C(5), C(5)], asked);
        Assert.DoesNotContain("judged with today's main_green", output, StringComparison.Ordinal);
    }

    // The newest run passed everything its own commit required; light-node, required only today, is still going. Today's list would pass the
    // run over to an older red one; its own list keeps it as the evidence, judged green.
    [Fact]
    public void A_job_required_only_today_still_going_does_not_pass_a_run_over_to_older_red_evidence()
    {
        var (posted, _, asked) = JudgedAtOwnCommit(new()
        {
            [6] = Jobs([.. OldJobs, "light-node"], _ => "success", j => j == "light-node" ? "in_progress" : "completed"),
            [5] = Jobs(["light-node", "light-dotnet", "light-pwa", .. OldJobs[1..]], j => j == "light-node" ? "failure" : "success"),
        }, (_, original) => original);
        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        Assert.Equal([C(6)], asked);
    }

    // Leg families come from the run's own commit too: a leg its own families name is no unexpected leg, though today's would call it one.
    [Theory]
    [InlineData(true, "success")]
    [InlineData(false, "failure")]
    public void A_main_run_is_judged_with_the_leg_families_at_its_own_commit(bool readable, string state)
    {
        var (posted, _, _) = JudgedAtOwnCommit(new() { [5] = Jobs([.. OldJobs, "ha (two)"]) },
            (_, original) => readable ? original.Replace("jobs: [light,", "leg_families: [[ha (two)]], jobs: [light,", StringComparison.Ordinal) : null,
            original => original.Replace("jobs: [light,", "leg_families: [[ha (one)]], jobs: [light,", StringComparison.Ordinal));
        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
        Assert.Equal(!readable, posted.Contains("unexpected leg ha (two)", StringComparison.Ordinal));
    }

    static readonly string[] OldJobs = ["light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)", "plan"];

    static string C(long run) => $"c{run}".PadRight(40, '0');

    static (string Name, string Status, string Conclusion)[] Jobs(string[] names, Func<string, string>? conclusion = null, Func<string, string>? status = null) =>
        [.. names.Select(n => (n, status?.Invoke(n) ?? "completed", n == "plan" ? "success" : conclusion?.Invoke(n) ?? "success"))];

    // Main's runs (newest is the highest id) under today's split light list (or `today`'s, from the unsplit file), each commit's own merge-rule.yml as
    // `own` gives it for the nth read (null fails the read; "!base64 " sends the rest as the content verbatim): what was posted, said and read.
    static (string Posted, string Output, List<string> Asked) JudgedAtOwnCommit(Dictionary<long, (string Name, string Status, string Conclusion)[]> runs,
        Func<int, string, string?> own, Func<string, string>? today = null)
    {
        var config = WriteConfig();
        var original = File.ReadAllText(config);
        var asked = new List<string>();
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns([.. runs.Keys.OrderDescending().Select(id => (id, "completed", (string?)"success", 1))]),
            jobsByRun: runs.ToDictionary(r => r.Key, r => JsonSerializer.Serialize(new { total_count = r.Value.Length,
                jobs = r.Value.Select((j, i) => new { id = i + 1, name = j.Name, status = j.Status, conclusion = j.Status == "completed" ? j.Conclusion : null, run_attempt = 1 }) })),
            mainHead: C(runs.Keys.Max()))
        {
            MergeRuleAt = sha => { asked.Add(sha); return own(asked.Count, original); },
        };
        try
        {
            var split = original.Replace("jobs: [light,", "jobs: [light-node, light-dotnet, light-pwa,", StringComparison.Ordinal);
            File.WriteAllText(config, today?.Invoke(original) ?? split);
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);
            return (Assert.Single(github.Posted), output.ToString(), asked);
        }
        finally { File.Delete(config); }
    }
    [Fact]
    public void Sensitive_paths_match_whatever_the_case() =>
        Assert.Equal("failure", MergeRule.Evaluate(Config, MainGreen, Pr(["SRC/agentbridge.transport/Channel.cs"]))!.State);

    [Fact]
    public void The_latest_receipt_counts_and_a_failed_one_blocks_even_a_change_that_needs_none()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(statuses: [Receipt("success", minute: 1), Receipt("failure", minute: 2)]))!;

        Assert.Equal(("failure", "The independent review of abcdef0 failed: sec-42 failure"), (verdict.State, verdict.Description));
    }

    [Fact]
    public void A_file_list_GitHub_cut_short_counts_as_sensitive()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(filesComplete: false))!;

        Assert.Equal(("failure", "Needs an independent review of abcdef0: its file list is incomplete"), (verdict.State, verdict.Description));
    }

    [Fact]
    public void A_draft_or_a_hold_label_fails_and_every_missing_piece_is_named_failures_first()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(draft: true, labels: ["HOLD"], reviews: []))!;

        Assert.Equal("failure", verdict.State);
        Assert.Equal(["draft: mark it ready for review", "held by the label 'HOLD'", "waiting for an independent review of abcdef0"], verdict.Reasons);
    }

    [Theory]
    [InlineData(null, null, null, null, "pending", "No CodeQL run on abcdef0 yet (after a retarget, push or reopen)")]
    [InlineData("IN_PROGRESS", null, null, null, "pending", "CodeQL is running on abcdef0")]
    [InlineData("COMPLETED", "FAILURE", null, null, "failure", "CodeQL ended failure on abcdef0")]
    [InlineData("COMPLETED", "SUCCESS", "COMPLETED", "FAILURE", "failure", "Code scanning's CodeQL check is failure: new alerts?")]
    [InlineData("COMPLETED", "SUCCESS", "COMPLETED", "NEUTRAL", "success", "Copilot reviewed abcdef0; every check passed; independent review on file")]
    [InlineData("COMPLETED", "SUCCESS", "QUEUED", null, "pending", "Code scanning is still comparing abcdef0's CodeQL results")]
    public void CodeQL_must_have_run_green_on_the_head_and_code_scanning_must_not_have_failed(
        string? runStatus, string? runConclusion, string? checkStatus, string? checkConclusion, string state, string description)
    {
        var pr = Pr(statuses: [First()], noCodeqlRun: runStatus is null,
            codeqlRun: runStatus is null ? null : new RunFact(runStatus, runConclusion),
            codeqlCheck: checkStatus is null ? null : new RunFact(checkStatus, checkConclusion));

        var verdict = MergeRule.Evaluate(Config, MainGreen, pr)!;

        Assert.Equal((state, description), (verdict.State, verdict.Description));
    }

    [Fact]
    public void A_closed_pull_request_or_one_into_another_branch_is_not_judged()
    {
        Assert.Null(MergeRule.Evaluate(Config, MainGreen, Pr() with { State = "MERGED" }));
        Assert.Null(MergeRule.Evaluate(Config, MainGreen, Pr() with { BaseRef = "release" }));
    }

    [Fact]
    public void A_long_verdict_still_fits_GitHubs_140_character_description()
    {
        var verdict = MergeRule.Evaluate(Config, MainGreen, Pr(["src/AgentBridge.Transport/" + new string('a', 200) + ".cs"], draft: true, labels: ["hold"], reviews: []))!;

        Assert.True(verdict.Description.Length <= 140, verdict.Description);
    }

    [Theory]
    [InlineData("sensitive_path: [a]", "Property 'sensitive_path' not found")]
    [InlineData("arm64_waiver: { job: [] }", "Property 'job' not found")]
    [InlineData("base: main", "has no status_poster, copilot_reviewer")]
    public void A_misspelled_or_missing_key_fails_rather_than_loosening_the_rule(string yaml, string message)
    {
        var e = Record.Exception(() => MergeRuleConfig.Parse(yaml));

        Assert.NotNull(e);
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Facts_come_from_the_head_only_with_CodeQL_from_its_latest_run_and_code_scanning_from_its_own_app()
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.Equal(["copilot-pull-request-reviewer"], facts.Reviews.Where(r => r.IsBot).Select(r => r.Author));
        Assert.Equal(new RunFact("COMPLETED", "SUCCESS"), facts.CodeQlRun);
        // The workflow job named CodeQL is ignored; only code scanning's app speaks for it.
        Assert.Equal(new RunFact("COMPLETED", "NEUTRAL"), facts.CodeQlCheck);
        Assert.Equal(["success", "success"], facts.Statuses.Select(s => s.State));
        Assert.True(facts.FullyRead);
        Assert.Equal("A change", facts.Title);
    }

    [Fact]
    public void Statuses_and_checks_of_a_commit_other_than_the_head_are_not_read()
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head, commitOid: Older));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.Empty(facts.Statuses);
        Assert.Null(facts.CodeQlRun);
    }

    // Freshness shadow (#8304 D3): every judgement logs the CI run's age in hours and in main commits since; it enforces nothing.
    [Fact]
    public void The_freshness_shadow_logs_hours_and_commits_behind_and_never_changes_the_verdict()
    {
        var tested = DateTimeOffset.UtcNow.AddHours(-30);
        var ci = Suite("github-actions", new { databaseId = 11, @event = "pull_request", createdAt = tested.ToString("o"), workflow = new { name = "CI" } }, "COMPLETED", "SUCCESS");
        var dated = JsonSerializer.Serialize(new[] { 1, 2, 40 }.Select(h => new { sha = Sha(h), commit = new { committer = new { date = tested.AddHours(h == 40 ? -10 : h).ToString("o") } } }));
        var config = WriteConfig();
        try
        {
            string Judge(FakeGitHub github, string? rule = "shadow", string? maxAge = null)
            {
                RecordMain(github, config);
                var output = new StringWriter();
                Assert.Equal(0, MergeRuleCommand.Run(["--pr", "42", "--config", config], output, github, OnMain,
                    variable: name => name switch { "FRESHNESS_RULE" => rule, "FRESHNESS_MAX_AGE_HOURS" => maxAge, _ => null }));
                return output.ToString();
            }
            var read = Judge(new FakeGitHub(GraphQLPullRequest(Head, extraSuites: [ci]), mainCommits: dated));
            var unreadable = Judge(new FakeGitHub(GraphQLPullRequest(Head, extraSuites: [ci])));
            var none = Judge(new FakeGitHub(GraphQLPullRequest(Head)));

            Assert.Matches($@"    freshness \(shadow\): pr=42 head={Head} verdict=\w+ run=11 tested_at=\S+Z hours=30\.0 commits_behind=2 would_refuse=yes \(over 24h\)", read);
            Assert.Contains("hours=30.0 commits_behind=unreadable would_refuse=yes", unreadable, StringComparison.Ordinal);
            Assert.Matches($@"freshness \(shadow\): pr=42 head={Head} verdict=\w+ run=none unreadable", none);
            static string Verdict(string output) => output.Split('\n').First(line => line.StartsWith("#42 ", StringComparison.Ordinal));
            Assert.Equal(Verdict(none), Verdict(read));
            Assert.Equal(Verdict(none), Verdict(unreadable));

            // Off by default: absent or "off" logs no line and never reads main's history; the verdict is the same.
            foreach (var rule in new string?[] { null, "off" })
            {
                var github = new FakeGitHub(GraphQLPullRequest(Head, extraSuites: [ci]), mainCommits: dated);
                var off = Judge(github, rule);
                Assert.DoesNotContain("freshness", off, StringComparison.Ordinal);
                Assert.DoesNotContain(github.RestPaths, p => p.Contains("commits?sha=main", StringComparison.Ordinal));
                Assert.Equal(Verdict(read), Verdict(off));
            }
            // A bound that is not a finite number falls back to 24.
            Assert.Contains("would_refuse=yes (over 24h)", Judge(new FakeGitHub(GraphQLPullRequest(Head, extraSuites: [ci]), mainCommits: dated), maxAge: "Infinity"), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(config);
        }
    }

    // Freshness enforced (FRESHNESS_RULE=on; owner, Dec 17): a tested base older than the bound fails the verdict, an unreadable age
    // fails it too (fail closed), no label exempts it, and shadow or off never changes the verdict.
    [Fact]
    public void Enforced_freshness_fails_a_stale_or_unreadable_tested_base_and_no_label_exempts_it()
    {
        object Ci(double hoursAgo) => Suite("github-actions", new { databaseId = 11, @event = "pull_request", createdAt = DateTimeOffset.UtcNow.AddHours(-hoursAgo).ToString("o"), workflow = new { name = "CI" } }, "COMPLETED", "SUCCESS");
        var config = WriteConfig();
        try
        {
            string Judge(string pr, string? rule = "on", string? maxAge = null)
            {
                var github = new FakeGitHub(pr);
                RecordMain(github, config);
                var output = new StringWriter();
                Assert.Equal(0, MergeRuleCommand.Run(["--pr", "42", "--config", config], output, github, OnMain,
                    variable: name => name switch { "FRESHNESS_RULE" => rule, "FRESHNESS_MAX_AGE_HOURS" => maxAge, _ => null }));
                return output.ToString();
            }
            static string Verdict(string output) => output.Split('\n').First(line => line.StartsWith("#42 ", StringComparison.Ordinal));
            var fresh = Judge(GraphQLPullRequest(Head, extraSuites: [Ci(2)]));
            Assert.Equal(Verdict(Judge(GraphQLPullRequest(Head, extraSuites: [Ci(2)]), rule: null)), Verdict(fresh));
            Assert.DoesNotContain("stale", fresh, StringComparison.Ordinal);

            var stale = Judge(GraphQLPullRequest(Head, extraSuites: [Ci(29.5)]));
            Assert.Contains("failure", Verdict(stale), StringComparison.Ordinal);
            Assert.Contains("Stale: tested base 30.0 h old (max 24 h)", Verdict(stale), StringComparison.Ordinal);
            Assert.Contains("    reason: stale: tested base 30.0 h old (max 24 h)", stale, StringComparison.Ordinal);
            Assert.Contains("stale: tested base 30.0 h old (max 24 h)", Judge(GraphQLPullRequest(Head, labels: ["fixes-main"], extraSuites: [Ci(29.5)])), StringComparison.Ordinal);
            Assert.Contains("    reason: stale: tested base age unreadable", Judge(GraphQLPullRequest(Head)), StringComparison.Ordinal);
            Assert.DoesNotContain("stale:", Judge(GraphQLPullRequest(Head, extraSuites: [Ci(29.5)]), maxAge: "48"), StringComparison.Ordinal);
            // A mistyped switch must not turn the rule off without a word (review, Dec 18): case and spaces don't matter.
            foreach (var rule in new[] { "ON", " on ", "On" })
                Assert.Contains("stale: tested base 30.0 h old (max 24 h)", Judge(GraphQLPullRequest(Head, extraSuites: [Ci(29.5)]), rule), StringComparison.Ordinal);
            foreach (var rule in new string?[] { null, "", "off", "OFF", "shadow", "Shadow ", "yes" })
                Assert.Equal(Verdict(fresh), Verdict(Judge(GraphQLPullRequest(Head, extraSuites: [Ci(29.5)]), rule)));
        }
        finally
        {
            File.Delete(config);
        }
    }

    // The words are coarse on purpose: merge-rule posts again whenever they change, and a commit holds 1,000 statuses.
    [Theory]
    [InlineData(23.9, null)]
    [InlineData(24.0, null)]
    [InlineData(24.1, "stale: tested base 25.0 h old (max 24 h)")]
    [InlineData(30.0, "stale: tested base 30.0 h old (max 24 h)")]
    [InlineData(71.5, "stale: tested base 72.0 h old (max 24 h)")]
    [InlineData(100.0, "stale: tested base 96.0 h old (max 24 h)")]
    [InlineData(-3.0, null)]
    public void The_stale_reason_changes_hourly_then_daily_so_a_waiting_head_is_not_posted_on_every_sweep(double hours, string? expected)
    {
        var now = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        var facts = new PullRequestFacts(42, "OPEN", false, "main", Head, [], [], true, [], [], null, null) { TestedRunId = 7, TestedAt = now.AddHours(-hours) };
        Assert.Equal(expected, MergeRuleCommand.Stale(facts, now, 24));
        Assert.Equal("stale: tested base age unreadable", MergeRuleCommand.Stale(facts with { TestedAt = null }, now, 24));
    }
    [Theory]
    [InlineData(100, 100, ">=100")]
    [InlineData(100, 99, "99")]
    [InlineData(3, 3, "3")]
    public void The_freshness_shadow_says_when_main_moved_past_its_lookback(int read, int newer, string expected)
    {
        var tested = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        var facts = new PullRequestFacts(42, "OPEN", false, "main", Head, [], [], true, [], [], null, null) { TestedRunId = 7, TestedAt = tested };
        var times = Enumerable.Range(0, read).Select(i => i < newer ? tested.AddMinutes(1 + i) : tested.AddMinutes(-1 - i)).ToList();
        Assert.Equal($"freshness (shadow): pr=42 head={Head} verdict=success run=7 tested_at=2026-12-16T00:00:00Z hours=6.0 commits_behind={expected} would_refuse=no (over 8h)",
            MergeRuleCommand.FreshnessLine(facts, "verdict=success", tested.AddHours(6), 8, () => times));
    }

    [Fact]
    public void A_dry_run_posts_nothing_a_post_skips_a_status_that_already_says_the_same_and_a_renamed_files_old_path_counts()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head, mergeRule: ("success", "Copilot reviewed abcdef0; every check passed; independent review on file")));
        var config = WriteConfig();
        try
        {
            RecordMain(github, config);
            var dry = new StringWriter();
            Assert.Equal(0, MergeRuleCommand.Run(["--pr", "42", "--config", config], dry, github, OnMain));
            Assert.Equal(0, MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post"], new StringWriter(), github, OnMain));
            var changed = new FakeGitHub(GraphQLPullRequest(Head, mergeRule: ("pending", "Waiting for a Copilot review of abcdef0")));
            RecordMain(changed, config);
            Assert.Equal(0, MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post", "--target-url", "https://run"], new StringWriter(), changed, OnMain));

            Assert.Contains("dry run, not posted", dry.ToString(), StringComparison.Ordinal);
            // The files are the evaluated head's, from compare, and a renamed file's old path counts.
            Assert.Contains($"repos/danswett/agent-bridge/compare/main...{Head}", github.RestPaths);
            Assert.Contains("sensitive: docs/old.md", dry.ToString(), StringComparison.Ordinal);
            Assert.Empty(github.Posted);
            Assert.Matches($"^{Head} success merge-rule Copilot reviewed abcdef0; every check passed; independent review on file https://run\\?generation=[0-9a-f]{{16}}$", Assert.Single(changed.Posted));
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void The_billing_error_Copilot_posted_on_406_and_358s_heads_no_longer_blocks_but_the_receipts_still_do()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head, reviewBody: BillingError, secondReceipt: false));
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.StartsWith($"{Head} failure merge-rule It touches docs/old.md, so it needs a second review's receipt (independent-review-2) on abcdef0", Assert.Single(github.Posted));
        }
        finally
        {
            File.Delete(config);
        }
    }

    // GraphQL gives only each context's newest status, so a receipt posted since by anyone else
    // would hide the reviewer's: the history comes from REST.
    [Fact]
    public void A_reviewers_failed_receipt_still_counts_after_someone_else_posts_a_newer_one()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head, receiptCreator: "github-actions[bot]"), statuses: """
            [
              {"context": "independent-review", "state": "success", "description": "forged", "creator": {"login": "github-actions[bot]"}, "created_at": "2026-11-03T20:00:00Z"},
              {"context": "independent-review", "state": "failure", "description": "sec-42 found a bypass", "creator": {"login": "danswett"}, "created_at": "2026-11-03T19:00:00Z"}
            ]
            """);
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--pr", "42", "--config", config], output, github, OnMain);

            Assert.Contains("failure: The independent review of abcdef0 failed: sec-42 found a bypass", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void A_sweep_reads_a_pull_request_again_before_posting_so_a_label_added_since_isnt_overwritten()
    {
        var initial = GraphQLPullRequest(Head);
        var current = new Dictionary<int, string> { [42] = initial };
        var github = new FakeGitHub(initial, listed: [initial], byNumber: current,
            beforeRest: path => { if (path.EndsWith(Head, StringComparison.Ordinal)) current[42] = GraphQLPullRequest(Head, labels: ["hold"]); });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Equal([$"{Head} failure merge-rule Held by the label 'hold' "], github.Posted);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void Pull_requests_sharing_a_head_get_the_worst_verdict_so_a_held_one_cant_ride_on_anothers_success()
    {
        var held = GraphQLPullRequest(Head, labels: ["hold"], number: 7);
        var github = new FakeGitHub(GraphQLPullRequest(Head), listed: [GraphQLPullRequest(Head), held],
            byNumber: new Dictionary<int, string> { [42] = GraphQLPullRequest(Head), [7] = held });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Equal([$"{Head} failure merge-rule #7: Held by the label 'hold' "], github.Posted);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void The_same_verdict_posted_by_a_person_is_posted_again_by_the_workflow()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head, mergeRule: ("success", "Copilot reviewed abcdef0; every check passed; independent review on file"), mergeRuleCreator: "danswett"));
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Single(github.Posted);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void A_path_with_a_line_break_or_any_control_character_needs_the_independent_review()
    {
        var acrossLines = MergeRule.Evaluate(Config, MainGreen, Pr(["src/AgentBridge.Transport/a\nb.cs"]))!;
        var bell = MergeRule.Evaluate(Config, MainGreen, Pr(["docs/a\u0007.md"]))!;
        var undecodable = MergeRule.Evaluate(Config, MainGreen, Pr(["docs/a\uFFFD.md"]))!;

        Assert.True(new Glob("src/AgentBridge.Relay/**").IsMatch("src/AgentBridge.Relay/a\nb.cs"));
        Assert.Equal(("failure", "Needs an independent review of abcdef0: it touches src/AgentBridge.Transport/a\\u000ab.cs"), (acrossLines.State, acrossLines.Description));
        Assert.Equal("failure", bell.State);
        Assert.Equal("failure", undecodable.State);
    }

    [Theory]
    [InlineData("Security: escape blank-looking characters in approvals", null)]
    [InlineData("SECURITY fix", null)]
    [InlineData("Escape blank-looking characters in approvals", "Security")]
    public void A_pull_request_marked_as_a_security_change_needs_the_receipt_whatever_it_touches(string title, string? label)
    {
        var pr = Pr(labels: label is null ? [] : [label]) with { Title = title };

        var none = MergeRule.Evaluate(Config, MainGreen, pr)!;
        var receipted = MergeRule.Evaluate(Config, MainGreen, pr with { Statuses = [First(), Second()] })!;

        Assert.Equal(("failure", "Needs an independent review of abcdef0: it's marked as a security change"), (none.State, none.Description));
        Assert.Equal("success", receipted.State);
        Assert.Equal("success", MergeRule.Evaluate(Config, MainGreen, Pr(statuses: [First()]) with { Title = "Docs: security notes" })!.State);
    }

    [Fact]
    public void A_head_whose_facts_cant_be_read_gets_error_not_its_earlier_success_and_a_hold_still_takes_effect()
    {
        var unread = GraphQLPullRequest(Head, mergeRule: ("success", "Copilot reviewed abcdef0; every check passed; independent review on file"));
        var held = GraphQLPullRequest(Older, labels: ["hold"], number: 7);
        var github = new FakeGitHub(unread, listed: [unread, held], byNumber: new Dictionary<int, string> { [42] = unread, [7] = held }, failChecks: true);
        var config = WriteConfig();
        try
        {
            var exit = MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Equal(1, exit);
            Assert.Equal(new[] { $"{Head} error merge-rule Couldn't read #42 on abcdef0: gh: HTTP 502 ", $"{Older} failure merge-rule Held by the label 'hold' " }.Order(), github.Posted.Order());
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void With_the_open_list_cut_short_no_head_gets_success_since_a_held_pull_request_on_it_may_be_unread()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head), listFailsAfterFirstPage: true);
        var config = WriteConfig();
        try
        {
            var shown = new StringWriter();
            var all = MergeRuleCommand.Run(["--all", "--config", config, "--post"], shown, github, OnMain);
            var one = MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Equal((1, 1), (all, one));
            Assert.Equal(2, github.Posted.Count);
            Assert.All(github.Posted, p => Assert.StartsWith($"{Head} error merge-rule Couldn't read every open pull request, so one on abcdef0 may be unread: gh: HTTP 502", p, StringComparison.Ordinal));
            // What the log and the summary show is what was posted, not the pull request's own success.
            Assert.Contains("#42 abcdef0 error: Couldn't read every open pull request", shown.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(" success:", shown.ToString(), StringComparison.Ordinal);
            Assert.All(github.Checkpoints, c => Assert.Equal("pending", c.State));
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void A_receipt_history_that_cant_be_read_drops_no_pull_request_and_a_hold_still_fails_it()
    {
        // #7's newest receipt isn't a listed poster's, so its history is needed, and that read fails.
        var held = GraphQLPullRequest(Older, labels: ["hold"], number: 7, receiptCreator: "github-actions[bot]");
        var green = GraphQLPullRequest(Head);
        var github = new FakeGitHub(green, listed: [held, green], byNumber: new Dictionary<int, string> { [7] = held, [42] = green }, failStatuses: true);
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Equal(new[] { $"{Older} failure merge-rule Held by the label 'hold'; waiting for an independent review of 0000000 ", $"{Head} success merge-rule Copilot reviewed abcdef0; every check passed; independent review on file " }.Order(), github.Posted.Order());
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Theory]
    [InlineData(Older, MainCommit, false, false)] // a pull request's worktree
    [InlineData(MainCommit, MainCommit, true, false)] // main's commit, with the rules edited locally
    [InlineData(MainCommit, MainCommit, false, true)] // main's commit, but --config names other rules
    [InlineData(MainCommit, null, false, false)] // origin/main never fetched
    public void Run_anywhere_but_origin_mains_checkout_it_refuses_unless_told_to_judge_anyway(string head, string? main, bool dirty, bool otherRules)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head));
        var config = WriteConfig();
        try
        {
            var refused = new StringWriter();
            var exit = MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post"], refused, github, _ => new(head, main, dirty, otherRules));
            var allowed = new StringWriter();
            var allowedExit = MergeRuleCommand.Run(["--pr", "42", "--config", config, "--allow-non-main"], allowed, github, _ => new(head, main, dirty, otherRules));

            Assert.Equal(2, exit);
            Assert.Contains($"Evaluator and rules from {head}", refused.ToString(), StringComparison.Ordinal);
            Assert.Contains("Refusing", refused.ToString(), StringComparison.Ordinal);
            Assert.Empty(github.Posted);
            Assert.Equal(0, allowedExit);
            Assert.Contains("::warning::merge-rule: judging with the evaluator and rules from", allowed.ToString(), StringComparison.Ordinal);
            Assert.Contains("#42 abcdef0", allowed.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(config);
        }
    }

    // The live list: what rule 5 means by a sensitive change, against paths that aren't one.
    [Theory]
    [InlineData("src/AgentBridge.Host/CallerGuard.cs", true)]
    [InlineData("src/AgentBridge.Host/SessionTransfers.cs", true)]
    [InlineData("src/AgentBridge.Host/Program.cs", true)]
    [InlineData("src/AgentBridge.Host/HostSettings.cs", true)]
    [InlineData("src/AgentBridge.App.Core/Transfers.cs", true)]
    [InlineData("src/AgentBridge.App.Core/Machines.cs", true)]
    [InlineData("src/AgentBridge.App.Core/LaunchViewModel.cs", true)]
    [InlineData("src/AgentBridge.App.Core/HostConnection.cs", true)]
    [InlineData("src/AgentBridge.App.Core/Deliveries.cs", true)]
    [InlineData("src/AgentBridge.App.Core/QuestionViewModel.cs", true)]
    [InlineData("src/AgentBridge.App.Core/ReplyViewModel.cs", true)]
    [InlineData("src/AgentBridge.App.Core/EndSessionViewModel.cs", true)]
    [InlineData("src/AgentBridge.App.Core/ToastResponder.cs", true)]
    [InlineData("src/AgentBridge.App.Core/SelfTestShard.cs", true)]
    [InlineData("src/AgentBridge.App.Core/MachineTabs.cs", false)]
    [InlineData("pwa/js/transfer.js", true)]
    [InlineData("pwa/js/launch.js", true)]
    [InlineData("pwa/js/ui/launch-view.js", true)]
    [InlineData("pwa/js/answers.js", true)]
    [InlineData("pwa/js/answer-service.js", true)]
    [InlineData("pwa/js/host-session.js", true)]
    [InlineData("pwa/tools/build-site.mjs", true)]
    [InlineData("pwa/package-lock.json", true)]
    [InlineData("src/AgentBridge.Host.Delivery/KeyPlan.cs", true)]
    [InlineData("src/AgentBridge.Host/AgentBridge.Host.csproj", true)]
    [InlineData("AgentBridge.slnx", true)]
    [InlineData("src/AgentBridge.Transport/SecureChannel.cs", true)]
    [InlineData("src/AgentBridge.Host/TrustedPeerStore.cs", true)]
    [InlineData("pwa/js/host-client.js", true)]
    [InlineData(".github/workflows/ci.yml", true)]
    [InlineData("tools/epic-dashboard/dashboard.py", true)]
    [InlineData("docs/status.md", true)]
    [InlineData("AGENTS.md", true)]
    [InlineData("docs/app-windows.md", false)]
    [InlineData("src/AgentBridge.App/Design/DesignKeys.cs", false)]
    [InlineData("pwa/js/markdown.js", true)]
    [InlineData("pwa/js/hidden-text.js", true)]
    [InlineData("src/AgentBridge.App/QuestionView.cs", true)]
    [InlineData("src/AgentBridge.App.Core/HiddenText.cs", true)]
    [InlineData("src/AgentBridge.App.Core/MainViewModel.NeedsYou.cs", true)]
    [InlineData("pwa/js/ui/session-card.js", true)]
    [InlineData("pwa/js/launch-service.js", true)]
    [InlineData("pwa/js/reply-service.js", true)]
    [InlineData("pwa/js/stop-service.js", true)]
    [InlineData("pwa/js/ui/sessions-page.js", true)]
    [InlineData("pwa/js/ui/reply-view.js", true)]
    [InlineData("pwa/js/ui/usage-view.js", false)]
    [InlineData("src/AgentBridge.Host/HostControl.cs", true)]
    [InlineData("src/AgentBridge.Host/HostConfigFile.cs", true)]
    [InlineData("src/AgentBridge.App/LaunchView.xaml", true)]
    [InlineData("pwa/app.css", true)]
    [InlineData("pwa/js/ui/glyph.js", false)]
    [InlineData("apple/Tests/AgentBridgeCoreTests/ProtocolTests.swift", false)]
    public void The_repositorys_sensitive_paths_take_in_authorization_delivery_and_the_build_but_not_docs_or_design(string path, bool sensitive)
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));

        Assert.Equal(sensitive, MergeRule.Evaluate(config, MainGreen, Pr([path]))!.SensitiveFiles.Count > 0);
    }

    [Fact]
    public void Any_red_check_on_the_head_fails_it_and_any_unfinished_one_keeps_it_waiting()
    {
        var red = MergeRule.Evaluate(Config, MainGreen, Pr(statuses: [First()]) with { Checks = [new("lint", "success", "success"), new("analyze (csharp)", "failure", "failure"), new("native-clients", "failure", "cancelled")] })!;
        var running = MergeRule.Evaluate(Config, MainGreen, Pr(statuses: [First()]) with { Checks = [new("pwa-ui", "success", "skipped"), new("native-clients", "pending", "in_progress")] })!;
        var green = MergeRule.Evaluate(Config, MainGreen, Pr(statuses: [First()]) with { Checks = [new("pwa-ui", "success", "skipped"), new("CodeQL", "success", "neutral")] })!;

        Assert.Equal(("failure", "Check analyze (csharp) ended failure on abcdef0 (+1 more)"), (red.State, red.Description));
        Assert.Equal(("pending", "Waiting for native-clients"), (running.State, running.Description));
        Assert.Equal("success", green.State);
    }

    [Fact]
    public void Read_without_its_checks_a_pull_request_can_fail_but_never_pass()
    {
        var unread = MergeRule.Evaluate(Config, MainGreen, Pr(statuses: [First()]) with { FullyRead = false, CodeQlRun = null })!;
        var draft = MergeRule.Evaluate(Config, MainGreen, Pr(draft: true, statuses: [First()]) with { FullyRead = false, CodeQlRun = null })!;

        Assert.Equal(("pending", "Its checks and files on abcdef0 aren't read yet"), (unread.State, unread.Description));
        Assert.Equal(("failure", "Draft: mark it ready for review"), (draft.State, draft.Description));
    }

    [Fact]
    public void More_labels_than_the_rule_reads_fail_since_a_hold_could_be_among_them()
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head, labels: ["area/app"], labelsTotal: 101));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.Equal("failure", MergeRule.Evaluate(Config, MainGreen, facts)!.State);
    }

    [Fact]
    public void Each_workflow_counts_by_its_latest_run_and_that_runs_own_result_each_job_by_its_latest_attempt_and_the_merge_rules_own_not_at_all()
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head,
            extraSuites:
            [
                // A draft's run that ready for review cancelled, then the run that replaced it.
                Suite("github-actions", Workflow(10, "CI"), "COMPLETED", "CANCELLED", Job(100, "product", "COMPLETED", "CANCELLED")),
                Suite("github-actions", Workflow(11, "CI"), "COMPLETED", "SUCCESS",
                    Job(110, "product", "COMPLETED", "FAILURE"), Job(111, "product", "COMPLETED", "SUCCESS"), Job(112, "pwa-ui", "COMPLETED", "SKIPPED")),
                Suite("github-actions", Workflow(12, "Apple clients"), "IN_PROGRESS", null, Job(120, "native-clients", "IN_PROGRESS")),
                // Cancelled between jobs: every job it made passed, but the run didn't.
                Suite("github-actions", Workflow(20, "HA contract drift"), "COMPLETED", "CANCELLED", Job(200, "drift", "COMPLETED", "SUCCESS")),
                // Failed jobs rerun green: GitHub updates the run's result, so it passes.
                Suite("github-actions", Workflow(21, "IaC scan"), "COMPLETED", "SUCCESS", Job(210, "psrule", "COMPLETED", "FAILURE"), Job(211, "psrule", "COMPLETED", "SUCCESS")),
                // Every job so far passed, but the run isn't over: a job that needs them is still to start.
                Suite("github-actions", Workflow(18, "Perf"), "IN_PROGRESS", null, Job(180, "perf", "COMPLETED", "SUCCESS")),
                TruncatedSuite("github-actions", Workflow(19, "Relay deploy"), Job(190, "scan", "COMPLETED", "SUCCESS")),
                Suite("github-actions", Workflow(13, "Merge rule"), "IN_PROGRESS", null, Job(130, "evaluate", "IN_PROGRESS")),
                Suite("another-app", null, "COMPLETED", "FAILURE", Job(140, "external", "COMPLETED", "FAILURE")),
                // No jobs: a workflow file that doesn't parse, a run not started, a run awaiting approval.
                Suite("github-actions", Workflow(15, "Workflow lint"), "COMPLETED", "STARTUP_FAILURE"),
                Suite("github-actions", Workflow(16, "Dependencies"), "QUEUED", null),
                Suite("github-actions", Workflow(17, "Merge rule review relay"), "COMPLETED", "ACTION_REQUIRED"),
            ],
            extraStatuses: [new { context = "ci/legacy", state = "ERROR", description = "broke", createdAt = "2026-11-03T20:02:00Z", creator = new { login = "someone" } }]));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.Equal(
            ["Apple clients pending", "CodeQL success", "Dependencies pending", "HA contract drift failure", "Perf pending", "Relay deploy failure", "Workflow lint failure", "ci/legacy failure", "drift success", "external failure", "native-clients pending", "perf success", "product success", "psrule success", "pwa-ui success", "scan success"],
            facts.Checks.Select(c => $"{c.Name} {c.State}").Order(StringComparer.Ordinal));
    }

    // #9161: promoting a fast-ring run to full (#8337) re-runs the same workflow run, and the gate's name changes.
    // Only a newer, green full gate on the head retires the fast-ring gate; a pending or red one, or none, leaves it standing.
    [Theory]
    [InlineData("FAILURE", "COMPLETED", "SUCCESS", "quality-gate success")]
    [InlineData("CANCELLED", "COMPLETED", "SUCCESS", "quality-gate success")]
    [InlineData("FAILURE", "IN_PROGRESS", null, "quality-gate (fast ring) failure, quality-gate pending")]
    [InlineData("FAILURE", "COMPLETED", "FAILURE", "quality-gate (fast ring) failure, quality-gate failure")]
    [InlineData("FAILURE", null, null, "quality-gate (fast ring) failure")]
    public void A_green_full_gate_retires_the_fast_ring_gate_it_promoted(string fastRing, string? fullStatus, string? fullConclusion, string expected)
    {
        object[] jobs = fullStatus is null
            ? [Job(400, "quality-gate (fast ring)", "COMPLETED", fastRing)]
            : [Job(400, "quality-gate (fast ring)", "COMPLETED", fastRing), Job(401, "quality-gate", fullStatus, fullConclusion)];
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head,
            extraSuites: [Suite("github-actions", Workflow(40, "CI"), "COMPLETED", fullConclusion ?? "FAILURE", jobs)]));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.Equal(expected, string.Join(", ", facts.Checks.Where(c => c.Name.StartsWith("quality-gate", StringComparison.Ordinal)).Select(c => $"{c.Name} {c.State}")));
    }

    // #9161: a green full gate on another commit retires nothing: only the head's checks are read.
    [Fact]
    public void A_green_full_gate_on_another_head_does_not_retire_the_fast_ring_gate()
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head, commitOid: Older,
            extraSuites: [Suite("github-actions", Workflow(40, "CI"), "COMPLETED", "SUCCESS",
                Job(400, "quality-gate (fast ring)", "COMPLETED", "FAILURE"), Job(401, "quality-gate", "COMPLETED", "SUCCESS"))]));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.False(facts.FullyRead);
        Assert.DoesNotContain(facts.Checks, c => c.Name == "quality-gate" && c.State == "success");
    }

    // Dec 15 (#7337 and armed others held on failure): a newer CI run, cancelled, never hides an older run of the same
    // workflow that finished otherwise (here its green re-run); a newer run still going does, and with every run cancelled
    // the newest counts.
    [Theory]
    [InlineData("COMPLETED", "CANCELLED", "COMPLETED", "SUCCESS", "product success")]
    [InlineData("COMPLETED", "CANCELLED", "COMPLETED", "FAILURE", "CI failure, product failure")]
    [InlineData("IN_PROGRESS", null, "COMPLETED", "SUCCESS", "CI pending, product pending")]
    [InlineData("COMPLETED", "CANCELLED", "COMPLETED", "CANCELLED", "CI failure, product failure")]
    [InlineData("COMPLETED", "FAILURE", "COMPLETED", "SUCCESS", "CI failure, product failure")]
    public void A_newer_cancelled_run_never_hides_an_older_runs_result(string newerStatus, string? newerConclusion, string olderStatus, string olderConclusion, string expected)
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head,
            extraSuites:
            [
                Suite("github-actions", Workflow(30, "CI"), olderStatus, olderConclusion, Job(300, "product", olderStatus, olderConclusion)),
                Suite("github-actions", Workflow(31, "CI"), newerStatus, newerConclusion, Job(310, "product", newerStatus, newerConclusion)),
            ]));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.Equal(expected, string.Join(", ", facts.Checks.Where(c => c.Name is "CI" or "product").Select(c => $"{c.Name} {c.State}").Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("CANCELLED", "SUCCESS")]
    [InlineData("SUCCESS", "SUCCESS")]
    [InlineData("FAILURE", "FAILURE")]
    public void A_newer_cancelled_codeql_run_never_hides_an_older_runs_result(string newer, string judged)
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head, extraSuites:
            [Suite("github-actions", Workflow(9000, "CodeQL"), "COMPLETED", "SUCCESS"), Suite("github-actions", Workflow(9001, "CodeQL"), "COMPLETED", newer)]));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.Equal(judged, facts.CodeQlRun!.Conclusion);
    }

    [Fact]
    public void The_second_review_receipt_is_judged_as_a_receipt_not_counted_as_a_check()
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head, secondReceipt: false,
            extraStatuses: [new { context = "independent-review-2", state = "FAILURE", description = "spoofed", createdAt = "2026-11-03T20:02:00Z", creator = new { login = "someone" } }]));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.DoesNotContain(facts.Checks, c => c.Name == "independent-review-2");
        var second = Assert.Single(facts.Statuses, s => s.Context == "independent-review-2");
        Assert.Equal(("someone", "failure", "spoofed"), (second.Creator, second.State, second.Description));
    }

    // Auto arm waits on merge-rule, so its own runs are left out, but only by file path and only
    // under events that run main's copy: a name anyone can take, or a pull_request run of an edited
    // auto-arm.yml, still blocks.
    [Theory]
    [InlineData(".github/workflows/other.yml", "pull_request_target", true)]
    [InlineData(".github/workflows/auto-arm.yml", "pull_request", true)]
    [InlineData(".github/workflows/auto-arm.yml", "push", true)]
    [InlineData(".github/workflows/auto-arm.yml", "workflow_dispatch", true)]
    [InlineData(".github/workflows/auto-arm.yml", "pull_request_target", false)]
    [InlineData(".github/workflows/auto-arm.yml", "workflow_run", false)]
    public void Only_auto_arm_yml_run_from_main_is_left_out_of_the_checks(string path, string trigger, bool blocks)
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head, extraSuites:
        [
            Suite("github-actions", new { databaseId = 40L, @event = trigger, workflow = new { name = "Auto arm" }, file = new { path } },
                "COMPLETED", "FAILURE", Job(400, "arm", "COMPLETED", "FAILURE")),
        ]));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.Equal(blocks, facts.Checks.Any(c => c.Name == "Auto arm" && c.State == "failure"));
        Assert.Throws<FormatException>(() => MergeRuleConfig.Parse(ConfigYaml.Replace(".github/workflows/auto-arm.yml", "../auto-arm.yml", StringComparison.Ordinal)));
    }

    // Owner ruling Dec 18: Copilot's own review run (a dynamic run, which only GitHub starts) never holds the verdict,
    // queued or not. A workflow the pull request could start, or a dynamic run with any other job, still counts.
    [Theory]
    [InlineData("dynamic", "copilot-pull-request-reviewer", "QUEUED", null, false)]
    [InlineData("dynamic", "copilot-pull-request-reviewer", "COMPLETED", "FAILURE", false)]
    [InlineData("pull_request", "copilot-pull-request-reviewer", "QUEUED", null, true)]
    [InlineData("pull_request_target", "copilot-pull-request-reviewer", "COMPLETED", "FAILURE", true)]
    [InlineData("dynamic", "other-agent", "QUEUED", null, true)]
    public void Only_copilots_dynamic_review_run_is_left_out_of_the_checks(string trigger, string job, string status, string? conclusion, bool blocks)
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head, extraSuites:
        [
            Suite("github-actions", new { databaseId = 41L, @event = trigger, workflow = new { name = "Copilot" }, file = (object?)null },
                status, conclusion, Job(410, job, status, conclusion)),
        ]));

        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        Assert.Equal(blocks, facts.Checks.Any(c => (c.Name == "Copilot" || c.Name == job) && c.State != "success"));
    }

    // apple.yml (#260) sits outside quality-gate: a red native-clients must hold the merge on its own.
    [Fact]
    public void A_red_native_clients_job_fails_the_merge_rule_though_quality_gate_passed()
    {
        using var doc = JsonDocument.Parse(GraphQLPullRequest(Head, extraSuites:
        [
            Suite("github-actions", Workflow(30, "CI"), "COMPLETED", "SUCCESS", Job(300, "quality-gate", "COMPLETED", "SUCCESS")),
            Suite("github-actions", Workflow(31, "Apple clients"), "COMPLETED", "FAILURE", Job(310, "native-clients", "COMPLETED", "FAILURE")),
        ]));
        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), Config);

        var verdict = MergeRule.Evaluate(Config, MainGreen, facts)!;

        Assert.Equal(("failure", "Check native-clients ended failure on abcdef0 (+1 more)"), (verdict.State, verdict.Description));
    }

    // Workflows left out of merge-rule.yml's workflow_run list because none of their runs can put a check or status on a
    // pull request's head, and the judge reads only a head's checks and statuses (quality/merge-rule.yml: "Every check run
    // and status on the head must pass"). EVENT TABLE, why no verdict can change when one of them starts or finishes:
    //   Main red                    workflow_run, completed CI on main only. A workflow_run run belongs to the default
    //                               branch's tip, never a pull request's head, and it cannot be dispatched.
    //   Re-run known flakes         the same trigger, the same reason.
    //   Full red                    workflow_run, completed Full on main only, the same reason.
    //   Full                        push to main (owner ruling A, Dec 13: R1 beside R0) and dispatch; its trigger refuses a dispatch at an
    //                               open pull request's head, and the FULL lane never gates a merge.
    //   Attest PR test results       workflow_run only; its run belongs to the default branch, never the source PR head.
    //   Signed Quality tool         push to main only, no dispatch; every run sits on a main commit,
    //                               never a pull request's head.
    //   Playwright browser cache    the same push-to-main-only trigger, the same reason.
    //   Upload release halt policy  push to main and dispatch; its one job runs only on refs/heads/main, so a dispatch
    //                               on a pull request's branch ends skipped, which the judge counts as passing.
    //   Infra deploy                the same: push to main and dispatch, every job only on refs/heads/main.
    //   CI after review             status only: a status run belongs to the default branch's tip, never a pull request's head;
    //                               it re-runs CI, whose own finish re-judges (merge-rule.yml's workflow_run of CI).
    // None of them posts a commit status or a check by API (no statuses: write or checks: write). A workflow that is not
    // here and not listed in merge-rule.yml fails A_finished_run_of_every_other_workflow_has_the_merge_rule_judge_again.
    static readonly string[] CannotReachAPullRequestHead = ["Attest PR test results", "CI after review", "Full", "Full red", "Infra deploy", "Main red", "Playwright browser cache", "Re-run known flakes", "Signed Quality tool", "Upload release halt policy"];

    // The second set: workflows with no pull_request, pull_request_target or push trigger, only schedule, workflow_call, a
    // workflow_run of CI on main, or workflow_dispatch. Their scheduled and workflow_run runs sit on the default branch's tip,
    // never a pull request's head. The one way onto a head is a person dispatching one by hand on a pull request's branch;
    // for that one case a start or finish no longer re-judges at once, and the verdict catches up at the head's next event
    // or the backstop (the named residual; each of these is an operations job, not a pull request check):
    //   Pages (schedule every 5 min, CI-on-main workflow_run, dispatch), Revert culprit (schedule every 5 min, dispatch),
    //   Ops probe, Flake hunt (daily schedule, dispatch), Update gap, Beta acceptance, ARM64 self-test loop (dispatch only),
    //   Lab nightly and Lab release verification (dispatch / workflow_call; held),
    //   Merge rule sweep (schedule every 15 min, dispatch; it only cancels stuck Merge rule runs, so its runs change no
    //   verdict and a finished one needn't re-judge anything, #2454),
    //   Release feed deploy (dispatch only, main only: it deploys the release feed Worker and judges no pull request).
    //   FULL app preparation (uncalled workflow_call only, main-guarded; never gates a merge).
    //   Attest train provenance (dispatch only, by CI's attest job on a release tag: attests a train behind main's head, #9009).
    //   ab-ci smoke (dispatch only: proves an ab-ci runner's environment by hand, judges no pull request, #4104).
    //   Codex clear lab (dispatch only: presses Clear in a live Codex on a hosted runner, judges no pull request).
    //   Stale PWA alarm (schedule every 4 h and dispatch, on main: reads the served site and main's history, judges no pull request, #4369).
    //   Merge-rule freeze alarm (schedule every 15 min and dispatch, on main: reads merge-rule's own runs, judges no pull request).
    //   Publish pending release (schedule every 5 min, CI-on-main and train/<sha> FULL workflow_run, dispatch: re-runs a deferred publish job of main's, judges no pull
    //   request; docs/app-windows.md, "Spacing").
    //   CI cluster (schedule every 30 min, workflow_run of CI, dispatch: a workflow_run run sits on the default branch's tip
    //   whichever branch CI ran; it only reads and writes its summary, judges no pull request; quality/README.md §5).
    static readonly string[] OnlyOnTheDefaultBranchOrByHand =
    [
        "ab-ci smoke", "ARM64 self-test loop (non-gating)", "Attest train provenance", "Beta acceptance", "CI cluster", "Codex clear lab", "Flake hunt",
        "Lab nightly (held)", "Lab release verification (held)",
        "FULL app preparation", "Merge rule sweep", "Merge-rule freeze alarm", "Ops probe", "Pages", "Publish pending release", "Release feed deploy", "Revert culprit", "Stale PWA alarm", "Update gap",
    ];

    static YamlMappingNode LoadWorkflow(string file)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(file)));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static void RequirePushToMainOnly(YamlMappingNode on)
    {
        Assert.Equal(["push"], on.Children.Keys.Select(k => k.ToString()));
        var push = (YamlMappingNode)on.Children[new YamlScalarNode("push")];
        Assert.Equal(["main"], ((YamlSequenceNode)push.Children[new YamlScalarNode("branches")]).Children.Select(n => n.ToString()));
    }

    // A workflow left out of merge-rule.yml's workflow_run list could still fail after the last
    // evaluation, and its red would never reach merge-rule until the schedule came round.
    [Fact]
    public void A_finished_run_of_every_other_workflow_has_the_merge_rule_judge_again()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var config = MergeRuleConfig.Load(Path.Combine(root, "quality", "merge-rule.yml"));
        var names = Directory.EnumerateFiles(Path.Combine(root, ".github", "workflows"), "*.yml")
            .Where(f => !config.IgnoreWorkflowPaths.Contains(".github/workflows/" + Path.GetFileName(f)))
            .Select(f => LoadWorkflow(f).Children[new YamlScalarNode("name")].ToString())
            .Where(n => !config.IgnoreWorkflows.Contains(n) && !CannotReachAPullRequestHead.Contains(n) && !OnlyOnTheDefaultBranchOrByHand.Contains(n))
            .Order(StringComparer.Ordinal);
        var on = (YamlMappingNode)LoadWorkflow(Path.Combine(root, ".github", "workflows", "merge-rule.yml")).Children[new YamlScalarNode("on")];
        var listed = ((YamlSequenceNode)((YamlMappingNode)on.Children[new YamlScalarNode("workflow_run")])
            .Children[new YamlScalarNode("workflows")]).Children.Select(n => n.ToString()).Order(StringComparer.Ordinal);

        Assert.Equal(names, listed);
    }

    // The Codex clear lab is excluded because it is dispatch only and its one job runs only from the default branch; the
    // shared loop below accepts schedules too and never reads a job's if, so it is held to both here.
    [Fact]
    public void The_codex_clear_lab_is_dispatch_only_and_runs_only_from_the_default_branch()
    {
        var workflow = LoadWorkflow(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "codex-clear-lab.yml"));
        Assert.Equal(["workflow_dispatch"], ((YamlMappingNode)workflow.Children[new YamlScalarNode("on")]).Children.Keys.Select(k => k.ToString()));
        var jobs = (YamlMappingNode)workflow.Children[new YamlScalarNode("jobs")];
        Assert.Equal(["lab"], jobs.Children.Keys.Select(k => k.ToString()));
        Assert.Equal("github.ref == format('refs/heads/{0}', github.event.repository.default_branch)",
            ((YamlMappingNode)jobs.Children[new YamlScalarNode("lab")]).Children[new YamlScalarNode("if")].ToString());
    }

    // The exclusions above hold only while each of those workflows still cannot reach a pull request's head.
    [Fact]
    public void The_workflows_left_out_of_the_list_still_cannot_put_a_check_on_a_pull_request_head()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var byName = Directory.EnumerateFiles(Path.Combine(root, ".github", "workflows"), "*.yml")
            .ToDictionary(f => LoadWorkflow(f).Children[new YamlScalarNode("name")].ToString(), f => f);
        foreach (var name in CannotReachAPullRequestHead)
        {
            Assert.True(byName.TryGetValue(name, out var file), $"{name} no longer exists: remove it from the exclusions");
            var workflow = LoadWorkflow(file!);
            var on = (YamlMappingNode)workflow.Children[new YamlScalarNode("on")];
            var triggers = on.Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal).ToArray();
            if (name is "Upload release halt policy" or "Infra deploy")
            {
                Assert.All(triggers, t => Assert.Contains(t, new[] { "push", "workflow_dispatch" }));
                var push = (YamlMappingNode)on.Children[new YamlScalarNode("push")];
                Assert.Equal(["main"], ((YamlSequenceNode)push.Children[new YamlScalarNode("branches")]).Children.Select(n => n.ToString()));
                var jobs = (YamlMappingNode)workflow.Children[new YamlScalarNode("jobs")];
                Assert.All(jobs.Children.Values.Cast<YamlMappingNode>(),
                    job => Assert.Contains("refs/heads/main", job.Children[new YamlScalarNode("if")].ToString(), StringComparison.Ordinal));
            }
            else if (name is "Signed Quality tool" or "Playwright browser cache")
            {
                RequirePushToMainOnly(on);
            }
            else if (name == "Full")
            {
                // R1 runs for each push to main (owner ruling A, Dec 13), and by hand only where its trigger refuses an open pull request's head.
                Assert.All(triggers, t => Assert.Contains(t, new[] { "push", "workflow_dispatch" }));
                var push = (YamlMappingNode)on.Children[new YamlScalarNode("push")];
                Assert.Equal(["branches"], push.Children.Keys.Select(k => k.ToString()));
                Assert.Equal(["main"], ((YamlSequenceNode)push.Children[new YamlScalarNode("branches")]).Children.Select(n => n.ToString()));
                Assert.Contains("is an open pull request's head", File.ReadAllText(file!), StringComparison.Ordinal);
            }
            else if (name == "CI after review")
            {
                Assert.Equal(["status", "workflow_run"], triggers);
                Assert.Equal(["CI"], ((YamlSequenceNode)((YamlMappingNode)on.Children[new YamlScalarNode("workflow_run")]).Children[new YamlScalarNode("workflows")]).Children.Select(n => n.ToString()));
            }
            else
            {
                Assert.Equal(["workflow_run"], triggers);
            }
            Assert.DoesNotMatch(@"(statuses|checks):\s*write", File.ReadAllText(file!));
        }
        foreach (var name in OnlyOnTheDefaultBranchOrByHand)
        {
            Assert.True(byName.TryGetValue(name, out var file), $"{name} no longer exists: remove it from the exclusions");
            var on = (YamlMappingNode)LoadWorkflow(file!).Children[new YamlScalarNode("on")];
            var triggers = on.Children.Keys.Select(k => k.ToString()).ToArray();
            // No trigger that runs on a pull request's head; workflow_run only for CI finishing on main.
            Assert.All(triggers, t => Assert.Contains(t, new[] { "schedule", "workflow_dispatch", "workflow_call", "workflow_run" }));
            // CI cluster wakes on CI finishing on any branch; a workflow_run run still sits on the default branch's tip.
            if (name != "CI cluster" && on.Children.TryGetValue(new YamlScalarNode("workflow_run"), out var run))
            {
                var branches = ((YamlSequenceNode)((YamlMappingNode)run).Children[new YamlScalarNode("branches")]).Children.Select(n => n.ToString());
                // publish-pending also wakes on the train's FULL run by hand on train/<sha>, a ref it makes at a main commit; its job
                // takes only push runs and workflow_dispatch runs there (#9170).
                Assert.Equal(name == "Publish pending release" ? ["main", "train/**"] : ["main"], branches);
            }
            Assert.DoesNotMatch(@"(statuses|checks):\s*write", File.ReadAllText(file!));
        }
    }

    [Theory]
    [InlineData("quality-tool.yml")]
    [InlineData("playwright-browser-cache.yml")]
    public void The_main_push_only_exclusion_rejects_an_unguarded_dispatch(string workflow)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var on = (YamlMappingNode)LoadWorkflow(Path.Combine(root, ".github", "workflows", workflow)).Children[new YamlScalarNode("on")];
        RequirePushToMainOnly(on);

        on.Add("workflow_dispatch", new YamlMappingNode());

        Assert.Throws<Xunit.Sdk.EqualException>(() => RequirePushToMainOnly(on));
    }

    [Fact]
    // Completions, and starts only so CI starting on main can sweep (the evaluate job's if admits no other start, #6326).
    // GitHub refuses this workflow a push trigger: every push run ended in startup_failure and main's generation went
    // unrecorded until the cron sweep (#9909).
    public void Only_completed_and_requested_workflow_runs_dispatch_and_other_events_fail_the_pin()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        foreach (var types in new[] { "completed", "requested", "in_progress, completed", "completed, requested, in_progress" })
            Assert.ThrowsAny<Exception>(() => RequirePinnedTriggers($"on:\n  workflow_run:\n    types: [{types}]\n"));
        Assert.ThrowsAny<Exception>(() => RequirePinnedTriggers("on:\n  workflow_run:\n    types: [completed, requested]\n  push:\n    branches: [main]\n"));
        RequirePinnedTriggers(File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule.yml")));

        static void RequirePinnedTriggers(string yaml)
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            var on = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("on")];
            var trigger = (YamlMappingNode)on.Children[new YamlScalarNode("workflow_run")];
            var types = ((YamlSequenceNode)trigger.Children[new YamlScalarNode("types")]).Children.Select(n => n.ToString());

            Assert.Equal(["completed", "requested"], types);
            Assert.False(on.Children.ContainsKey(new YamlScalarNode("push")), "GitHub refuses merge-rule.yml a push trigger (#9909)");
        }
    }

    [Fact]
    public void A_completed_workflow_still_rejects_a_failing_non_receipt_status()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule.yml"))));
        var workflow = (YamlMappingNode)stream.Documents[0].RootNode;
        var on = (YamlMappingNode)workflow.Children[new YamlScalarNode("on")];
        var trigger = (YamlMappingNode)on.Children[new YamlScalarNode("workflow_run")];
        Assert.Contains(new YamlScalarNode("completed"), ((YamlSequenceNode)trigger.Children[new YamlScalarNode("types")]).Children);
        var job = (YamlMappingNode)((YamlMappingNode)workflow.Children[new YamlScalarNode("jobs")]).Children[new YamlScalarNode("evaluate")];
        var condition = ((YamlScalarNode)job.Children[new YamlScalarNode("if")]).Value!;
        Assert.True(IfExpression.Evaluate(condition, new Dictionary<string, string?>
        {
            ["github.event_name"] = "workflow_run",
            ["github.event.action"] = "completed",
            ["github.event.workflow_run.head_branch"] = "quality/change",
        }));
        var github = new FakeGitHub(GraphQLPullRequest(Head, extraStatuses:
        [
            new { context = "external-policy", state = "FAILURE", description = "Policy failed", createdAt = "2026-11-03T20:01:00Z", creator = new { login = "external-app" } },
        ])) { RespectLightQueries = false };
        var config = WriteConfig();
        try
        {
            Assert.Equal(0, MergeRuleCommand.Run(["--sha", Head, "--config", config, "--post"], new StringWriter(), github, OnMain));

            Assert.Equal($"{Head} failure merge-rule Check external-policy ended failure on abcdef0 ", Assert.Single(github.Posted));
        }
        finally
        {
            File.Delete(config);
        }
    }

    // The native Apple client (#260, #548) holds a transport, keys, signed commands and trust.
    [Theory]
    [InlineData("apple/Sources/AgentBridgeCore/NoiseChannel.swift")]
    [InlineData("apple/State/Keychain.swift")]
    [InlineData("apple/Apps/iOS/SignIn.swift")]
    [InlineData("apple/project.yml")]
    [InlineData("apple/Package.swift")]
    [InlineData("apple/scripts/build.sh")]
    public void An_apple_client_change_needs_the_independent_review(string path)
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));

        var verdict = MergeRule.Evaluate(config, MainGreen, Pr([path]))!;

        Assert.Equal(("failure", $"Needs an independent review of abcdef0: it touches {path}"), (verdict.State, verdict.Description));
    }

    // The workflow posts merge-rule only with the App's token, from the environment only main can
    // deploy from, and skips the status events its own posts start.
    [Fact]
    public void The_merge_rule_workflow_posts_with_the_apps_token_from_mains_environment_and_ignores_its_own_posts()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule.yml"))));
        var job = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)
            .Children[new YamlScalarNode("jobs")]).Children[new YamlScalarNode("evaluate")];
        string Scalar(YamlMappingNode node, string key) => ((YamlScalarNode)node.Children[new YamlScalarNode(key)]).Value!;
        var permissions = (YamlMappingNode)job.Children[new YamlScalarNode("permissions")];
        var steps = ((YamlSequenceNode)job.Children[new YamlScalarNode("steps")]).Cast<YamlMappingNode>().ToList();
        var mint = steps.Single(s => s.Children.ContainsKey(new YamlScalarNode("uses"))
            && Scalar(s, "uses").StartsWith("actions/create-github-app-token@", StringComparison.Ordinal));
        var judge = steps.Single(s => s.Children.ContainsKey(new YamlScalarNode("name")) && Scalar(s, "name") == "Judge and post merge-rule");
        var env = (YamlMappingNode)judge.Children[new YamlScalarNode("env")];

        Assert.Equal("merge-rule", Scalar(job, "environment"));
        Assert.Equal("read", Scalar(permissions, "statuses"));
        Assert.Matches("^actions/create-github-app-token@[0-9a-f]{40} ?", Scalar(mint, "uses"));
        Assert.Equal("${{ steps." + Scalar(mint, "id") + ".outputs.token }}", Scalar(env, "MERGE_RULE_POST_TOKEN"));
        Assert.True(steps.IndexOf(mint) < steps.IndexOf(judge));
        Assert.Contains("github.event.context != 'merge-rule'", Scalar(job, "if"));
        Assert.Equal("agent-bridge-merge-rule", MergeRuleConfig.Load(Path.Combine(root, "quality", "merge-rule.yml")).StatusPoster);
    }

    // FLEET_MERGERULE=off must put back the wait, the build and the one shared group; the fast path
    // (cached evaluator, scoped judging) is only for when it isn't off.
    [Fact]
    public void The_merge_rule_workflows_kill_switch_restores_the_wait_the_build_and_the_single_group()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule.yml"))));
        var job = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)
            .Children[new YamlScalarNode("jobs")]).Children[new YamlScalarNode("evaluate")];
        string Scalar(YamlMappingNode node, string key) => ((YamlScalarNode)node.Children[new YamlScalarNode(key)]).Value!;
        var steps = ((YamlSequenceNode)job.Children[new YamlScalarNode("steps")]).Cast<YamlMappingNode>().ToList();
        YamlMappingNode Step(string name) => steps.Single(s => s.Children.ContainsKey(new YamlScalarNode("name")) && Scalar(s, "name") == name);
        var concurrency = (YamlMappingNode)job.Children[new YamlScalarNode("concurrency")];

        // Off, every writer, scoped or not, takes the one global group again.
        var group = Scalar(concurrency, "group").Trim();
        Assert.Contains("format('merge-rule-head-{0}'", group, StringComparison.Ordinal);
        Assert.Equal("merge-rule-writer-v2", IfExpression.Value(group[3..^2], new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["vars.FLEET_MERGERULE"] = "off", ["github.event_name"] = "pull_request_target", ["github.event.pull_request.head.sha"] = Head,
            ["github.repository"] = "danswett/agent-bridge",
        }));
        Assert.Equal("false", Scalar(concurrency, "cancel-in-progress"));
        Assert.Contains("vars.FLEET_MERGERULE == 'off'", Scalar(Step("Let a burst of events settle"), "if"), StringComparison.Ordinal);
        Assert.Contains("vars.FLEET_MERGERULE != 'off'", Scalar(Step("Restore main's built evaluator"), "if"), StringComparison.Ordinal);
        Assert.Contains("vars.FLEET_MERGERULE == 'off'", Scalar(Step("Build main's evaluator"), "if"), StringComparison.Ordinal);
        Assert.Contains("FAST: ${{ vars.FLEET_MERGERULE != 'off' }}", File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule.yml")), StringComparison.Ordinal);
    }

    // A sweep displaced by a scoped run for another head must not leave a stale success: while
    // main is red, any scoped run judges every open pull request and posts failure on each.
    [Theory]
    [InlineData("--sha")]
    [InlineData("--pr")]
    public void A_scoped_run_while_main_is_red_replaces_every_stale_success(string scope)
    {
        const string Success = "Copilot reviewed abcdef0; every check passed; independent review on file";
        var a = GraphQLPullRequest(Head, mergeRule: ("success", Success), number: 42);
        var b = GraphQLPullRequest(Older, mergeRule: ("success", Success), number: 7);
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            mainRuns: MainRuns((5, "completed", "failure", 1), (4, "completed", "success", 1)));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run([scope, scope == "--sha" ? Head : "42", "--config", config, "--post"], output, github, OnMain);

            Assert.Equal(2, github.Posted.Count);
            Assert.All(github.Posted, p => Assert.Contains(" failure merge-rule Main is red", p, StringComparison.Ordinal));
            Assert.Contains(github.Posted, p => p.StartsWith(Head, StringComparison.Ordinal));
            Assert.Contains(github.Posted, p => p.StartsWith(Older, StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void A_scoped_run_while_main_is_green_judges_only_its_own_head()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--sha", Head, "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Single(github.Posted);
            Assert.StartsWith(Head, github.Posted[0], StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(config);
        }
    }
    // A scoped run (a status, a check suite, a workflow run, a pull request's own event) reads the
    // open list only to find the pull requests on its head, so it asks for the light list: a number
    // and a head per pull request, a hundred to a page, and reads in full only those on the head.
    // The sweep and a red main judge every open pull request, so they read each in full.
    [Theory]
    [InlineData("--sha")]
    [InlineData("--pr")]
    public void A_scoped_run_while_main_is_green_asks_for_the_light_open_list_and_reads_only_its_own_head(string scope)
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run([scope, scope == "--sha" ? Head : "42", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Single(github.Posted);
            Assert.StartsWith(Head, github.Posted[0], StringComparison.Ordinal);
            var lists = github.Queries.Where(q => q.Contains("pullRequests(", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(lists);
            Assert.All(lists, q =>
            {
                Assert.Contains("headRefOid", q, StringComparison.Ordinal);
                Assert.Contains("first: 100", q, StringComparison.Ordinal);
                Assert.DoesNotContain("reviews(", q, StringComparison.Ordinal);
                Assert.DoesNotContain("labels(", q, StringComparison.Ordinal);
                Assert.DoesNotContain("status {", q, StringComparison.Ordinal);
            });
            Assert.DoesNotContain(7, github.NumbersRead);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Theory]
    [InlineData("--sha")]
    [InlineData("--pr")]
    public void A_scoped_run_reads_each_other_open_pull_request_on_its_head_and_posts_the_worst_verdict(string scope)
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var held = GraphQLPullRequest(Head, labels: ["hold"], number: 7);
        var elsewhere = GraphQLPullRequest(Older, number: 9);
        var github = new FakeGitHub(a, listed: [held, a, elsewhere], byNumber: new Dictionary<int, string> { [42] = a, [7] = held, [9] = elsewhere });
        var config = WriteConfig();
        try
        {
            var shown = new StringWriter();
            MergeRuleCommand.Run([scope, scope == "--sha" ? Head : "42", "--config", config, "--post"], shown, github, OnMain);

            Assert.Equal([$"{Head} failure merge-rule #7: Held by the label 'hold' "], github.Posted);
            Assert.Contains(7, github.NumbersRead);
            Assert.DoesNotContain(9, github.NumbersRead);
            Assert.Contains("2 pull requests share", shown.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void A_scoped_run_for_a_head_no_open_pull_request_has_says_so_and_reads_none_in_full()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var github = new FakeGitHub(a, listed: [a]);
        var config = WriteConfig();
        try
        {
            var shown = new StringWriter();
            MergeRuleCommand.Run(["--sha", Older, "--config", config, "--post"], shown, github, OnMain);

            Assert.Empty(github.Posted);
            Assert.Contains($"No open pull request into main has head {Older}", shown.ToString(), StringComparison.Ordinal);
            Assert.Empty(github.NumbersRead);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Theory]
    [InlineData("--all")]
    [InlineData("--sha")]
    [InlineData("--pr")]
    public void The_sweep_and_any_run_while_main_is_red_still_read_every_open_pull_request_in_full(string scope)
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            mainRuns: MainRuns((5, "completed", "failure", 1), (4, "completed", "success", 1)));
        var config = WriteConfig();
        try
        {
            string[] scoped = scope == "--all" ? ["--all"] : [scope, scope == "--sha" ? Head : "42"];
            MergeRuleCommand.Run([.. scoped, "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Contains(github.Queries, q => q.Contains("pullRequests(", StringComparison.Ordinal) && q.Contains("reviews(", StringComparison.Ordinal));
            Assert.Equal(2, github.Posted.Count);
        }
        finally
        {
            File.Delete(config);
        }
    }
    [Theory]
    [InlineData("--force-sweep", "--force-sweep requires --coalesce.")]
    [InlineData("--coalesce", "--coalesce requires --post")]
    public void Invalid_coalescing_modes_are_rejected_before_any_GitHub_read_or_post(string flag, string message)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head));
        var config = WriteConfig();
        try
        {
            var error = Assert.Throws<ArgumentException>(() => MergeRuleCommand.Run(["--all", flag, "--config", config], new StringWriter(), github, OnMain));
            Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
            Assert.Empty(github.RestPaths);
            Assert.Empty(github.Posted);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_two_PR_sweep_reports_all_API_calls_once_and_resets_for_the_next_run()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b });
        var config = WriteConfig();
        try
        {
            for (var run = 0; run < 2; run++)
            {
                var before = github.Queries.Count + github.RestPaths.Count + github.Posted.Count + github.Checkpoints.Count;
                var output = new StringWriter();
                Assert.Equal(0, MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain));
                var calls = github.Queries.Count + github.RestPaths.Count + github.Posted.Count + github.Checkpoints.Count - before;
                // Includes the marker read and main_green at the main run's commit (read, then retried once: the fake has no file there);
                // pending and completion share one SHA checkpoint snapshot.
                Assert.Equal(run == 0 ? 29 : 27, calls);
                Assert.Contains($"GitHub API calls: {calls}.", output.ToString(), StringComparison.Ordinal);
                Assert.Single(output.ToString().Split('\n'), line => line.StartsWith("GitHub API calls:", StringComparison.Ordinal));
                Assert.Equal(2 * (run + 1), github.Posted.Count);
                Assert.All(github.Posted, post => Assert.Contains(" success merge-rule ", post, StringComparison.Ordinal));
            }
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_coalesced_sweep_reports_its_own_calls_without_posting_again()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head));
        var config = WriteConfig();
        try
        {
            string[] args = ["--all", "--config", config, "--post", "--coalesce"];
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            var output = new StringWriter();
            var before = github.Queries.Count + github.RestPaths.Count + github.Posted.Count + github.Checkpoints.Count;
            Assert.Equal(0, MergeRuleCommand.Run(args, output, github, OnMain));
            var calls = github.Queries.Count + github.RestPaths.Count + github.Posted.Count + github.Checkpoints.Count - before;
            Assert.Equal(7, calls);
            Assert.Contains("duplicate sweep coalesced", output.ToString(), StringComparison.Ordinal);
            Assert.Contains($"GitHub API calls: {calls}.", output.ToString(), StringComparison.Ordinal);
            Assert.Single(github.Posted);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_refused_sweep_reports_zero_API_calls()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            Assert.Equal(2, MergeRuleCommand.Run(["--all", "--config", config], output, github,
                _ => new(Head, MainCommit, Dirty: false)));
            Assert.Contains("GitHub API calls: 0.", output.ToString(), StringComparison.Ordinal);
            Assert.Empty(github.Queries);
            Assert.Empty(github.RestPaths);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_sweep_with_an_unreadable_main_reports_its_failed_API_calls()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            beforeRest: _ => throw new InvalidOperationException("main unreadable"));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            Assert.Equal(1, MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain));
            // Unreadable checkpoint budgets cannot safely consume another status slot.
            Assert.Equal("GitHub API calls: 8.", Assert.Single(output.ToString().Split('\n'),
                line => line.StartsWith("GitHub API calls:", StringComparison.Ordinal)).Trim());
            Assert.Contains(" error merge-rule ", Assert.Single(github.Posted, p => p.StartsWith(Head, StringComparison.Ordinal)), StringComparison.Ordinal);
            Assert.DoesNotContain(github.Posted, p => !p.StartsWith(Head, StringComparison.Ordinal));
            Assert.Contains("sweep marker not posted", output.ToString(), StringComparison.Ordinal);
            Assert.Empty(github.Checkpoints);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void Duplicate_red_main_events_share_a_generation_but_each_scoped_head_is_still_judged()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            mainRuns: MainRuns((5, "completed", "failure", 1)));
        var config = WriteConfig();
        try
        {
            string[] args = ["--sha", Head, "--config", config, "--post", "--coalesce"];
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.Equal(2, github.Posted.Count);
            github.Posted.Clear();
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.StartsWith($"{Head} failure merge-rule Main is red", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Equal(0, MergeRuleCommand.Run(["--all", "--config", config, "--post", "--coalesce"], new StringWriter(), github, OnMain));
            Assert.Single(github.Posted);
            Assert.Equal(0, MergeRuleCommand.Run(["--all", "--config", config, "--post", "--coalesce", "--force-sweep"], new StringWriter(), github, OnMain));
            Assert.Equal(3, github.Posted.Count);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("pending", "github-actions[bot]")]
    [InlineData("success", "impostor")]
    [InlineData("success", "github-actions[bot]")]
    public void Interrupted_forged_or_old_generation_checkpoints_cannot_suppress_recovery(string state, string creator)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head));
        var config = WriteConfig();
        try
        {
            string[] args = ["--all", "--config", config, "--post", "--coalesce"];
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            var marker = github.Checkpoints.Last();
            github.Checkpoints.Add((MainCommit, state, state == "success" && creator == "github-actions[bot]" ? "old" : marker.Generation));
            github.CheckpointPoster = creator;
            github.Posted.Clear();
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.Single(github.Posted);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void The_next_scoped_writer_promotes_recovery_and_gives_its_own_shared_head_a_turn_first()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var held = GraphQLPullRequest(Head, number: 8, labels: ["hold"]);
        var b = GraphQLPullRequest(Older, number: 7);
        var github = new FakeGitHub(a, listed: [b, a, held],
            byNumber: new Dictionary<int, string> { [42] = a, [8] = held, [7] = b },
            mainRuns: MainRuns((5, "completed", "failure", 1)));
        var config = WriteConfig();
        try
        {
            string[] args = ["--pr", "42", "--config", config, "--post", "--coalesce"];
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            github.CurrentRuns = MainRuns((5, "completed", "success", 2));
            github.Posted.Clear();
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.Equal(2, github.Posted.Count);
            Assert.StartsWith($"{Head} failure merge-rule #8: Held", github.Posted[0], StringComparison.Ordinal);
            Assert.StartsWith($"{Older} success merge-rule ", github.Posted[1], StringComparison.Ordinal);
            Assert.Equal(1, github.MaxConcurrentPosts);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Main_recovery_during_a_sweep_probes_between_heads_before_checkpointing(bool backstop)
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        FakeGitHub? github = null;
        var recovered = false;
        var at = DateTimeOffset.Parse("2026-12-02T10:00:00Z");
        github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            mainRuns: MainRuns((5, "completed", "failure", 1)), onPost: sha =>
            {
                if (sha != Head || recovered) return;
                recovered = true;
                github!.CurrentRuns = MainRuns((5, "completed", "success", 2));
                at = at.AddSeconds(20);
            });
        var config = WriteConfig();
        try
        {
            string[] force = backstop ? ["--force-sweep"] : [];
            var output = new StringWriter();
            Assert.Equal(0, MergeRuleCommand.Run(["--sha", Head, "--config", config, "--post", "--coalesce", .. force], output, github, OnMain, utcNow: () => at));
            var calls = github.Queries.Count + github.RestPaths.Count + github.Posted.Count + github.Checkpoints.Count;
            Assert.Contains($"GitHub API calls: {calls}.", output.ToString(), StringComparison.Ordinal);
            Assert.Single(output.ToString().Split('\n'), line => line.StartsWith("GitHub API calls:", StringComparison.Ordinal));
            Assert.Contains(github.Posted, p => p.StartsWith($"{Head} success merge-rule ", StringComparison.Ordinal));
            Assert.Contains(github.Posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
            Assert.DoesNotContain(github.Posted, p => p.StartsWith($"{Older} failure merge-rule ", StringComparison.Ordinal));
            Assert.Equal("success", github.Checkpoints.Last().State);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void Coalesced_recovery_preserves_failed_checkpoint_invalidation_safety(int failPost)
    {
        var checkpoint = 0;
        var github = new FakeGitHub(GraphQLPullRequest(Head), onPost: sha =>
        {
            if (sha == MainCommit && checkpoint++ == failPost) throw new InvalidOperationException("checkpoint unavailable");
        }, beforeRest: path =>
        {
            if (failPost == -1 && path.Contains($"/commits/{MainCommit}/statuses", StringComparison.Ordinal))
                throw new JsonException("checkpoint unreadable");
        });
        var config = WriteConfig();
        try
        {
            Assert.Equal(1, MergeRuleCommand.Run(["--sha", Head, "--config", config, "--post", "--coalesce"], new StringWriter(), github, OnMain));
            Assert.Equal(failPost == 1, github.Posted.Any(p => p.Contains(" success merge-rule ", StringComparison.Ordinal)));
            Assert.DoesNotContain(github.Checkpoints, c => c.State == "success");
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_shared_head_that_splits_during_revalidation_is_drained_again_without_stale_success()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Head, number: 7);
        var moved = GraphQLPullRequest(Older, number: 7, labels: ["hold"]);
        var current = new Dictionary<int, string> { [42] = a, [7] = b };
        FakeGitHub? github = null;
        github = new FakeGitHub(a, listed: [a, b], byNumber: current, beforeRest: path =>
        {
            if (!path.Contains("/compare/", StringComparison.Ordinal)) return;
            current[7] = moved;
            github!.CurrentListed = [a, moved];
        });
        var config = WriteConfig();
        try
        {
            Assert.Equal(0, MergeRuleCommand.Run(["--sha", Head, "--config", config, "--post", "--coalesce"], new StringWriter(), github, OnMain));
            Assert.Contains(github.Posted, p => p.StartsWith($"{Older} failure merge-rule Held", StringComparison.Ordinal));
            Assert.DoesNotContain(github.Posted, p => p.StartsWith($"{Older} success merge-rule ", StringComparison.Ordinal));
            Assert.Equal("success", github.Checkpoints.Last().State);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_fork_main_workflow_event_selects_its_head_instead_of_a_duplicate_sweep()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        var job = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"])["evaluate"];
        var step = ((YamlSequenceNode)job["steps"]).Cast<YamlMappingNode>().Single(s => s.Children.TryGetValue("name", out var n) && n.ToString() == "Judge and post merge-rule");
        Assert.Equal("${{ github.event.workflow_run.head_repository.full_name }}", ((YamlMappingNode)step["env"])["RUN_REPOSITORY"].ToString());
        var script = step["run"].ToString();
        var start = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe") : "bash") { RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script[..script.IndexOf("echo \"Judging:", StringComparison.Ordinal)] + "printf '%s\\n' \"${scope[@]}\" \"${coalescing[@]}\"");
        foreach (var (key, value) in new Dictionary<string, string> { ["FAST"] = "true", ["EVENT"] = "workflow_run",
            ["RUN_BRANCH"] = "main", ["RUN_REPOSITORY"] = "someone/fork", ["GITHUB_REPOSITORY"] = "danswett/agent-bridge", ["RUN_SHA"] = Head,
            ["LOCKED_HEAD"] = Head })
            start.Environment[key] = value;
        using var process = System.Diagnostics.Process.Start(start)!;
        var args = process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.Equal(["--sha", Head, "--coalesce", "--head-lock"], args);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void An_old_completed_generation_is_invalidated_on_main_before_any_success(bool nonMain, bool failInvalidation)
    {
        FakeGitHub? github = null;
        var fail = false;
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7, labels: ["hold"]);
        var red = MainRuns((5, "completed", "failure", 1));
        github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            mainRuns: red, onPost: sha =>
            {
                if (sha == MainCommit && fail) throw new InvalidOperationException("checkpoint unavailable");
                if (sha == Head && github!.CurrentRuns != red)
                    Assert.Equal("pending", github.Checkpoints.Last().State);
            });
        var config = WriteConfig();
        try
        {
            string[] args = ["--all", "--config", config, "--post", .. nonMain ? new[] { "--allow-non-main" } : []];
            MergeRuleCommand.CheckoutFacts Checkout(string _) => new(nonMain ? Older : MainCommit, MainCommit, false);
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, Checkout));
            Assert.Equal("success", github.Checkpoints.Last().State);
            github.Posted.Clear();
            github.CurrentRuns = MainRuns((5, "completed", "success", 2));
            fail = failInvalidation;
            Assert.Equal(fail ? 1 : 0, MergeRuleCommand.Run(args, new StringWriter(), github, Checkout));
            Assert.Equal(fail ? 0 : 1, github.Posted.Count(p => p.Contains(" success merge-rule ", StringComparison.Ordinal)));
            Assert.Contains(github.Posted, p => p.StartsWith($"{Older} failure merge-rule Held", StringComparison.Ordinal));
            Assert.All(github.Checkpoints, c => Assert.Equal(MainCommit, c.Sha));
            github.Posted.Clear();
            fail = false;
            github.CurrentRuns = red;
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, Checkout));
            Assert.Equal(2, github.Posted.Count(p => p.Contains(" failure merge-rule ", StringComparison.Ordinal)));
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void An_unchanged_drain_uses_no_status_slots_after_the_last_pending_success_pair()
    {
        var used = 998;
        var pr = GraphQLPullRequest(Head);
        var current = new Dictionary<int, string> { [42] = pr };
        var github = new FakeGitHub(pr, byNumber: current, onPost: sha =>
        {
            if (sha == MainCommit && used++ >= 1000) throw new InvalidOperationException("status limit");
            if (sha == Head) current[42] = GraphQLPullRequest(Head, mergeRule:
                ("success", "Copilot reviewed abcdef0; every check passed; independent review on file"));
        });
        var config = WriteConfig();
        try
        {
            string[] args = ["--all", "--config", config, "--post"];
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.Equal(1000, used);
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.Equal(1000, used);
            Assert.Single(github.Posted);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void A_failed_checkpoint_read_or_post_withholds_success_until_invalidation_is_durable(int failPost)
    {
        var checkpoint = 0;
        var github = new FakeGitHub(GraphQLPullRequest(Head), onPost: sha =>
        {
            if (sha == MainCommit && checkpoint++ == failPost) throw new InvalidOperationException("checkpoint unavailable");
        }, beforeRest: path =>
        {
            if (failPost == -1 && path.Contains($"/commits/{MainCommit}/statuses", StringComparison.Ordinal))
                throw new JsonException("checkpoint unreadable");
        });
        var config = WriteConfig();
        try
        {
            Assert.Equal(1, MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain));
            Assert.Equal(failPost == 1, github.Posted.Any(p => p.Contains(" success merge-rule ", StringComparison.Ordinal)));
            Assert.DoesNotContain(github.Checkpoints, c => c.State == "success");
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Main_changing_after_assessment_never_posts_the_old_generation_s_success(bool scoped)
    {
        FakeGitHub? github = null;
        github = new FakeGitHub(GraphQLPullRequest(Head), beforeRest: path =>
        {
            if (path.Contains("/compare/", StringComparison.Ordinal))
                github!.CurrentRuns = MainRuns((5, "completed", "failure", 1));
        });
        var config = WriteConfig();
        try
        {
            string[] scope = scoped ? ["--sha", Head] : ["--all"];
            Assert.Equal(0, MergeRuleCommand.Run([.. scope, "--config", config, "--post"], new StringWriter(), github, OnMain));
            Assert.DoesNotContain(github.Posted, p => p.Contains(" success merge-rule ", StringComparison.Ordinal));
            Assert.Contains(github.Posted, p => p.StartsWith($"{Head} failure merge-rule Main is red", StringComparison.Ordinal));
            Assert.Equal(scoped ? ["pending", "success"] : ["pending", "pending", "success"], github.Checkpoints.Select(c => c.State));
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_hold_added_during_the_main_probe_blocks_a_shared_heads_success(bool initiallyHeld) =>
        ChangedPrDuringMainProbe(failedReceipt: false, initiallyHeld);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_receipt_failed_during_the_main_probe_blocks_a_shared_heads_success(bool initiallyHeld) =>
        ChangedPrDuringMainProbe(failedReceipt: true, initiallyHeld);

    static void ChangedPrDuringMainProbe(bool failedReceipt, bool initiallyHeld)
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Head, number: 7, labels: initiallyHeld ? ["hold"] : []);
        var changed = failedReceipt
            ? GraphQLPullRequest(Head, number: 7, extraStatuses: [new { context = "independent-review", state = "FAILURE",
                description = "review failed", createdAt = "2026-11-03T20:02:00Z", creator = new { login = "danswett" } }])
            : GraphQLPullRequest(Head, number: 7, labels: ["hold"]);
        var prs = new Dictionary<int, string> { [42] = a, [7] = GraphQLPullRequest(Head, number: 7) };
        var probes = 0;
        var github = new FakeGitHub(a, listed: [a, b], byNumber: prs, beforeRest: path =>
        {
            if (path.Contains("/actions/workflows/", StringComparison.Ordinal) && ++probes == 2) prs[7] = changed;
        });
        var config = WriteConfig();
        try
        {
            Assert.Equal(0, MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain));
            Assert.True(probes >= 2);
            Assert.Contains($"{Head} failure merge-rule #7:", Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void Changed_main_still_restarts_and_revokes_heads_after_an_earlier_post_failed()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        using var release = new ManualResetEventSlim(false);
        var failed = false;
        FakeGitHub? github = null;
        github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            beforeRest: path =>
            {
                if (path.Contains("/compare/", StringComparison.Ordinal) && path.EndsWith(Older, StringComparison.Ordinal))
                    Assert.True(release.Wait(TimeSpan.FromSeconds(20)));
            }, onPost: sha =>
            {
                if (sha != Head || failed) return;
                failed = true;
                github!.CurrentRuns = MainRuns((5, "completed", "failure", 1));
                release.Set();
                throw new InvalidOperationException("head post unavailable");
            });
        var config = WriteConfig();
        try
        {
            Assert.Equal(1, MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain));
            Assert.Equal(2, github.Posted.Count(p => p.Contains(" failure merge-rule Main is red", StringComparison.Ordinal)));
            Assert.DoesNotContain(github.Posted, p => p.Contains(" success merge-rule ", StringComparison.Ordinal));
        }
        finally { release.Set(); File.Delete(config); }
    }

    [Fact]
    public void The_completion_probe_revokes_an_earlier_success_even_when_the_last_post_failed()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        using var release = new ManualResetEventSlim(false);
        var failed = false;
        FakeGitHub? github = null;
        github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            beforeRest: path =>
            {
                if (path.Contains("/compare/", StringComparison.Ordinal) && path.EndsWith(Older, StringComparison.Ordinal))
                    Assert.True(release.Wait(TimeSpan.FromSeconds(20)));
            }, onPost: sha =>
            {
                if (sha == Head) release.Set();
                if (sha != Older || failed) return;
                failed = true;
                github!.CurrentRuns = MainRuns((5, "completed", "failure", 1));
                throw new InvalidOperationException("last head post unavailable");
            });
        var config = WriteConfig();
        try
        {
            Assert.Equal(1, MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain));
            Assert.Contains(github.Posted, p => p.StartsWith($"{Head} success merge-rule ", StringComparison.Ordinal));
            Assert.Equal(2, github.Posted.Count(p => p.Contains(" failure merge-rule Main is red", StringComparison.Ordinal)));
            Assert.Equal("success", github.Checkpoints.Last().State);
        }
        finally { release.Set(); File.Delete(config); }
    }

    [Theory]
    [InlineData("--sha", Head)]
    [InlineData("--pr", "42")]
    public void A_widened_scoped_pass_keeps_draining_every_head_after_main_recovers(string scope, string value)
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        FakeGitHub? github = null;
        github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            mainRuns: MainRuns((5, "completed", "failure", 1)), onPost: sha =>
            {
                if (sha != MainCommit) github!.CurrentRuns = MainRuns((5, "completed", "success", 2));
            });
        var config = WriteConfig();
        try
        {
            Assert.Equal(0, MergeRuleCommand.Run([scope, value, "--config", config, "--post"], new StringWriter(), github, OnMain));
            Assert.Equal(2, github.Posted.Count(p => p.Contains(" failure merge-rule Main is red", StringComparison.Ordinal)));
            Assert.Equal(2, github.Posted.Count(p => p.Contains(" success merge-rule ", StringComparison.Ordinal)));
            Assert.Equal(["pending", "pending", "success"], github.Checkpoints.Select(c => c.State));
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void Only_gate_relevant_changes_invalidate_the_completed_generation()
    {
        var folder = Fixture.ScratchFolder();
        var config = Path.Combine(folder, "merge-rule.yml");
        File.Move(WriteConfig(), config);
        File.WriteAllText(Path.Combine(folder, "catalog.yml"), TierCatalog);
        string Jobs(bool done, string light = "success") => JsonSerializer.Serialize(new { total_count = 6, jobs =
            new[] { "plan", "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)", "publish" }.Select((name, id) => new
            {
                id, name, status = !done && (name == "app (win-arm64)" || name == "publish") ? "in_progress" : "completed",
                conclusion = name == "light" ? light : !done && (name == "app (win-arm64)" || name == "publish") ? null : "success", run_attempt = done ? 2 : 1,
            }) });
        var jobs = new Dictionary<long, string> { [1] = Jobs(false) };
        var progress = true;
        var github = new FakeGitHub(GraphQLPullRequest(Head), jobsByRun: jobs, onPost: sha =>
        {
            if (sha == Head && progress) { jobs[1] = Jobs(true); progress = false; }
        });
        try
        {
            string[] args = ["--all", "--config", config, "--post"];
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.Equal(2, github.Checkpoints.Count);
            var generation = github.Checkpoints.Last().Generation;
            github.CurrentRuns = MainRuns((1, "completed", "success", 2));
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.Equal(generation, github.Checkpoints.Last().Generation);
            jobs[1] = Jobs(true, "skipped");
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.NotEqual(generation, github.Checkpoints.Last().Generation);
            jobs[1] = Jobs(true, "failure");
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.NotEqual(generation, github.Checkpoints.Last().Generation);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Scoped_runs_never_checkpoint_even_when_main_is_unfetched(bool post, bool unfetched)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head));
        var config = WriteConfig();
        try
        {
            string[] args = ["--sha", Head, "--config", config, "--allow-non-main", .. post ? new[] { "--post" } : []];
            MergeRuleCommand.CheckoutFacts Checkout(string _) => new(Older, unfetched ? null : MainCommit, false);
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, Checkout));
            Assert.Empty(github.Checkpoints);
            Assert.Equal(post ? 1 : 0, github.Posted.Count);
        }
        finally { File.Delete(config); }
    }

    // Reading main's CI is the first thing a run does; classification-skipped runs can put the
    // newest product evidence several runs down. Once the newest run has not answered, the runs
    // below it are read together, not one after another; a newest run that does answer is read alone
    // (a quota point per read: nothing is read ahead of an answer).
    [Fact]
    public void Main_s_older_runs_are_read_together_once_the_newest_has_not_answered()
    {
        var runs = MainRuns((9, "completed", "skipped", 1), (8, "completed", "skipped", 1), (7, "completed", "skipped", 1), (6, "completed", "skipped", 1), (5, "completed", "success", 1));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: runs, overlapOf: 2, overlapOn: path => path.Contains("/jobs?", StringComparison.Ordinal) && !path.Contains("/actions/runs/9/jobs?", StringComparison.Ordinal));
        var config = WriteConfig();
        try
        {
            var shown = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], shown, github, OnMain);

            Assert.Single(github.Posted);
            Assert.DoesNotContain(" failure merge-rule Main is red", github.Posted[0], StringComparison.Ordinal);
            Assert.True(github.MaxConcurrentRest > 1, $"main's runs were read one at a time: {string.Join(" ", github.RestPaths)}");
        }
        finally
        {
            File.Delete(config);
        }
    }

    // Main's older runs are read ahead of an answer. Once the answer is found (run 8, read at once), the
    // reads behind it (7 and 6, slow) are still in flight: they finish before the run returns, so nothing
    // is read, counted or recorded after its verdict, and what a caller enumerates is not written under it.
    [Fact]
    public void Main_s_reads_including_fresh_probes_are_all_finished_and_counted_when_the_run_returns()
    {
        var runs = MainRuns((9, "completed", "skipped", 1), (8, "completed", "success", 1), (7, "completed", "success", 1), (6, "completed", "success", 1));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: runs,
            restDelayFor: path => path.Contains("/actions/runs/8/jobs?", StringComparison.Ordinal) || !path.Contains("/jobs?", StringComparison.Ordinal) ? 0 : 400);
        var config = WriteConfig();
        try
        {
            var shown = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], shown, github, OnMain);

            var atReturn = github.RestPaths.Count;
            Thread.Sleep(900);

            Assert.Equal(atReturn, github.RestPaths.Count);
            // What the run says it spent is every read it made.
            Assert.Contains($"REST {atReturn} call(s)", shown.ToString(), StringComparison.Ordinal);
            // The runs behind the answer were read (ahead), and are in the count.
            Assert.Contains(github.RestPaths, p => p.Contains("/actions/runs/6/jobs?", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(config);
        }
    }
    [Fact]
    public void Main_s_newest_run_is_read_alone_when_it_answers()
    {
        var runs = MainRuns((9, "completed", "success", 1), (8, "completed", "success", 1), (7, "completed", "success", 1));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: runs);
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);

            var reads = github.RestPaths.Where(p => p.Contains("/actions/runs/", StringComparison.Ordinal) && p.Contains("/jobs?", StringComparison.Ordinal)).ToList();
            Assert.Equal(3, reads.Count); // Initial read, pre-success probe and completed-drain probe.
            Assert.All(reads, p => Assert.Contains("/runs/9/jobs?", p, StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_ready_head_posts_before_blocked_heads_without_refilling_during_its_fresh_post(bool failPost)
    {
        string[] heads = [Head, Older, new('1', 40), new('2', 40), new('3', 40), new('4', 40)];
        var prs = heads.Select((h, i) => GraphQLPullRequest(h, number: 40 + i)).ToArray();
        var held = GraphQLPullRequest(Head, number: 7, labels: ["hold"]);
        var byNumber = prs.Select((p, i) => (n: 40 + i, p)).ToDictionary(x => x.n, x => x.p);
        byNumber[7] = held;
        using var release = new ManualResetEventSlim(false);
        using var allComparisonsStarted = new ManualResetEventSlim(false);
        var comparisons = 0;
        var github = new FakeGitHub(prs[0], listed: [.. prs, held], byNumber: byNumber,
            overlapOf: MergeRuleCommand.HeadsAtOnce, overlapOn: path => path.Contains("/compare/", StringComparison.Ordinal),
            beforeRest: path =>
            {
                if (!path.Contains("/compare/", StringComparison.Ordinal)) return;
                if (Interlocked.Increment(ref comparisons) == MergeRuleCommand.HeadsAtOnce)
                    allComparisonsStarted.Set();
                if (path.EndsWith(Older, StringComparison.Ordinal))
                    Assert.True(allComparisonsStarted.Wait(TimeSpan.FromSeconds(20)), "the initial comparisons did not all start");
                else
                    Assert.True(release.Wait(TimeSpan.FromSeconds(20)), "the ready head waited for unrelated assessments");
            },
            onPost: sha =>
            {
                if (sha != Older) return;
                try
                {
                    Assert.Equal(MergeRuleCommand.HeadsAtOnce, Volatile.Read(ref comparisons));
                    if (failPost) throw new InvalidOperationException("status writer unavailable");
                }
                finally { release.Set(); }
            });
        var config = WriteConfig();
        try
        {
            var shown = new StringWriter();
            Assert.Equal(failPost ? 1 : 0, MergeRuleCommand.Run(["--all", "--config", config, "--post"], shown, github, OnMain));

            Assert.Equal(heads.Length - (failPost ? 1 : 0), github.Posted.Count);
            if (!failPost) Assert.StartsWith(Older, github.Posted[0], StringComparison.Ordinal);
            Assert.Equal(heads.Where(h => !failPost || h != Older).Order(), github.Posted.Select(p => p.Split(' ')[0]).Order());
            Assert.Contains(github.Posted, p => p.StartsWith($"{Head} failure merge-rule #7: Held by the label 'hold'", StringComparison.Ordinal));
            Assert.Equal(MergeRuleCommand.HeadsAtOnce, github.MaxConcurrentRest);
            Assert.Equal(1, github.MaxConcurrentPosts);
            Assert.Equal(heads.Length, github.RestPaths.Count(p => p.Contains("/compare/", StringComparison.Ordinal)));
            Assert.Contains("Timing main-ready elapsed_ms=", shown.ToString(), StringComparison.Ordinal);
            Assert.Contains("complete=True prs=7", shown.ToString(), StringComparison.Ordinal);
            Assert.Contains($"Timing head={Older} assessment_ready_ms=", shown.ToString(), StringComparison.Ordinal);
            if (failPost) Assert.Contains("action=NOT posted: status writer unavailable", shown.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            release.Set();
            File.Delete(config);
        }
    }

    [Fact]
    public void A_head_that_moves_after_assessment_is_not_posted_from_the_old_group()
    {
        var old = GraphQLPullRequest(Head);
        var current = new Dictionary<int, string> { [42] = old };
        var github = new FakeGitHub(old, listed: [old], byNumber: current,
            beforeRest: path => { if (path.EndsWith(Head, StringComparison.Ordinal)) current[42] = GraphQLPullRequest(Older); });
        var config = WriteConfig();
        try
        {
            var shown = new StringWriter();
            Assert.Equal(0, MergeRuleCommand.Run(["--all", "--config", config, "--post"], shown, github, OnMain));
            Assert.Empty(github.Posted);
            Assert.Contains("action=head moved or no longer judged", shown.ToString(), StringComparison.Ordinal);
            Assert.Equal("pending", github.Checkpoints.Last().State);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task A_sweep_drains_its_other_readers_when_an_assessment_or_the_writer_throws(bool writerThrows, bool drainThrows, bool outputThrows)
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7);
        using var blocked = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var throwing = new ManualResetEventSlim(false);
        var originalFailure = new NotSupportedException("unexpected failure");
        void Fail()
        {
            Assert.True(blocked.Wait(TimeSpan.FromSeconds(20)));
            throwing.Set();
            throw originalFailure;
        }
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            beforeRest: path =>
            {
                if (path.EndsWith(Head, StringComparison.Ordinal))
                {
                    blocked.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(20)));
                    if (drainThrows) throw new NotImplementedException("reader failed while draining");
                }
                else if (!writerThrows && path.EndsWith(Older, StringComparison.Ordinal)) Fail();
            },
            onPost: sha => { if (writerThrows && sha == Older) Fail(); });
        var config = WriteConfig();
        var shown = new CleanupWriter(outputThrows);
        var run = Task.Run(() => MergeRuleCommand.Run(["--all", "--config", config, "--post"], shown, github, OnMain));
        try
        {
            Assert.True(throwing.Wait(TimeSpan.FromSeconds(20)));
            var stillBlocked = Task.Delay(200);
            Assert.Same(stillBlocked, await Task.WhenAny(run, stillBlocked));
            release.Set();
            var error = await Assert.ThrowsAsync<NotSupportedException>(async () => { await run.WaitAsync(TimeSpan.FromSeconds(20)); });
            Assert.Same(originalFailure, error);
            if (outputThrows)
            {
                Assert.Contains(error.Data.Values.Cast<object>(), value => value is IOException { Message: "diagnostic output failed" });
                if (drainThrows)
                    Assert.Contains(error.Data.Values.Cast<object>(), value => value is AggregateException aggregate
                        && aggregate.InnerExceptions.Any(inner => inner.Message == "reader failed while draining"));
            }
            else
            {
                Assert.DoesNotContain("unexpected failure", shown.ToString(), StringComparison.Ordinal);
                Assert.Equal(drainThrows ? 1 : 0, shown.ToString().Split("reader failed while draining", StringSplitOptions.None).Length - 1);
            }
        }
        finally
        {
            release.Set();
            await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20)));
            File.Delete(config);
        }
    }

    [Fact]
    public void A_diagnostic_output_failure_still_fails_an_otherwise_successful_sweep()
    {
        var config = WriteConfig();
        try
        {
            var error = Assert.Throws<IOException>(() => MergeRuleCommand.Run(["--all", "--config", config],
                new CleanupWriter(true), new FakeGitHub(GraphQLPullRequest(Head)), OnMain));
            Assert.Equal("diagnostic output failed", error.Message);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void An_unexpected_diagnostic_output_failure_is_retained_without_replacing_the_reader_failure()
    {
        var originalFailure = new NotSupportedException("reader failed");
        var outputFailure = new FormatException("unexpected diagnostic failure");
        var github = new FakeGitHub(GraphQLPullRequest(Head), beforeRest: path =>
        {
            if (path.EndsWith(Head, StringComparison.Ordinal)) throw originalFailure;
        });
        var config = WriteConfig();
        try
        {
            var error = Assert.Throws<NotSupportedException>(() => MergeRuleCommand.Run(["--all", "--config", config],
                new CleanupWriter(true, outputFailure), github, OnMain));
            Assert.Same(originalFailure, error);
            Assert.Contains(error.Data.Values.Cast<object>(), value => ReferenceEquals(value, outputFailure));
        }
        finally { File.Delete(config); }
    }

    sealed class CleanupWriter(bool fail, Exception? failure = null) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (fail && (value?.StartsWith("Read failures while draining", StringComparison.Ordinal) == true
                || value?.StartsWith("GitHub API calls:", StringComparison.Ordinal) == true))
                throw failure ?? new IOException("diagnostic output failed");
            base.WriteLine(value);
        }
    }

    // Auto-merge doesn't pause while main is red, so the merge rule must: judged by main's CI
    // latest push's named jobs, at each job's latest attempt.
    [Fact]
    public void A_red_main_fails_a_pull_request_that_is_otherwise_ready()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns((5, "completed", "failure", 1), (4, "completed", "success", 1)));
        var config = WriteConfig();
        try
        {
            var exit = MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Equal(0, exit);
            Assert.Equal([$"{Head} failure merge-rule Main is red (CI c500000): named job light is not green "], github.Posted);
            Assert.Contains(github.RestPaths, p => p.Contains("branch=main&event=push&per_page=20&page=1", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(config);
        }
    }

    // A main run whose jobs cannot be read (a zombie run the API 404s on, a 5xx, an empty or cut-short body) used to error every pull request's
    // merge-rule. It is skipped only once it has been unreadable for over 15 minutes (a fresh run can 404 briefly), never when it is a
    // completed failure, and the status names it.
    static readonly DateTimeOffset MainNow = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    // The pause before an old unreadable run is read once more costs nothing here.
    static MergeRuleTests() => MergeRuleCommand.UnreadableRetryAfter = TimeSpan.Zero;

    static (string Posted, string Output) JudgeMain(string mainRuns, IReadOnlyDictionary<long, string> unreadable, IReadOnlyDictionary<long, int>? times = null, IReadOnlyDictionary<long, string>? plans = null, string? recordFrom = null, string annotations = "[]", IReadOnlyDictionary<long, string>? jobsByRun = null, string? mainCommits = null)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: mainRuns, unreadableRuns: unreadable, unreadableTimes: times, planRecords: plans, annotations: annotations, jobsByRun: jobsByRun, mainCommits: mainCommits);
        var config = WriteConfig(recordFrom: recordFrom);
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain, utcNow: () => MainNow);
            return (Assert.Single(github.Posted), output.ToString());
        }
        finally
        {
            File.Delete(config);
        }
    }

    static string CommitHistory(params long[] runs) =>
        JsonSerializer.Serialize(runs.Select(run => new { sha = Sha(run) }));

    [Theory]
    [InlineData("startup_failure", "success", "success")]
    [InlineData("success", "success", "success")]
    [InlineData("startup_failure", "failure", "failure")]
    public void A_main_tip_without_jobs_uses_the_newest_earlier_plan_without_changing_its_verdict(string tip, string earlier, string expected)
    {
        var runs = MainRunsAged(MainNow, (9, "completed", tip, 1, 10), (8, "completed", earlier, 1, 30), (7, "completed", "success", 1, 60));

        var (posted, output) = JudgeMain(runs, new Dictionary<long, string>(),
            jobsByRun: new Dictionary<long, string> { [9] = """{"total_count":0,"jobs":[]}""" },
            mainCommits: CommitHistory(9, 8, 7));

        Assert.Contains($" {expected} merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("Main: ci.yml run 8 (attempt 1) on c800000", output, StringComparison.Ordinal);
        Assert.Contains($"using CI plan from commit {Sha(8)}", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Main: ci.yml run 7 ", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(9, true)]
    [InlineData(10, false)]
    public void Main_plan_fallback_counts_ten_commits_including_those_without_a_CI_run(int distance, bool within)
    {
        var runs = MainRunsAged(MainNow, (111, "completed", "startup_failure", 1, 10), (111 - distance, "completed", "success", 1, 30));

        var (posted, output) = JudgeMain(runs, new Dictionary<long, string>(),
            jobsByRun: new Dictionary<long, string> { [111] = """{"total_count":0,"jobs":[]}""" },
            mainCommits: CommitHistory(Enumerable.Range(102, 10).Reverse().Select(id => (long)id).ToArray()));

        Assert.Contains(within ? " success merge-rule " : " error merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains(within ? $"using CI plan from commit {Sha(111 - distance)}" : "CI job list has no plan", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("queued", 9, true)]
    [InlineData("queued", 10, false)]
    [InlineData("cancelled", 9, true)]
    [InlineData("cancelled", 10, false)]
    [InlineData(null, 9, true)]
    [InlineData(null, 10, false)]
    public void Main_plan_fallback_is_bounded_by_the_actual_tip_even_when_its_run_is_skipped_or_absent(string? tip, int distance, bool within)
    {
        var empty = """{"total_count":0,"jobs":[]}""";
        var runs = new List<(long, string, string?, int, int)>();
        if (tip is not null) { runs.Add((120, tip == "queued" ? "queued" : "completed", tip == "queued" ? null : tip, 1, 5)); }
        runs.Add((119, "completed", "startup_failure", 1, 10));
        runs.Add((120 - distance, "completed", "success", 1, 30));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRunsAged(MainNow, [.. runs]),
            mainHead: Sha(120), jobsByRun: new Dictionary<long, string> { [120] = empty, [119] = empty })
        {
            CommitHistoryFor = path =>
            {
                var anchor = path.Contains($"sha={Sha(120)}&", StringComparison.Ordinal) ? 120 : 119;
                return CommitHistory(Enumerable.Range(anchor - 9, 10).Reverse().Select(id => (long)id).ToArray());
            },
        };
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            Assert.Equal(within ? 0 : 1, MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain, utcNow: () => MainNow));
            Assert.Contains(within ? " success merge-rule " : " error merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Contains(within ? $"using CI plan from commit {Sha(120 - distance)}" : "CI job list has no plan", output.ToString(), StringComparison.Ordinal);
            Assert.Equal($"repos/danswett/agent-bridge/commits?sha={Sha(120)}&per_page=10",
                Assert.Single(github.RestPaths.Where(path => path.Contains("/commits?", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)));
            Assert.Contains(github.RestPaths, path => path.Contains("/git/ref/heads/main", StringComparison.Ordinal));
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    public void Main_plan_fallback_refuses_an_invalid_actual_tip(string mainHead)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRunsAged(MainNow, (9, "completed", "startup_failure", 1, 10), (8, "completed", "success", 1, 30)),
            mainHead: mainHead, jobsByRun: new Dictionary<long, string> { [9] = """{"total_count":0,"jobs":[]}""" },
            mainCommits: CommitHistory(9, 8));
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains(" error merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.DoesNotContain(github.RestPaths, path => path.Contains("/commits?", StringComparison.Ordinal));
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void Main_plan_fallback_freezes_the_actual_tip_and_history_across_reliance_walks()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRunsAged(MainNow, (9, "completed", "startup_failure", 1, 10), (8, "completed", "success", 1, 30), (7, "completed", "success", 1, 60)),
            jobsByRun: new Dictionary<long, string> { [9] = """{"total_count":0,"jobs":[]}""" },
            mainCommits: CommitHistory(9, 8, 7), planRecords: new Dictionary<long, string> { [8] = Relies(7), [7] = RelyNone });
        var config = WriteConfig();
        try
        {
            Assert.Equal(0, MergeRuleCommand.Run(["--all", "--config", config], new StringWriter(), github, OnMain, utcNow: () => MainNow));
            Assert.Single(github.RestPaths, path => path.Contains("/git/ref/heads/main", StringComparison.Ordinal));
            Assert.Single(github.RestPaths, path => path.Contains("/commits?", StringComparison.Ordinal));
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void Main_plan_fallback_requires_the_triggering_jobless_run_to_belong_to_main_history()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainHead: Sha(120),
            mainRuns: MainRunsAged(MainNow, (119, "completed", "startup_failure", 1, 10), (118, "completed", "success", 1, 30)),
            jobsByRun: new Dictionary<long, string> { [119] = """{"total_count":0,"jobs":[]}""" },
            mainCommits: CommitHistory(120, 118));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);
            Assert.Contains(" error merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Contains("CI job list has no plan", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("malformed", "error")]
    [InlineData("unfinished", "success")]
    [InlineData("relied-failure", "failure")]
    public void Main_plan_fallback_preserves_malformed_unfinished_and_relied_on_run_judgement(string scenario, string expected)
    {
        var jobs = new Dictionary<long, string> { [9] = """{"total_count":0,"jobs":[]}""" };
        if (scenario == "malformed")
            jobs[8] = """{"total_count":1,"jobs":[{"id":1,"name":"light","status":"completed","conclusion":"success","run_attempt":1}]}""";
        var runs = MainRunsAged(MainNow, (9, "completed", "startup_failure", 1, 10),
            (8, scenario == "unfinished" ? "in_progress" : "completed", scenario == "unfinished" ? null : "success", 1, 30),
            (7, "completed", scenario == "relied-failure" ? "failure" : "success", 1, 60));
        var (posted, output) = JudgeMain(runs, new Dictionary<long, string>(), jobsByRun: jobs,
            mainCommits: CommitHistory(9, 8, 7), plans: new Dictionary<long, string> { [8] = Relies(7), [7] = RelyNone });

        Assert.Contains($" {expected} merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains(scenario == "malformed" ? "CI job list has no plan" : $"using CI plan from commit {Sha(scenario == "unfinished" ? 7 : 8)}", output, StringComparison.Ordinal);
        if (scenario == "unfinished")
        {
            Assert.Contains("Main: ci.yml run 7 ", output, StringComparison.Ordinal);
            Assert.DoesNotContain("Main: ci.yml run 8 ", output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Main_plan_fallback_with_no_plan_anywhere_keeps_the_existing_error()
    {
        var runs = MainRunsAged(MainNow, (9, "completed", "startup_failure", 1, 10), (8, "completed", "startup_failure", 1, 30));
        var empty = """{"total_count":0,"jobs":[]}""";

        var (posted, output) = JudgeMain(runs, new Dictionary<long, string>(),
            jobsByRun: new Dictionary<long, string> { [9] = empty, [8] = empty }, mainCommits: CommitHistory(9, 8));

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("CI job list has no plan", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"sha":"invalid"}]""")]
    [InlineData("""[{"sha":"c800000000000000000000000000000000000000"}]""")]
    public void Main_plan_fallback_requires_valid_history_anchored_at_the_jobless_tip(string commits)
    {
        var (posted, output) = JudgeMain(MainRunsAged(MainNow, (9, "completed", "startup_failure", 1, 10), (8, "completed", "success", 1, 30)),
            new Dictionary<long, string>(), jobsByRun: new Dictionary<long, string> { [9] = """{"total_count":0,"jobs":[]}""" },
            mainCommits: commits);

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("CI job list has no plan", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("timed_out")]
    [InlineData("mystery")]
    [InlineData(null)]
    public void Main_plan_fallback_does_not_hide_other_failed_or_unknown_jobless_conclusions(string? conclusion)
    {
        var (posted, output) = JudgeMain(MainRunsAged(MainNow, (9, "completed", conclusion, 1, 10), (8, "completed", "success", 1, 30)),
            new Dictionary<long, string>(), jobsByRun: new Dictionary<long, string> { [9] = """{"total_count":0,"jobs":[]}""" },
            mainCommits: CommitHistory(9, 8));

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("CI job list has no plan", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("42")]
    [InlineData("{}")]
    public void Main_plan_fallback_keeps_the_missing_plan_error_for_missing_or_malformed_conclusions(string? conclusion)
    {
        var runs = System.Text.Json.Nodes.JsonNode.Parse(MainRunsRaw(MainNow, 9, "completed", null, 10, 8, "completed", "success"))!;
        var tip = runs["workflow_runs"]![0]!.AsObject();
        if (conclusion is null) { tip.Remove("conclusion"); }
        else { tip["conclusion"] = System.Text.Json.Nodes.JsonNode.Parse(conclusion); }

        var (posted, output) = JudgeMain(runs.ToJsonString(), new Dictionary<long, string>(),
            jobsByRun: new Dictionary<long, string> { [9] = """{"total_count":0,"jobs":[]}""" },
            mainCommits: CommitHistory(9, 8));

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("CI job list has no plan", output, StringComparison.Ordinal);
        Assert.DoesNotContain("using CI plan from commit", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "success")]
    [InlineData("null", "success")]
    [InlineData("\"mystery\"", "success")]
    [InlineData("42", "success")]
    [InlineData(null, "startup_failure")]
    [InlineData("null", "startup_failure")]
    [InlineData("\"mystery\"", "startup_failure")]
    [InlineData("42", "startup_failure")]
    public void Main_plan_fallback_requires_an_explicit_completed_status(string? status, string conclusion)
    {
        var runs = System.Text.Json.Nodes.JsonNode.Parse(MainRunsRaw(MainNow, 9, null, conclusion, 10, 8, "completed", "success"))!;
        if (status is not null) { runs["workflow_runs"]![0]!["status"] = System.Text.Json.Nodes.JsonNode.Parse(status); }

        var (posted, output) = JudgeMain(runs.ToJsonString(), new Dictionary<long, string>(),
            jobsByRun: new Dictionary<long, string> { [9] = """{"total_count":0,"jobs":[]}""" },
            mainCommits: CommitHistory(9, 8));

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("CI job list has no plan", output, StringComparison.Ordinal);
        Assert.DoesNotContain("using CI plan from commit", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_main_tip_with_a_plan_never_reads_fallback_commit_history()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns((9, "completed", "success", 1)));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            Assert.Equal(0, MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain));
            Assert.Contains(" success merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Contains("Main: ci.yml run 9 (attempt 1) on c900000", output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(github.RestPaths, path => path.Contains("/commits?", StringComparison.Ordinal));
            Assert.DoesNotContain(github.RestPaths, path => path.Contains("/git/ref/heads/", StringComparison.Ordinal));
            Assert.DoesNotContain("using CI plan from commit", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Theory]
    [InlineData("404")]
    [InlineData("500")]
    [InlineData("empty")]
    [InlineData("truncated")]
    public void A_main_run_unreadable_for_over_15_minutes_is_skipped_and_named_and_the_newest_readable_run_is_judged(string kind)
    {
        var runs = MainRunsAged(MainNow, (7, "completed", "success", 1, 16), (6, "completed", "success", 1, 40));

        var (posted, output) = JudgeMain(runs, new Dictionary<long, string> { [7] = kind });

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("skipped unreadable run 7", posted, StringComparison.Ordinal);
        Assert.Contains("Main: ci.yml run 6 (attempt 1) on c600000", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_404_on_a_run_under_15_minutes_old_is_not_skipped_and_the_judge_errors_as_before()
    {
        var runs = MainRunsAged(MainNow, (7, "completed", "success", 1, 14), (6, "completed", "success", 1, 40));

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [7] = "404" });

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("read main's CI", posted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("skipped", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_without_a_creation_time_is_treated_as_fresh_so_it_is_never_skipped()
    {
        var runs = MainRuns((7, "completed", "success", 1), (6, "completed", "success", 1));

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [7] = "404" });

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_newer_readable_completed_failed_run_always_blocks_even_when_an_unreadable_run_was_skipped()
    {
        // 9 is the zombie (skipped), 8 is the newest readable run and it failed, 7 passed before it.
        var runs = MainRunsAged(MainNow, (9, "completed", "success", 1, 60), (8, "completed", "failure", 1, 30), (7, "completed", "success", 1, 90));

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [9] = "404" });

        Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("Main is red (CI c800000): named job light is not green", posted, StringComparison.Ordinal);
        Assert.Contains("skipped unreadable run 9", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_completed_failed_run_is_never_skipped_however_long_its_jobs_have_been_unreadable()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "failure", 1, 600), (7, "completed", "success", 1, 700));

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [8] = "404" });

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.DoesNotContain("skipped", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cancelled_run_whose_jobs_are_unreadable_is_ignored_even_inside_the_grace()
    {
        var runs = MainRunsAged(MainNow, (7, "completed", "cancelled", 1, 1), (6, "completed", "success", 1, 40));

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [7] = "404" });

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        Assert.DoesNotContain("skipped unreadable", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_unreadable_run_skipped_is_named_not_only_the_first()
    {
        var runs = MainRunsAged(MainNow, (9, "completed", "success", 1, 90), (8, "completed", "neutral", 1, 60), (7, "completed", "success", 1, 120));

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [9] = "404", [8] = "500" });

        Assert.Contains("skipped unreadable run 9, 8", posted, StringComparison.Ordinal);
    }

    // #3894, from the Sonnet FULL read of #3888. P2-1: only a run that is not completed, or ended in a conclusion GitHub documents as not a
    // failure, may be passed over; an unknown conclusion, a completed run with none, or one with no status fails closed.
    [Theory]
    [InlineData("completed", "mystery")]
    [InlineData("completed", null)]
    [InlineData("completed", "failure")]
    [InlineData("completed", "timed_out")]
    [InlineData("completed", "startup_failure")]
    [InlineData(null, null)]
    [InlineData(null, "success")]
    public void A_run_with_an_unknown_missing_or_failed_state_is_never_skipped_so_the_unexpected_fails_closed(string? status, string? conclusion)
    {
        var runs = MainRunsRaw(MainNow, 7, status, conclusion, 600, 6, "completed", "success");

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [7] = "404" });

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.DoesNotContain("skipped", posted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("completed", "success")]
    [InlineData("completed", "neutral")]
    [InlineData("completed", "skipped")]
    [InlineData("completed", "stale")]
    [InlineData("completed", "action_required")]
    public void A_completed_run_that_ended_in_a_documented_non_failure_may_be_skipped_after_the_grace(string status, string? conclusion)
    {
        var runs = MainRunsRaw(MainNow, 7, status, conclusion, 600, 6, "completed", "success");

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [7] = "404" });

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("skipped unreadable run 7", posted, StringComparison.Ordinal);
    }

    // P2-2: a run older than the grace is skipped on its first failed read, and main runs take 26 to 35 minutes, so one transient 404 or 5xx
    // skipped a cancelled run that had a failed job and the judge read the older green. It is read once more before it is passed over.
    [Fact]
    public void One_unreadable_answer_is_not_enough_to_skip_a_run_it_is_read_once_more()
    {
        var runs = MainRunsAged(MainNow, (7, "completed", "success", 1, 40), (6, "completed", "failure", 1, 80));

        var (posted, output) = JudgeMain(runs, new Dictionary<long, string> { [7] = "500" }, new Dictionary<long, int> { [7] = 1 });

        Assert.DoesNotContain("skipped", posted, StringComparison.Ordinal);
        Assert.Contains("Main: ci.yml run 7 (attempt 1) on c700000", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_unreadable_on_both_reads_is_skipped_until_a_fresh_probe_recovers_it()
    {
        var runs = MainRunsAged(MainNow, (7, "completed", "success", 1, 40), (6, "completed", "success", 1, 80));

        var (posted, output) = JudgeMain(runs, new Dictionary<long, string> { [7] = "404" }, new Dictionary<long, int> { [7] = 2 });

        Assert.Contains("skipped unreadable run(s) 7", output, StringComparison.Ordinal);
        Assert.DoesNotContain("skipped unreadable run 7", posted, StringComparison.Ordinal);
    }

    // The first pass over runs still going is optional: a running run whose jobs can't be read leaves the decision to the walk, which
    // never reads one, so a main the walk finds green stays green.
    [Fact]
    public void A_running_run_whose_jobs_cannot_be_read_leaves_a_green_main_green()
    {
        var runs = MainRunsAged(MainNow, (7, "in_progress", null, 1, 4), (6, "completed", "success", 1, 80));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: runs, unreadableRuns: new Dictionary<long, string> { [7] = "404" },
            unreadableTimes: new Dictionary<long, int> { [7] = 10 });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain, utcNow: () => MainNow);
            Assert.Contains(" success merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    // #4704: only a read an earlier walk left is thrown away. One the walk had just started could finish before the walk looked at it, as on
    // a busy runner, and was then read again: an unreadable run that answered the third time was not skipped, and a fresh run's failure was
    // lost. Here every read has finished by the time it is looked at.
    [Theory]
    [InlineData(40, "404", 2, " success merge-rule ", "skipped unreadable run 7")]
    [InlineData(4, "500", 1, " error merge-rule ", "read main's CI")]
    public void A_walks_own_read_that_has_already_finished_is_not_read_again(int ageOfRun7, string failure, int times, string state, string says)
    {
        var runs = MainRunsAged(MainNow, (7, "completed", "success", 1, ageOfRun7), (6, "completed", "success", 1, 80));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: runs, unreadableRuns: new Dictionary<long, string> { [7] = failure },
            unreadableTimes: new Dictionary<long, int> { [7] = times });
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain, utcNow: () => MainNow,
                startRead: read =>
                {
                    var task = new Task<(List<JsonElement> Jobs, bool Unreadable)>(read);
                    task.RunSynchronously();
                    return task;
                });

            Assert.Equal(ageOfRun7 == 40 ? 1 : 2, github.Posted.Count);
            Assert.Contains(state, github.Posted[0], StringComparison.Ordinal);
            Assert.Contains(" success merge-rule ", github.Posted[^1], StringComparison.Ordinal);
            Assert.Contains(ageOfRun7 == 40 ? "skipped unreadable run(s) 7" : says, output.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(times + 4, github.RestPaths.Count(p => p.Contains("/actions/runs/7/jobs?", StringComparison.Ordinal)));
        }
        finally
        {
            File.Delete(config);
        }
    }

    // P3-2: nothing readable is a failure that still names what was skipped.
    [Fact]
    public void When_no_run_is_readable_the_failure_still_names_the_skipped_ones()
    {
        var runs = MainRunsAged(MainNow, (7, "completed", "success", 1, 90));

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [7] = "404" });

        Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("skipped unreadable run 7", posted, StringComparison.Ordinal);
    }

    // Item A (#2454): a main run that relied on its in-flight parent to test only its own change is green only if that parent is green too, back
    // to a run that relied on none. A parent that fails after the child passed keeps main red until a later run that covers its diff passes.
    static (string Posted, string Output) Relied(string runs, params (long Run, string Record)[] plans) =>
        JudgeMain(runs, new Dictionary<long, string>(), null, plans.ToDictionary(p => p.Run, p => p.Record));

    [Fact]
    public void A_run_that_relied_on_a_parent_that_is_green_is_green()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "completed", "success", 1, 60));

        var (posted, _) = Relied(runs, (8, Relies(7)), (7, RelyNone));

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_parent_that_fails_after_the_child_passed_keeps_main_red()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "completed", "failure", 1, 60));

        var (posted, _) = Relied(runs, (8, Relies(7)), (7, RelyNone));

        Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("relied on", posted, StringComparison.Ordinal);
        Assert.Contains(Sha(7)[..7], posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failure_further_back_the_chain_keeps_main_red()
    {
        var runs = MainRunsAged(MainNow, (9, "completed", "success", 1, 10), (8, "completed", "success", 1, 30), (7, "completed", "failure", 1, 60));

        var (posted, _) = Relied(runs, (9, Relies(8)), (8, Relies(7)), (7, RelyNone));

        Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains(Sha(7)[..7], posted, StringComparison.Ordinal);
    }

    // The clearing path: a later run whose base covers the failed diff (it relies on nothing, or on a green run) passes, and main is green again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_later_run_that_covers_the_failed_parent_clears_main(bool laterReliesOnAGreenRun)
    {
        var runs = MainRunsAged(MainNow, (9, "completed", "success", 1, 5), (8, "completed", "success", 1, 20), (7, "completed", "failure", 1, 60));

        var (posted, _) = Relied(runs, (9, laterReliesOnAGreenRun ? Relies(8) : RelyNone), (8, laterReliesOnAGreenRun ? RelyNone : Relies(7)), (7, RelyNone));

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
    }

    // A parent still running is no verdict: the child is not green yet, so the judge reads on to the older run, and main is not red because of it.
    [Fact]
    public void A_parent_still_running_within_the_cap_passes_the_child_over_for_an_older_run()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "in_progress", null, 1, 25), (6, "completed", "success", 1, 90));

        var (posted, output) = Relied(runs, (8, Relies(7)), (7, RelyNone), (6, RelyNone));

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("run 6", output, StringComparison.Ordinal);
        Assert.Contains("still running", output, StringComparison.Ordinal);
    }

    // The cap: a parent still "running" after 2 hours is a zombie. It never turns into a pass, and it is not passed over silently: it is red.
    [Fact]
    public void A_parent_still_running_after_two_hours_is_treated_as_failed()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "in_progress", null, 1, 180), (6, "completed", "success", 1, 240));

        var (posted, _) = Relied(runs, (8, Relies(7)), (7, RelyNone), (6, RelyNone));

        Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("2 hours", posted, StringComparison.Ordinal);
    }

    // A cancelled parent never tested its change: the child's pass does not stand for it, so main is red until a run that covers the diff passes.
    [Fact]
    public void A_cancelled_parent_is_not_covered_by_the_child()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "completed", "cancelled", 1, 60));

        var (posted, _) = Relied(runs, (8, Relies(7)), (7, RelyNone));

        Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("cancelled", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_skipped_parent_is_never_green()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "completed", "skipped", 1, 60));

        var (posted, _) = Relied(runs, (8, Relies(7)), (7, RelyNone));

        Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_parent_with_no_run_at_all_fails_closed()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20));

        var (posted, _) = Relied(runs, (8, Relies(5)));

        Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_with_no_plan_record_relied_on_nothing()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "completed", "failure", 1, 60));

        var (posted, _) = Relied(runs);

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
    }

    // P1-1: a parent still running only excuses a child that is green by its own jobs; a red child holds main red, not passed over for an older green run.
    [Fact]
    public void A_red_run_that_relied_on_a_parent_still_running_holds_main_red_and_is_not_passed_over()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "failure", 1, 20), (7, "in_progress", null, 1, 25), (6, "completed", "success", 1, 90));

        var (posted, _) = Relied(runs, (8, Relies(7)), (7, RelyNone), (6, RelyNone));

        Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains(Sha(8)[..7], posted, StringComparison.Ordinal);
    }

    // P2-2, #4615: from the cutoff on, a missing plan-base record holds main (the annotation may not have landed); an older run relied on none.
    // Main's real config sets the cutoff to when #3944 (the record's emitter) merged, so a run after it is held to the record.
    [Theory]
    [InlineData(-30, " success merge-rule ")]
    [InlineData(0, " failure merge-rule ")]
    [InlineData(10, " failure merge-rule ")]
    public void A_run_after_3944_merged_with_no_record_holds_main_but_an_older_run_relied_on_none(int minutesFromCutoff, string expected)
    {
        var from = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml")).MainGreen.RelianceRecordFrom;
        Assert.Equal("2026-11-24T18:34:48Z", from);
        var cutoff = DateTimeOffset.Parse(from!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);

        var (posted, _) = JudgeMain(MainRunsAged(cutoff.AddMinutes(minutesFromCutoff + 20), (8, "completed", "success", 1, 20)), new Dictionary<long, string>(), recordFrom: from);

        Assert.True(posted.Contains(expected, StringComparison.Ordinal), posted);
    }

    // Main run 45550581236 (Nov 25) passed but had no record until its plan job was rerun. Until then: a hold that says what clears it, not an
    // evaluation error, and no older green run stands in.
    [Fact]
    public void A_passed_run_with_no_record_is_a_hold_that_names_the_plan_rerun_and_the_rerun_clears_it()
    {
        const long Run = 45550581236;
        const string From = "2026-11-01T00:00:00Z";
        var runs = MainRunsAged(MainNow, (Run, "completed", "success", 1, 20), (6, "completed", "success", 1, 60));

        var (held, output) = JudgeMain(runs, new Dictionary<long, string>(), plans: new Dictionary<long, string> { [6] = RelyNone }, recordFrom: From);
        var (cleared, _) = JudgeMain(runs, new Dictionary<long, string>(), plans: new Dictionary<long, string> { [Run] = RelyNone, [6] = RelyNone }, recordFrom: From);

        Assert.Contains($" failure merge-rule Main is red (CI c455505): HOLD, no plan-base record on run {Run}; rerun its plan job", held, StringComparison.Ordinal);
        Assert.DoesNotContain("couldn't read", output, StringComparison.Ordinal);
        Assert.Contains(" success merge-rule ", cleared, StringComparison.Ordinal);
    }

    [Fact]
    public void A_relied_on_parent_with_no_record_holds_main_and_names_the_run_to_rerun()
    {
        const long Child = 45550581236, Parent = 45550581235;
        var runs = MainRunsAged(MainNow, (Child, "completed", "success", 1, 20), (Parent, "completed", "success", 1, 60), (6, "completed", "success", 1, 90));

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string>(), plans: new Dictionary<long, string> { [Child] = Relies(Parent), [6] = RelyNone }, recordFrom: "2026-11-01T00:00:00Z");

        var said = $"Main is red (CI c455505): relied on parent c455505: HOLD, no plan-base record on run {Parent}; rerun its plan job";
        Assert.Contains($" failure merge-rule {said}", posted, StringComparison.Ordinal);
        // Whole even behind the number a shared head puts first: the end of the line is what clears the hold.
        Assert.True($"#99999: {said}".Length <= 140, said);
    }

    // A run whose job list has no plan job can't say what it relied on: refused, whether it is main's newest or the parent a run relied on.
    [Theory]
    [InlineData(8)]
    [InlineData(7)]
    public void A_run_with_no_plan_job_is_refused_never_read_as_relying_on_nothing(long without)
    {
        var names = new[] { "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)" };
        var jobs = JsonSerializer.Serialize(new { total_count = names.Length, jobs = names.Select((name, id) => new { id, name, status = "completed", conclusion = "success", run_attempt = 1 }) });
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "completed", "success", 1, 60));

        var (posted, output) = JudgeMain(runs, new Dictionary<long, string>(), plans: new Dictionary<long, string> { [8] = Relies(7), [7] = RelyNone }, recordFrom: "2026-11-01T00:00:00Z",
            jobsByRun: new Dictionary<long, string> { [without] = jobs });

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("CI job list has no plan", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_plan_base_records_on_one_run_are_an_error()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20));
        var one = new { title = "plan-base", message = RelyNone, annotation_level = "notice" };

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string>(), annotations: JsonSerializer.Serialize(new[] { one, one }));

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
    }

    // The depth cap: a chain of 20 relied-on parents is read to its end; a 21st is a chain too deep to trust, so main is red, never a pass.
    [Theory]
    [InlineData(21, " success merge-rule ")]
    [InlineData(22, " failure merge-rule ")]
    public void A_chain_of_reliance_deeper_than_twenty_parents_fails_closed(int runCount, string expected)
    {
        // Three-digit ids: Sha pads "c<id>" with zeros, so Sha(1) and Sha(10) would be the same sha and the chain would loop.
        var first = 101;
        var runs = MainRunsAged(MainNow, Enumerable.Range(first, runCount).Reverse().Select(id => ((long)id, "completed", (string?)"success", 1, first + runCount - id)).ToArray());
        var plans = Enumerable.Range(first, runCount).Select(id => ((long)id, id == first ? RelyNone : Relies(id - 1))).ToArray();

        var (posted, output) = Relied(runs, plans);

        Assert.True(posted.Contains(expected, StringComparison.Ordinal), posted);
        if (runCount > 21) Assert.Contains("deeper than 20", posted, StringComparison.Ordinal);
    }

    // #4604 (P2-1 of #3974): each hop of the reliance walk used to restart from main's newest run and read the job lists down to the parent again.
    // Each main read (initial and fresh probes) reads each run's jobs, plan-base record, parent lookup and runs page once.
    static (string Posted, List<string> MainReads) RelianceReads(string runs, params (long Run, string Record)[] plans)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: runs, planRecords: plans.ToDictionary(p => p.Run, p => p.Record));
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain, utcNow: () => MainNow);
            return (Assert.Single(github.Posted), github.RestPaths.Where(p => p.Contains("/actions/", StringComparison.Ordinal) || p.Contains("/check-runs/", StringComparison.Ordinal)).ToList());
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Theory]
    [InlineData(21, 70)]
    [InlineData(100, 500)]
    public void A_chain_of_reliance_reads_each_run_once_however_many_hops_it_has(int windowRuns, int mostCalls)
    {
        // A 21-run adjacent chain (20 parents), then the same 20 parents at the oldest end of a 100-run window: the worst case for the walk.
        var first = 201;
        var runs = MainRunsAged(MainNow, Enumerable.Range(first, windowRuns).Reverse().Select(id => ((long)id, "completed", (string?)"success", 1, first + windowRuns - id)).ToArray());
        var newest = first + windowRuns - 1;
        var plans = Enumerable.Range(first, windowRuns)
            .Select(id => ((long)id, id == first ? RelyNone : id <= first + 19 ? Relies(id - 1) : id == newest ? Relies(first + 19) : RelyNone)).ToArray();

        var (posted, reads) = RelianceReads(runs, plans);

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        var repeated = reads.GroupBy(p => p, StringComparer.Ordinal).Where(g => g.Count() != 3).Select(g => g.Key).ToList();
        Assert.True(repeated.Count == 0, $"not read once per initial/probe session: {string.Join(", ", repeated)}");
        Assert.InRange(reads.Count, 1, mostCalls * 3);
    }

    // A run passed over for its parent still running is followed by the next run, which walks the same chain again. What a COMPLETED run gave is
    // not read twice; what the still-running run (107) gave, and the page of runs that lists it, is read again: it can change between two walks.
    [Fact]
    public void A_run_passed_over_for_a_parent_still_running_leaves_the_next_run_nothing_completed_to_read_again()
    {
        // Three-digit ids: Sha pads "c<id>" with zeros, so Sha(1) and Sha(10) would be the same sha.
        var runs = MainRunsAged(MainNow, (110, "completed", "success", 1, 5), (109, "completed", "success", 1, 10), (108, "completed", "success", 1, 15),
            (107, "in_progress", null, 1, 25), (106, "completed", "success", 1, 90));

        var (posted, reads) = RelianceReads(runs, (110, Relies(109)), (109, Relies(108)), (108, Relies(107)), (107, RelyNone), (106, RelyNone));

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        bool Running(string p) => p.Contains("/actions/runs/107/", StringComparison.Ordinal) || p.Contains($"head_sha={Sha(107)}", StringComparison.Ordinal)
            || p.Contains("per_page=20&page=", StringComparison.Ordinal);
        var repeated = reads.GroupBy(p => p, StringComparer.Ordinal).Where(g => g.Count() != 3).Select(g => g.Key).Where(p => !Running(p)).ToList();
        Assert.True(repeated.Count == 0, $"not read once per initial/probe session: {string.Join(", ", repeated)}");
        // ...and what can still change is read again by each walk.
        Assert.True(reads.Count(p => p.EndsWith($"head_sha={Sha(107)}", StringComparison.Ordinal)) > 1, "the running parent's lookup was kept");
        Assert.True(reads.Count(p => p.Contains("per_page=20&page=1", StringComparison.Ordinal)) > 1, "a page that lists a running run was kept");
    }

    // A read that failed is not kept: the next walk reads the run again, as it always has. A run 7 whose first read throws (fresh, so never skipped)
    // while it is only read ahead, or that is unreadable on both reads of one walk (old, so skipped by that walk), is read again when the chain reaches it.
    [Theory]
    [InlineData(4, "500", 1)]
    [InlineData(60, "404", 2)]
    public void A_run_whose_jobs_could_not_be_read_is_read_again_by_the_next_walk(int ageOfRun7, string failure, int times)
    {
        var runs = MainRunsAged(MainNow, (9, "completed", "success", 1, 2), (8, "completed", "success", 1, 3), (7, "completed", "success", 1, ageOfRun7));

        var (posted, _) = JudgeMain(runs, new Dictionary<long, string> { [7] = failure }, new Dictionary<long, int> { [7] = times },
            new Dictionary<long, string> { [9] = Relies(8), [8] = Relies(7), [7] = RelyNone });

        Assert.True(posted.Contains(" success merge-rule ", StringComparison.Ordinal), posted);
    }

    // A parent seen running is read again: it can finish between two walks. A failure it ends in keeps main red, not passed over for an older run;
    // a pass it ends in is a pass (its job list, read while it was going, is not what the next walk sees).
    [Theory]
    [InlineData("failure", " failure merge-rule ")]
    [InlineData("success", " success merge-rule ")]
    public void A_parent_seen_running_that_then_finishes_is_judged_as_it_finished(string conclusion, string expected)
    {
        var running = MainRunsAged(MainNow, (9, "completed", "success", 1, 10), (8, "completed", "success", 1, 20), (7, "in_progress", null, 1, 25), (6, "completed", "success", 1, 90));
        var finished = MainRunsAged(MainNow, (9, "completed", "success", 1, 10), (8, "completed", "success", 1, 20), (7, "completed", conclusion, 1, 25), (6, "completed", "success", 1, 90));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: running, changeAfterLookup: (Sha(7), finished),
            planRecords: new Dictionary<long, string> { [9] = Relies(8), [8] = Relies(7), [7] = RelyNone, [6] = RelyNone });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain, utcNow: () => MainNow);

            Assert.NotEmpty(github.Posted);
            Assert.All(github.Posted, posted => Assert.Contains(expected, posted, StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(config);
        }
    }

    // A record that is not in the shape is an error, never a guess that the run relied on nothing. Its raw text reaches the log, so
    // its control characters are shown as escapes and its length is capped: it can't add a workflow command.
    [Fact]
    public void A_plan_record_that_is_not_in_the_shape_is_an_error_shown_escaped_and_cut_short()
    {
        var runs = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "completed", "failure", 1, 60));

        var (posted, output) = Relied(runs, (8, "base=x\n::error::boom" + new string('a', 200)), (7, RelyNone));

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("unreadable plan-base record 'base=x\\u000a::error::boom", output, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('a', 100), output, StringComparison.Ordinal);
    }
    // The parent has a run on its sha, but main's recent history (the window the judge reads) does not hold it: it cannot be judged, so it is red.
    [Fact]
    public void A_parent_that_is_not_in_mains_recent_runs_is_red()
    {
        var both = MainRunsAged(MainNow, (8, "completed", "success", 1, 20), (7, "completed", "success", 1, 60));
        var childOnly = MainRunsAged(MainNow, (8, "completed", "success", 1, 20));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: both, mainRunPages: [childOnly],
            planRecords: new Dictionary<long, string> { [8] = Relies(7), [7] = RelyNone });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain, utcNow: () => MainNow);

            var posted = Assert.Single(github.Posted);
            Assert.Contains(" failure merge-rule ", posted, StringComparison.Ordinal);
            Assert.Contains("not in main's recent runs", posted, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void A_green_main_lets_a_ready_pull_request_pass()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns((5, "completed", "success", 1), (4, "completed", "failure", 1)));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);

            Assert.Contains("Main: ci.yml run 5 (attempt 1) on c500000; named jobs passed.", output.ToString(), StringComparison.Ordinal);
            Assert.Equal([$"{Head} success merge-rule Copilot reviewed abcdef0; every check passed; independent review on file "], github.Posted);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Theory]
    [InlineData(6, "in_progress", 1, "Main is red (CI c500000): named job light is not green")]
    [InlineData(5, "queued", 2, "")]
    public void A_main_run_still_going_after_a_red_one_still_blocks(long id, string status, int attempt, string description)
    {
        var runs = new List<(long, string, string?, int)> { (id, status, null, attempt) };
        if (id != 5)
            runs.Add((5, "completed", "failure", 1));
        runs.Add((4, "completed", "success", 1));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns([.. runs]));
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Contains(description.Length == 0 ? " success merge-rule " : description,
                Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(config);
        }
    }

    // #10436: #8248 merged on an older run's green while main's newest run, still going, had already failed Windows 8/9, and while a
    // failed-jobs re-run of the run before it was queued. A run still going or cancelled is never evidence, but what it already failed holds.
    [Theory]
    [InlineData("going", "Main is red (CI c600000): named job light failed in run 6, which is still going")]
    [InlineData("rerun", "Main is red (CI c600000): named job light failed in run 6, which is still going")]
    [InlineData("cancelled", "Main is red (CI c600000): named job product (ubuntu-latest) ended cancelled in run 6, which was cancelled")]
    public void A_required_job_already_failed_in_a_newer_main_run_still_going_or_cancelled_holds_main_red(string shape, string description)
    {
        var (posted, output) = JudgedWithRunSix(shape);

        Assert.Contains($" failure merge-rule {description}", posted, StringComparison.Ordinal);
        Assert.Contains("newer than run 5", output, StringComparison.Ordinal);
    }

    // Only a required job's last real result holds: one the re-run already passed, or a job main_green doesn't name, does not; nor does a run
    // older than the evidence that decided.
    [Theory]
    [InlineData("passed-on-rerun")]
    [InlineData("not-required")]
    [InlineData("older-than-evidence")]
    public void A_newer_main_run_still_going_holds_nothing_it_has_not_failed_in_a_required_job(string shape)
    {
        var (posted, _) = JudgedWithRunSix(shape);

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
    }

    // Attempts are read newest-first and the first real result decides: a failure its re-run already passed is never read, so its
    // annotations failing to load (404/5xx) can't turn main to error while the re-run's shards still go (#10440 review r5076544208).
    [Fact]
    public void A_failure_a_newer_attempt_already_passed_is_never_read_for_infra_annotations()
    {
        var jobs = ProductRun().Where(job => job.Key != "light-node").Select((job, i) => (object)new { id = job.Key == "plan" ? PlanJobBase + 6 : 6000 + i, name = job.Key,
            status = job.Key == "product (windows-latest)" ? "in_progress" : "completed", conclusion = job.Key == "product (windows-latest)" ? null : job.Value,
            run_attempt = 1, runner_id = 1, steps = Array.Empty<object>() }).ToList();
        jobs.Add(new { id = 6100, name = "light-node", status = "completed", conclusion = "failure", run_attempt = 1, runner_id = 1,
            steps = new[] { new { name = "Set up job", status = "completed", conclusion = "failure" } } });
        jobs.Add(new { id = 6200, name = "light-node", status = "completed", conclusion = "success", run_attempt = 2, runner_id = 1, steps = Array.Empty<object>() });

        var (posted, _) = JudgeRealMain(new() { [5] = ProductRun() }, going: 6,
            raw: new() { [6] = JsonSerializer.Serialize(new { total_count = jobs.Count, jobs }) }, notes: "gh cut this short");

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
    }

    // Main: run 6 (shaped as asked) above green run 5, or for "older-than-evidence" a green finished run 7 above it.
    static (string Posted, string Output) JudgedWithRunSix(string shape)
    {
        (string Name, string Status, string? Conclusion, int Attempt) Done(string name, int attempt = 1, string conclusion = "success") => (name, "completed", conclusion, attempt);
        (string Name, string Status, string? Conclusion, int Attempt)[] jobs = shape switch
        {
            "going" or "older-than-evidence" => [Done("plan"), Done("light", conclusion: "failure"), Done("app (win-x64)"), Done("app (win-arm64)"), ("product (ubuntu-latest)", "in_progress", null, 1)],
            "rerun" => [Done("plan"), Done("plan", 2), Done("light", conclusion: "failure"), ("light", "queued", null, 2), Done("app (win-x64)"), Done("app (win-x64)", 2),
                Done("app (win-arm64)"), Done("app (win-arm64)", 2), Done("product (ubuntu-latest)"), Done("product (ubuntu-latest)", 2)],
            "cancelled" => [Done("plan"), Done("light"), Done("app (win-x64)"), Done("app (win-arm64)"), Done("product (ubuntu-latest)", conclusion: "cancelled")],
            "passed-on-rerun" => [Done("plan"), Done("plan", 2), Done("light", conclusion: "failure"), Done("light", 2), Done("app (win-x64)"), Done("app (win-x64)", 2),
                Done("app (win-arm64)"), Done("app (win-arm64)", 2), ("product (ubuntu-latest)", "in_progress", null, 2)],
            "not-required" => [Done("plan"), Done("attest", conclusion: "failure"), ("light", "in_progress", null, 1), ("product (ubuntu-latest)", "queued", null, 1)],
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var six = shape switch
        {
            "rerun" or "passed-on-rerun" => (6L, "queued", (string?)null, 2),
            "cancelled" => (6L, "completed", "cancelled", 1),
            _ => (6L, "in_progress", null, 1),
        };
        var runs = shape == "older-than-evidence" ? new[] { (7L, "completed", (string?)"success", 1), six, (5L, "completed", "success", 1) } : [six, (5L, "completed", "success", 1)];
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns(runs),
            jobsByRun: new Dictionary<long, string> { [6] = JsonSerializer.Serialize(new { total_count = jobs.Length,
                jobs = jobs.Select((j, i) => new { id = j.Name == "plan" ? PlanJobBase + 6 : i + 1, name = j.Name, status = j.Status, conclusion = j.Conclusion, run_attempt = j.Attempt }) }) });
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);
            return (Assert.Single(github.Posted), output.ToString());
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void The_fixes_main_label_exempts_only_the_main_check_so_a_sensitive_fix_still_needs_its_receipt()
    {
        var red = new MainFact("failure", "main is red (CI c500000): waiting for main to be fixed");
        string[] files = ["tests/AgentBridge.Quality.Tests/MergeRuleTests.cs"];

        var unreviewed = MergeRule.Evaluate(Config, red, Pr(files, labels: ["fixes-main", "security"]))!;
        var reviewed = MergeRule.Evaluate(Config, red, Pr(files, labels: ["Fixes-Main", "security"], statuses: [First(), Second()]))!;
        var unlabelled = MergeRule.Evaluate(Config, red, Pr(files, labels: ["security"], statuses: [First(), Second()]))!;

        Assert.Equal(("failure", "Needs an independent review of abcdef0: it's marked as a security change"), (unreviewed.State, unreviewed.Description));
        Assert.Equal(("success", "Copilot reviewed abcdef0; every check passed; independent review on file; fixes-main bypass used"), (reviewed.State, reviewed.Description));
        Assert.Equal(("failure", "Main is red (CI c500000): waiting for main to be fixed"), (unlabelled.State, unlabelled.Description));
    }

    // Like any other read, main's CI unread or with unfinished named jobs fails every pull request it would
    // block, rather than let one merge onto a main no one could see.
    [Fact]
    public void Main_unreadable_or_with_unfinished_named_jobs_fails_closed()
    {
        var plain = GraphQLPullRequest(Head);
        var fix = GraphQLPullRequest(Older, labels: ["fixes-main"], number: 7);
        var unreadable = new FakeGitHub(plain, listed: [plain, fix], byNumber: new Dictionary<int, string> { [42] = plain, [7] = fix }, failMain: true,
            files: """{"files": [{"filename": "tests/AgentBridge.Quality.Tests/MergeRuleTests.cs"}]}""");
        var unfinished = new FakeGitHub(plain, mainRuns: MainRuns((5, "in_progress", null, 1)));
        var config = WriteConfig();
        try
        {
            var exit = MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), unreadable, OnMain);
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), unfinished, OnMain);

            Assert.Equal(1, exit);
            // Independent heads finish in either order; both exact verdicts must still be posted.
            Assert.Equal(
                new[] { $"{Head} error merge-rule Couldn't read main's CI: gh: HTTP 502 ",
                    $"{Older} success merge-rule Copilot reviewed 0000000; every check passed; independent review on file; fixes-main bypass used " }.Order(StringComparer.Ordinal),
                unreadable.Posted.Order(StringComparer.Ordinal));
            Assert.Equal([$"{Head} failure merge-rule No completed CI product evidence on main: waiting for one "], unfinished.Posted);
        }
        finally
        {
            File.Delete(config);
        }
    }

    // JsonDocument.Parse throws JsonReaderException, a subclass of JsonException: a garbled
    // answer must fail closed like any other unreadable one, not crash the run.
    [Fact]
    public void A_garbled_answer_about_main_fails_closed_rather_than_crashing_the_run()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: "<html>502 Bad Gateway</html>");
        var config = WriteConfig();
        try
        {
            var exit = MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Equal(1, exit);
            Assert.StartsWith($"{Head} error merge-rule Couldn't read main's CI: ", Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(config);
        }
    }

    // A rate limit or other transient failure reading main's CI must not error every open pull request: a head keeps
    // its earlier blocking verdict, an earlier success is held as pending (still not mergeable), and only a head with
    // no earlier verdict gets the error. A permanent failure still errors every head. The run still fails, so it isn't checkpointed.
    [Theory]
    [InlineData("gh api repos/o/r/git/ref/heads/main failed (1): gh: API rate limit exceeded for installation ID 9. (HTTP 403)", true)]
    [InlineData("gh: HTTP 429", true)]
    [InlineData("gh: You have exceeded a secondary rate limit. (HTTP 403)", true)]
    [InlineData("GitHub's GraphQL API answered with errors: RATE_LIMITED", true)]
    [InlineData("gh: HTTP 502 after 3 attempts", true)]
    [InlineData("gh: Not Found (HTTP 404)", false)]
    [InlineData("gh: HTTP 404: unexpected EOF", false)]
    [InlineData("unreadable plan-base record 'timeout'", false)]
    public void A_transient_main_read_keeps_each_heads_earlier_verdict(string error, bool transient)
    {
        const string Fresh = "2222222123456789abcdef0123456789abcdef01";
        var failed = GraphQLPullRequest(Head, mergeRule: ("failure", "Needs an independent review of abcdef0"));
        var passed = GraphQLPullRequest(Older, mergeRule: ("success", "Copilot reviewed 0000000; every check passed"), number: 7);
        var unjudged = GraphQLPullRequest(Fresh, number: 8);
        var github = new FakeGitHub(failed, listed: [failed, passed, unjudged], byNumber: new Dictionary<int, string> { [42] = failed, [7] = passed, [8] = unjudged })
        {
            MainError = error,
        };
        var config = WriteConfig();
        var output = new StringWriter();
        try
        {
            var exit = MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);

            Assert.Equal(1, exit);
            var unread = $"Couldn't read main's CI: {error}";
            Assert.Equal(
                (transient
                    ? new[] { $"{Older} pending merge-rule {unread} ", $"{Fresh} error merge-rule {unread} " }
                    : new[] { $"{Head} error merge-rule {unread} ", $"{Older} error merge-rule {unread} ", $"{Fresh} error merge-rule {unread} " })
                .Order(StringComparer.Ordinal),
                github.Posted.Order(StringComparer.Ordinal));
            Assert.Equal(transient, output.ToString().Contains("#42 abcdef0 error: " + unread + " (kept the earlier verdict: main's CI is unreadable for now)", StringComparison.Ordinal));
            Assert.DoesNotContain(github.Checkpoints, c => c.State == "success");
        }
        finally
        {
            File.Delete(config);
        }
    }

    // Once main reads again, the next run judges every head afresh: the held verdicts are not sticky.
    [Fact]
    public void After_a_rate_limited_main_read_the_next_run_posts_the_real_verdict()
    {
        var failed = GraphQLPullRequest(Head, mergeRule: ("failure", "Needs an independent review of abcdef0"));
        var github = new FakeGitHub(failed) { MainError = "gh: HTTP 429" };
        var config = WriteConfig();
        try
        {
            var limited = MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Equal(1, limited);
            Assert.Empty(github.Posted);

            github.MainError = null;
            var exit = MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);

            Assert.Equal(0, exit);
            Assert.Equal([$"{Head} success merge-rule Copilot reviewed abcdef0; every check passed; independent review on file "], github.Posted);
        }
        finally
        {
            File.Delete(config);
        }
    }

    // The sweep marker is a commit status on main's head, and `status` fires on every context: the marker's context must be
    // skipped like merge-rule's own, in the job's `if:` AND in the admission group, or each marker post would start a run.
    [Fact]
    public void The_sweep_marker_context_is_skipped_in_both_the_job_if_and_the_admission_group()
    {
        var text = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"));

        Assert.Equal(2, Regex.Matches(text, "github.event.context != 'merge-rule-sweep'").Count);
    }

    // CI finishing on main must re-judge every pull request, so their verdicts follow main to red
    // and back; main's other runs still start nothing. CI starting on main (a push run) sweeps too: it is how
    // the rule learns main moved and records its generation, once per move, since GitHub refuses this workflow
    // a push trigger (#9909). No other start judges anything (#6326).
    [Theory]
    [InlineData("workflow_run", "completed", "CI", "main", "push", "danswett/agent-bridge", null, true)]
    [InlineData("workflow_run", "requested", "CI", "main", "push", "danswett/agent-bridge", null, true)]
    [InlineData("workflow_run", "requested", "CI", "main", "push", "someone/fork", null, false)]
    [InlineData("workflow_run", "requested", "CI", "topic", "push", "danswett/agent-bridge", null, false)]
    [InlineData("workflow_run", "in_progress", "CI", "main", "push", "danswett/agent-bridge", null, false)]
    [InlineData("workflow_run", "requested", "Pages", "main", "push", "danswett/agent-bridge", null, false)]
    [InlineData("workflow_run", "completed", "Pages", "main", "push", "danswett/agent-bridge", null, false)]
    [InlineData("workflow_run", "completed", "CI", "main", "workflow_dispatch", "danswett/agent-bridge", null, false)]
    [InlineData("workflow_run", "requested", "CI", "quality/x", "pull_request", "danswett/agent-bridge", null, false)]
    [InlineData("workflow_run", "requested", "CI", "main", "pull_request", "someone/fork", null, false)]
    [InlineData("workflow_run", "in_progress", "CI", "main", "pull_request", "someone/fork", null, true)]
    [InlineData("workflow_run", "completed", "CI", "main", "pull_request", "someone/fork", null, true)]
    [InlineData("status", null, null, null, null, null, "merge-rule", false)]
    [InlineData("status", null, null, null, null, null, "merge-rule-sweep", false)]
    [InlineData("status", null, null, null, null, null, "merge-rule-generation", false)]
    [InlineData("status", null, null, null, null, null, "independent-review", true)]
    [InlineData("schedule", null, null, null, null, null, null, true)]
    [InlineData("workflow_dispatch", null, null, null, null, null, null, true)]
    [InlineData("push", null, null, "main", null, null, null, true)]
    [InlineData("pull_request_target", null, null, null, null, null, null, true)]
    [InlineData("check_suite", null, null, "main", null, null, null, false)]
    [InlineData("check_suite", null, null, "topic", null, null, null, true)]
    public void The_merge_rule_workflow_judges_again_when_CI_finishes_on_main(string eventName, string? action, string? workflow, string? branch, string? runEvent, string? headRepo, string? context, bool runs)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule.yml"))));
        var job = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)
            .Children[new YamlScalarNode("jobs")]).Children[new YamlScalarNode("evaluate")];
        var condition = ((YamlScalarNode)job.Children[new YamlScalarNode("if")]).Value!;
        var github = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["github.repository"] = "danswett/agent-bridge",
            ["github.event_name"] = eventName,
            ["github.event.action"] = action,
            ["github.event.context"] = context,
            ["github.event.check_suite.head_branch"] = branch,
            ["github.event.workflow_run.name"] = workflow,
            ["github.event.workflow_run.head_branch"] = branch,
            ["github.event.workflow_run.event"] = runEvent,
            ["github.event.workflow_run.head_repository.full_name"] = headRepo,
        };

        Assert.Equal(runs, IfExpression.Evaluate(condition, github));
        github["needs.backstop.outputs.proceed"] = "false";
        Assert.Equal(runs && eventName != "schedule", IfExpression.Evaluate(condition, github));
        github["needs.backstop.outputs.proceed"] = null;
        Assert.Equal(runs, IfExpression.Evaluate(condition, github));
        var document = (YamlMappingNode)stream.Documents[0].RootNode;
        var admission = Assert.IsType<YamlMappingNode>(document.Children[new YamlScalarNode("concurrency")]);
        var writer = (YamlMappingNode)job.Children[new YamlScalarNode("concurrency")];
        string Scalar(YamlMappingNode node, string key) => node.Children[new YamlScalarNode(key)].ToString();
        var group = Scalar(admission, "group");
        Assert.StartsWith("merge-rule-admit-v2-${{", group, StringComparison.Ordinal);
        var cancel = Scalar(admission, "cancel-in-progress").Replace("${{", "").Replace("}}", "");
        var writerGroup = Scalar(writer, "group").Trim();
        var judgeStep = ((YamlSequenceNode)job.Children[new YamlScalarNode("steps")]).Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue(new YamlScalarNode("name"), out var n) && n.ToString() == "Judge and post merge-rule");
        var lockedHead = ((YamlMappingNode)judgeStep.Children[new YamlScalarNode("env")]).Children[new YamlScalarNode("LOCKED_HEAD")].ToString().Trim();
        Assert.Equal("false", Scalar(writer, "cancel-in-progress"));
        Assert.Equal("max", Scalar(writer, "queue"));
        // Head locks only with the merge step on (barrier slice 4).
        github["vars.MERGE_STEP"] = "on";
        foreach (var head in new[] { "head-a", "head-b" })
        {
            github["github.run_id"] = "run-" + head;
            github["github.event.pull_request.head.sha"] = eventName == "pull_request_target" ? head : null;
            github["github.event.sha"] = eventName == "status" ? head : null;
            github["github.event.check_suite.head_sha"] = eventName == "check_suite" ? head : null;
            github["github.event.check_suite.head_branch"] = branch;
            github["github.event.workflow_run.head_sha"] = eventName == "workflow_run" ? head : null;
            var sweep = eventName == "schedule" ? "backstop" : eventName == "workflow_dispatch" ? "dispatch"
                : eventName == "push" || eventName == "workflow_run" && branch == "main" && headRepo == "danswett/agent-bridge" ? "sweep" : null;
            Assert.Equal(!runs ? "run-" + head : sweep ?? head,
                IfExpression.Value(group[(group.IndexOf("${{", StringComparison.Ordinal) + 3)..^2], github));
            // Scoped admission cancels queued jobs, while the running writer's job guard survives cancellation.
            Assert.IsType<bool>(IfExpression.Value(cancel, github));
            Assert.Equal(eventName is "pull_request_target" or "status"
                || eventName == "check_suite" && branch != "main"
                || eventName == "workflow_run" && (branch != "main" || headRepo != "danswett/agent-bridge"),
                IfExpression.Evaluate(cancel, github));
            github["vars.FLEET_MERGERULE"] = "off";
            Assert.IsType<bool>(IfExpression.Value(cancel, github));
            Assert.False(IfExpression.Evaluate(cancel, github));
            github["vars.FLEET_MERGERULE"] = null;
            var name = Scalar(job, "name");
            if (runs)
            {
                Assert.Equal(sweep is null ? "merge-rule-scoped-v1" : "merge-rule-sweep-v1",
                    IfExpression.Value(name[3..^2], github));
                // A scoped writer holds only its head's lock, and judges exactly that head; a sweep holds the global one.
                // Labels (holds) and the MERGE_RULE_HEAD_LOCK switch keep the global lock too. Two heads, two locks.
                Assert.Equal(sweep is null ? "merge-rule-head-" + head : "merge-rule-writer-v2", IfExpression.Value(writerGroup[3..^2], github));
                Assert.Equal(sweep is null ? head : "", IfExpression.Value(lockedHead[3..^2], github));
                foreach (var (key, value, restore) in new (string, string?, string?)[] { ("vars.FLEET_MERGERULE", "off", null),
                    ("vars.MERGE_RULE_HEAD_LOCK", "off", null), ("vars.MERGE_STEP", null, "on"), ("vars.MERGE_STEP", "off", "on") })
                {
                    github[key] = value;
                    Assert.Equal("merge-rule-writer-v2", IfExpression.Value(writerGroup[3..^2], github));
                    Assert.Equal("", IfExpression.Value(lockedHead[3..^2], github));
                    github[key] = restore;
                }
                if (eventName == "pull_request_target")
                {
                    github["github.event.action"] = "labeled";
                    Assert.Equal("merge-rule-writer-v2", IfExpression.Value(writerGroup[3..^2], github));
                    Assert.Equal("", IfExpression.Value(lockedHead[3..^2], github));
                    github["github.event.action"] = action;
                }
            }
        }
        github["vars.FLEET_MERGERULE"] = "off";
        Assert.Equal(!runs ? "run-head-b" : eventName == "schedule" ? "backstop" : eventName == "workflow_dispatch" ? "dispatch" : "sweep",
            IfExpression.Value(group[(group.IndexOf("${{", StringComparison.Ordinal) + 3)..^2], github));
    }

    // A status event judges again on any failure, error or pending, whatever its context, and on a success only for
    // the contexts the verdict reads by name (the receipts, Copilot's, CodeQL's); merge-rule's own posts never.
    // The accepted residual (#4104, the run backlog): an unlisted status going pending to success waits for the next
    // event or sweep: a slower merge, never a wrong verdict, since every state that can hold a pull request still acts.
    [Theory]
    [InlineData("external-policy", "failure", true)]
    [InlineData("external-policy", "error", true)]
    [InlineData("external-policy", "pending", true)]
    [InlineData("external-policy", "success", false)]
    [InlineData("independent-review", "success", true)]
    [InlineData("independent-review-2", "success", true)]
    [InlineData("independent-review", "failure", true)]
    [InlineData("Copilot code review", "success", true)]
    [InlineData("CodeQL", "success", true)]
    [InlineData("merge-rule", "failure", false)]
    [InlineData("merge-rule", "success", false)]
    [InlineData("merge-rule-generation", "pending", false)]
    [InlineData("merge-rule-generation", "success", false)]
    public void A_status_judges_again_on_any_failure_error_or_pending_but_on_success_only_for_the_contexts_read_by_name(string context, string state, bool runs)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        var document = (YamlMappingNode)stream.Documents[0].RootNode;
        var job = (YamlMappingNode)((YamlMappingNode)document["jobs"])["evaluate"];
        var group = ((YamlMappingNode)document["concurrency"])["group"].ToString();
        var github = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["github.event_name"] = "status", ["github.event.context"] = context, ["github.event.state"] = state,
            ["github.event.sha"] = Head, ["github.run_id"] = "run-1",
        };

        Assert.Equal(runs, IfExpression.Evaluate(job["if"].ToString(), github));
        // Admission agrees: a status that doesn't judge holds no head's slot, so it never cancels one that does.
        Assert.Equal(runs ? Head : "run-1", IfExpression.Value(group[(group.IndexOf("${{", StringComparison.Ordinal) + 3)..^2], github));
    }

    [Fact]
    public void Cancellation_preserves_a_running_scoped_writer_that_may_have_promoted_itself_to_recovery()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        var document = (YamlMappingNode)stream.Documents[0].RootNode;
        var evaluate = (YamlMappingNode)((YamlMappingNode)document["jobs"])["evaluate"];
        var script = string.Join("\n", ((YamlSequenceNode)evaluate["steps"]).Cast<YamlMappingNode>()
            .Where(s => s.Children.ContainsKey("run")).Select(s => s["run"].ToString()));
        Assert.Contains("pull_request_target) [ -n \"$PR_NUMBER\" ] && scope=(--pr \"$PR_NUMBER\")", script, StringComparison.Ordinal);
        Assert.Contains("status) [ -n \"$STATUS_SHA\" ] && scope=(--sha \"$STATUS_SHA\")", script, StringComparison.Ordinal);
        Assert.Contains("workflow_run) [ -n \"$RUN_SHA\" ] && { [ \"$RUN_BRANCH\" != main ] || [ \"$RUN_REPOSITORY\" != \"$GITHUB_REPOSITORY\" ]; } && scope=(--sha \"$RUN_SHA\")", script, StringComparison.Ordinal);
        Assert.Contains("check_suite) [ -n \"$SUITE_SHA\" ] && [ \"$SUITE_BRANCH\" != main ] && scope=(--sha \"$SUITE_SHA\")", script, StringComparison.Ordinal);
        var context = new Dictionary<string, string?> { ["github.event_name"] = "pull_request_target", ["cancelled"] = "true" };
        Assert.True(IfExpression.EvaluateJob(evaluate["if"].ToString(), context));
        context["github.event_name"] = "status";
        context["github.event.context"] = "merge-rule";
        Assert.False(IfExpression.EvaluateJob(evaluate["if"].ToString(), context));
        var writer = (YamlMappingNode)evaluate["concurrency"];
        Assert.Equal("false", writer["cancel-in-progress"].ToString());
        // One post per head, its verdict: nothing marks the head pending before judging, so a cancel mid-run leaves
        // the last verdict standing until the newer run posts its own.
        var github = new FakeGitHub(GraphQLPullRequest(Head));
        var config = WriteConfig();
        try
        {
            Assert.Equal(0, MergeRuleCommand.Run(["--sha", Head, "--config", config, "--post"], new StringWriter(), github, OnMain));
            Assert.StartsWith($"{Head} ", Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }
    // Each sweep source has its own admission slot and none cancels (#4104): a cron run can't replace or cancel a main
    // sweep waiting for the writer lock, nor can a dispatch; a newer main sweep replaces only the main sweep waiting.
    [Fact]
    public void A_waiting_main_sweep_survives_a_cron_run_and_a_dispatch()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        var admission = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["concurrency"];
        var group = admission["group"].ToString();
        var cancel = admission["cancel-in-progress"].ToString().Replace("${{", "").Replace("}}", "");
        Dictionary<string, string?> Run(string eventName, string id) => new(StringComparer.OrdinalIgnoreCase)
        {
            ["github.repository"] = "danswett/agent-bridge", ["github.event_name"] = eventName, ["github.run_id"] = id,
            ["github.event.action"] = eventName == "workflow_run" ? "completed" : null,
            ["github.event.workflow_run.name"] = eventName == "workflow_run" ? "CI" : null,
            ["github.event.workflow_run.event"] = eventName == "workflow_run" ? "push" : null,
            ["github.event.workflow_run.head_branch"] = eventName == "workflow_run" ? "main" : null,
            ["github.event.workflow_run.head_sha"] = eventName == "workflow_run" ? Head : null,
            ["github.event.workflow_run.head_repository.full_name"] = eventName == "workflow_run" ? "danswett/agent-bridge" : null,
        };
        string Slot(Dictionary<string, string?> run) => (string)IfExpression.Value(group[(group.IndexOf("${{", StringComparison.Ordinal) + 3)..^2], run)!;
        var main = Run("workflow_run", "run-main");
        var cron = Run("schedule", "run-cron");
        var dispatch = Run("workflow_dispatch", "run-dispatch");

        Assert.Equal(["merge-rule-admit-v2-sweep", "merge-rule-admit-v2-backstop", "merge-rule-admit-v2-dispatch"],
            new[] { main, cron, dispatch }.Select(r => "merge-rule-admit-v2-" + Slot(r)));
        Assert.All(new[] { main, cron, dispatch }, run => Assert.False(IfExpression.Evaluate(cancel, run)));
        Assert.Equal(Slot(main), Slot(Run("workflow_run", "run-main-2")));
    }
    [Theory]
    [InlineData("skipped", false, true)]
    [InlineData("skipped", true, true)]
    [InlineData("failure", false, true)]
    public void An_event_evaluates_when_the_cron_only_backstop_is_skipped(string result, bool cancelled, bool runs)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"];
        var condition = ((YamlMappingNode)jobs["evaluate"])["if"].ToString();
        Assert.Contains("always()", condition);
        var context = new Dictionary<string, string?>
        {
            ["github.event_name"] = "pull_request_target",
            ["needs.backstop.result"] = result,
            ["cancelled"] = cancelled ? "true" : "false",
        };
        Assert.Equal(runs, IfExpression.EvaluateJob(condition, context));
        Assert.False(IfExpression.EvaluateJob(condition.Replace("always() && ", "", StringComparison.Ordinal), context));
    }

    [Theory]
    [InlineData("github-actions", "topic", false)]
    [InlineData("github-actions", "main", false)]
    [InlineData("github", "topic", true)]
    [InlineData("other-policy", "topic", true)]
    [InlineData(null, "topic", true)]
    [InlineData("other-policy", "main", false)]
    public void Only_external_off_main_suites_take_a_writer_slot(string? app, string branch, bool runs)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        var document = (YamlMappingNode)stream.Documents[0].RootNode;
        var job = (YamlMappingNode)((YamlMappingNode)document["jobs"])["evaluate"];
        var group = ((YamlMappingNode)document["concurrency"])["group"].ToString();
        var context = new Dictionary<string, string?>
        {
            ["github.event_name"] = "check_suite",
            ["github.event.check_suite.head_branch"] = branch,
            ["github.event.check_suite.head_sha"] = Head,
            ["github.event.check_suite.app.slug"] = app,
            ["github.run_id"] = "skipped-suite",
        };
        Assert.Equal(runs, IfExpression.EvaluateJob(job["if"].ToString(), context));
        Assert.Equal(runs ? Head : "skipped-suite", IfExpression.Value(group[(group.IndexOf("${{", StringComparison.Ordinal) + 3)..^2], context));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_running_writer_keeps_its_steps_on_supersession_but_never_posts_after_a_failed_step(bool off, bool failed)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        var job = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"])["evaluate"];
        var context = new Dictionary<string, string?>
        {
            ["cancelled"] = "true",
            ["failure"] = failed ? "true" : "false",
            ["github.event_name"] = "pull_request_target",
            ["vars.FLEET_MERGERULE"] = off ? "off" : null,
            ["steps.evaluator.outputs.cache-hit"] = "true",
        };
        // The control runner's own steps (AB_CI_CONTROL_RUNNER) run only there, and under the same guards.
        foreach (var control in new[] { false, true })
        foreach (var step in ((YamlSequenceNode)job["steps"]).Cast<YamlMappingNode>())
        {
            context["runner.environment"] = control ? "self-hosted" : "github-hosted";
            var name = step.Children.TryGetValue("name", out var value) ? value.ToString() : "";
            var expected = !failed && (name switch
            {
                "Let a burst of events settle" or "Build main's evaluator" or "Main's whole tree, to build its evaluator"
                    or "The .NET SDK, to build main's evaluator" => off,
                "Restore main's built evaluator" => !off,
                "This job's own NuGet and .NET state (control runner only)" => control,
                "NuGet through the runner's mirror (control runner only)" => control && off,
                _ => true,
            });
            Assert.True(step.Children.ContainsKey("if"), $"Cancellation must not skip {name} via implicit success().");
            Assert.Equal(expected, IfExpression.Evaluate(step["if"].ToString(), context));
        }
    }

    [Theory]
    [InlineData("synchronize", "success")]
    [InlineData("labeled", "failure")]
    [InlineData("unlabeled", "success")]
    [InlineData("ready_for_review", "success")]
    [InlineData("converted_to_draft", "failure")]
    [InlineData("edited", null)]
    public void Coalesced_PR_events_read_current_state_instead_of_the_displaced_event_payload(string action, string? state)
    {
        var current = System.Text.Json.Nodes.JsonNode.Parse(GraphQLPullRequest(Older))!;
        var pr = current["data"]!["repository"]!["pullRequest"]!;
        if (action == "labeled") { pr["labels"] = new System.Text.Json.Nodes.JsonObject { ["totalCount"] = 1, ["nodes"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["name"] = "hold" }) }; }
        if (action == "converted_to_draft") { pr["isDraft"] = true; }
        if (action == "edited") { pr["baseRefName"] = "other"; }
        var github = new FakeGitHub(current.ToJsonString(), listed: [GraphQLPullRequest(Head, labels: ["hold"])]);
        var config = WriteConfig();
        try
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
            var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"];
            var steps = (YamlSequenceNode)((YamlMappingNode)jobs["evaluate"])["steps"];
            Assert.Contains(steps.Cast<YamlMappingNode>(), step => step.Children.TryGetValue("run", out var run) &&
                run.ToString().Contains("pull_request_target) [ -n \"$PR_NUMBER\" ] && scope=(--pr \"$PR_NUMBER\")", StringComparison.Ordinal));
            RecordMain(github, config);
            MergeRuleCommand.Run(["--pr", "42", "--config", config, "--post"], new StringWriter(), github, OnMain);
            if (state is null) { Assert.Empty(github.Posted); }
            else { Assert.StartsWith($"{Older} {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal); }
        }
        finally { File.Delete(config); }
    }

    /// <summary>
    /// Just enough of GitHub's expression language for a job's <c>if</c>: (), !, ==, !=, &amp;&amp;
    /// and ||, over string and nonnegative integer literals and context values. Strings are
    /// compared without regard to case as GitHub does. Missing context values are null.
    /// </summary>
    internal static class IfExpression
    {
        public static bool Evaluate(string condition, IReadOnlyDictionary<string, string?> context) => Truthy(Value(condition, context));

        public static bool EvaluateJob(string condition, IReadOnlyDictionary<string, string?> context) =>
            (Regex.IsMatch(condition, @"\b(always|cancelled|failure|success)\s*\(")
             || context.TryGetValue("needs.backstop.result", out var result) && result == "success"
             && !(context.TryGetValue("cancelled", out var cancelled) && cancelled == "true"))
            && Evaluate(condition, context);

        public static object? Value(string condition, IReadOnlyDictionary<string, string?> context)
        {
            var tokens = System.Text.RegularExpressions.Regex.Matches(condition, @"\s*(\(|\)|,|&&|\|\||==|!=|!|'(?:[^']|'')*'|[0-9]+|[A-Za-z_][A-Za-z0-9_.*\-]*)\s*")
                .Select(m => m.Groups[1].Value).ToList();
            Assert.Equal(System.Text.RegularExpressions.Regex.Replace(condition, @"\s", ""), string.Concat(tokens).Replace(" ", "", StringComparison.Ordinal));
            var position = 0;
            var result = Or();
            Assert.Equal(tokens.Count, position);
            return result;

            object? Or()
            {
                var left = And();
                while (position < tokens.Count && tokens[position] == "||")
                {
                    position++;
                    var right = And();
                    left = Truthy(left) ? left : right;
                }
                return left;
            }

            object? And()
            {
                var left = Compare();
                while (position < tokens.Count && tokens[position] == "&&")
                {
                    position++;
                    var right = Compare();
                    left = Truthy(left) ? right : left;
                }
                return left;
            }

            object? Compare()
            {
                var left = Primary();
                if (position < tokens.Count && tokens[position] is "==" or "!=")
                {
                    var equal = tokens[position++] == "==";
                    var right = Primary();
                    // GitHub's loose equality: a value that isn't there (null) equals '' as well as null.
                    var same = left is string l && right is string r ? string.Equals(l, r, StringComparison.OrdinalIgnoreCase)
                        : left is null or "" && right is null or "";
                    return equal == same;
                }
                return left;
            }

            object? Primary()
            {
                var token = tokens[position++];
                if (token == "(")
                {
                    var inner = Or();
                    Assert.Equal(")", tokens[position++]);
                    return inner;
                }
                if (token == "!")
                    return !Truthy(Primary());
                if (token is "true" or "false")
                    return token == "true";
                if (int.TryParse(token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
                    return number;
                if (token == "format")
                {
                    Assert.Equal("(", tokens[position++]);
                    var format = Assert.IsType<string>(Or());
                    var args = new List<object?>();
                    while (tokens[position] == ",") { position++; args.Add(Or()); }
                    Assert.Equal(")", tokens[position++]);
                    return string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args.ToArray());
                }
                if (token == "fromJSON")
                {
                    // Enough of GitHub's fromJSON for a number, or an array of strings, held in a variable.
                    Assert.Equal("(", tokens[position++]);
                    var json = Assert.IsType<string>(Or());
                    Assert.Equal(")", tokens[position++]);
                    return json.TrimStart().StartsWith('[') ? System.Text.Json.JsonSerializer.Deserialize<string[]>(json)
                        : int.Parse(json, System.Globalization.CultureInfo.InvariantCulture);
                }
                if (token == "contains")
                {
                    // GitHub's contains on two strings: a substring, ignoring case; on an array: a member, ignoring case.
                    Assert.Equal("(", tokens[position++]);
                    var search = Or();
                    Assert.Equal(",", tokens[position++]);
                    var item = Or();
                    Assert.Equal(")", tokens[position++]);
                    return item is string i && (search is string s ? s.Contains(i, StringComparison.OrdinalIgnoreCase)
                        : search is string[] array && array.Contains(i, StringComparer.OrdinalIgnoreCase));
                }
                if (token == "startsWith")
                {
                    // GitHub's startsWith ignores case, and is false for a value that isn't there.
                    Assert.Equal("(", tokens[position++]);
                    var text = Or();
                    Assert.Equal(",", tokens[position++]);
                    var prefix = Assert.IsType<string>(Or());
                    Assert.Equal(")", tokens[position++]);
                    return text is string s && s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                }
                if (token == "endsWith")
                {
                    // GitHub's endsWith casts both to strings and ignores case.
                    Assert.Equal("(", tokens[position++]);
                    var text = Or();
                    Assert.Equal(",", tokens[position++]);
                    var suffix = Assert.IsType<string>(Or());
                    Assert.Equal(")", tokens[position++]);
                    return Convert.ToString(text, System.Globalization.CultureInfo.InvariantCulture) is { } s && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
                }
                if (token is "always" or "cancelled" or "failure" or "success")
                {
                    Assert.Equal("(", tokens[position++]);
                    Assert.Equal(")", tokens[position++]);
                    bool Is(string name) => context.TryGetValue(name, out var state) && state == "true";
                    return token == "always" || (token == "success" ? !Is("failure") && !Is("cancelled") : Is(token));
                }
                if (token.StartsWith('\''))
                    return token[1..^1].Replace("''", "'", StringComparison.Ordinal);
                return context.TryGetValue(token, out var value) ? value : null;
            }

        }

        static bool Truthy(object? value) => value switch { bool b => b, int n => n != 0, string s => s.Length > 0, string[] => true, _ => false };
    }

    // The merge-rule GitHub App (docs/merge-rule-app.md).
    const long MergeRuleAppId = 5607979;

    // Reads the live repository, like CatalogTests: the ruleset must require only what something
    // posts, or every pull request waits forever; and nothing else may post merge-rule's name.
    [Fact]
    public void The_rulesets_required_checks_are_the_gate_and_the_merge_rule_and_no_workflow_job_takes_either_name_by_mistake()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        MergeRuleConfig.Load(Path.Combine(root, "quality", "merge-rule.yml"));
        static string[] Contexts(JsonElement checks) =>
            checks.EnumerateArray().Select(c => c.GetProperty("context").GetString()!).Order(StringComparer.Ordinal).ToArray();
        using var ruleset = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "quality", "ruleset-main.json")));
        using var classic = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "quality", "branch-protection-main.json")));
        var required = Contexts(ruleset.RootElement.GetProperty("rules").EnumerateArray()
            .Single(r => r.GetProperty("type").GetString() == "required_status_checks")
            .GetProperty("parameters").GetProperty("required_status_checks"));

        Assert.Equal(["merge-rule", "quality-gate"], required);
        // merge-rule must come from the merge-rule App, whose key only main's environment holds:
        // from GitHub Actions (15368), any pull request's own workflow could post it (#524's review).
        var apps = ruleset.RootElement.GetProperty("rules").EnumerateArray()
            .Single(r => r.GetProperty("type").GetString() == "required_status_checks")
            .GetProperty("parameters").GetProperty("required_status_checks").EnumerateArray()
            .ToDictionary(c => c.GetProperty("context").GetString()!, c => c.GetProperty("integration_id").GetInt64());
        Assert.Equal(15368, apps["quality-gate"]);
        Assert.Equal(MergeRuleAppId, apps["merge-rule"]);
        // Migrating from the classic protection drops none of its checks.
        Assert.Empty(Contexts(classic.RootElement.GetProperty("required_status_checks").GetProperty("checks")).Except(required));
        var jobs = Directory.EnumerateFiles(Path.Combine(root, ".github", "workflows"), "*.yml")
            .SelectMany(f => Completeness.WorkflowJobs(File.ReadAllText(f)).Select(j => (File: Path.GetFileName(f), Job: j)))
            .ToList();
        Assert.DoesNotContain(jobs, j => j.Job == MergeRule.StatusContext);
        Assert.Contains(("ci.yml", "quality-gate"), jobs);
    }

    [Theory]
    [InlineData("red", "failure")]
    [InlineData("running", "failure")]
    [InlineData("skipped", "success")]
    [InlineData("plan-failed", "failure")]
    [InlineData("family-skipped", "success")]
    [InlineData("family-absent", "failure")]
    [InlineData("cancelled", "failure")]
    [InlineData("neutral", "failure")]
    [InlineData("missing", "failure")]
    [InlineData("matrix-missing", "failure")]
    [InlineData("matrix-renamed", "failure")]
    [InlineData("invalid-attempt", "error")]
    [InlineData("rerun", "success")]
    [InlineData("rerun-running", "success")]
    [InlineData("missing-run", "failure")]
    [InlineData("installer-red", "success")]
    [InlineData("installer-pending", "success")]
    public void Main_requires_every_named_matrix_instance_at_its_latest_attempt(string scenario, string state)
    {
        object Job(long id, string name, string status = "completed", string? conclusion = "success", int attempt = 1) =>
            new { id, name, status, conclusion, run_attempt = attempt };
        var jobs = new List<object> { Job(1, "light"), Job(2, "app (win-x64)"), Job(3, "app (win-arm64)") };
        if (scenario == "missing")
            jobs.RemoveAt(0);
        else if (scenario == "matrix-missing")
            jobs.RemoveAt(2);
        else if (scenario == "matrix-renamed")
            jobs[2] = Job(3, "app (renamed)");
        else if (scenario == "invalid-attempt")
            jobs[2] = Job(3, "app (win-arm64)", attempt: 0);
        else if (scenario is "red" or "running" or "skipped" or "cancelled" or "neutral")
            jobs[2] = Job(3, "app (win-arm64)", scenario == "running" ? "in_progress" : "completed",
                scenario == "red" ? "failure" : scenario == "running" ? null : scenario);
        else if (scenario is "rerun" or "rerun-running")
        {
            jobs[2] = Job(30, "app (win-arm64)", conclusion: scenario == "rerun" ? "failure" : "success");
            jobs.Insert(0, Job(4, "app (win-arm64)", scenario == "rerun" ? "completed" : "in_progress",
                scenario == "rerun" ? "success" : null, attempt: 2));
        }
        else if (scenario is "family-skipped" or "family-absent")
        {
            jobs.RemoveRange(1, 2);
            if (scenario == "family-skipped")
                jobs.Add(Job(3, "app (${{ matrix.runtime }})", conclusion: "skipped"));
        }
        else if (scenario == "plan-failed")
            jobs[2] = Job(3, "app (win-arm64)", conclusion: "skipped");
        jobs.Add(Job(39, "product (ubuntu-latest)"));
        jobs.Add(Job(40, "plan", conclusion: scenario == "plan-failed" ? "failure" : "success"));
        foreach (var name in new[] { "app-installer (win-arm64)", "sign", "publish", "quality-gate" })
            jobs.Add(Job(50 + jobs.Count, name, scenario == "installer-pending" ? "in_progress" : "completed",
                scenario == "installer-pending" ? null : "failure"));
        // GitHub shows a run being re-run as in progress; behind that one is an older green run.
        var older = new[] { "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)", "plan" }.Select((name, i) => Job(60 + i, name)).ToList();
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: scenario == "missing-run" ? MainRuns() : scenario == "rerun-running" ? MainRuns((5, "in_progress", null, 2), (4, "completed", "success", 1))
                : MainRuns((5, "completed",
                    scenario == "installer-red" ? "failure" : "success", scenario == "rerun" ? 2 : 1)),
            mainJobs: JsonSerializer.Serialize(new { total_count = jobs.Count, jobs }), mainHead: "c5".PadRight(40, '0'),
            jobsByRun: new Dictionary<long, string> { [4] = JsonSerializer.Serialize(new { total_count = older.Count, jobs = older }) });
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            // A finished run that owes an unfinished or failed job holds main itself; one being re-run is passed over.
            if (scenario is "running" or "plan-failed")
                Assert.Contains($"named jobs not green: {(scenario == "plan-failed" ? "plan" : "app (win-arm64)")}.", output.ToString(), StringComparison.Ordinal);
            else if (scenario == "rerun-running")
                Assert.Contains("Main: ci.yml run 4 ", output.ToString(), StringComparison.Ordinal);
            else if (scenario is not ("missing-run" or "invalid-attempt"))
                Assert.Contains("app-installer (win-arm64)", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void A_later_jobs_page_can_supply_the_successful_retry_without_losing_earlier_successes()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainJobPages: [
            """
                {"total_count":6,"jobs":[
                {"id":0,"name":"plan","status":"completed","conclusion":"success","run_attempt":1},
                {"id":5,"name":"product (ubuntu-latest)","status":"completed","conclusion":"success","run_attempt":1},
                {"id":1,"name":"light","status":"completed","conclusion":"success","run_attempt":1},
                {"id":2,"name":"app (win-x64)","status":"completed","conclusion":"success","run_attempt":1},
                {"id":3,"name":"app (win-arm64)","status":"completed","conclusion":"failure","run_attempt":1}]}
            """,
            """
                {"total_count":6,"jobs":[
                {"id":4,"name":"app (win-arm64)","status":"completed","conclusion":"success","run_attempt":2}]}
            """,
        ]);
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains(" success merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Contains(github.RestPaths, p => p.Contains("filter=all&per_page=100&page=2", StringComparison.Ordinal));
        }
        finally { File.Delete(config); }
    }

    // A run cancelled after its required jobs passed: only a job main_green doesn't name ended cancelled, so it holds nothing (#10436).
    static readonly string CancelledHoldingNothing = JsonSerializer.Serialize(new { total_count = 6, jobs =
        new[] { "plan", "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)", "attest" }.Select((name, i) => new
            { id = name == "plan" ? PlanJobBase + 8 : i + 1, name, status = "completed", conclusion = name == "attest" ? "cancelled" : "success", run_attempt = 1 }) });

    [Fact]
    public void Main_passes_over_cancelled_runs_and_a_running_one_whose_plan_is_not_done()
    {
        foreach (var running in new[] { "in_progress", "completed" })
        {
            // A running run whose plan finished but whose product jobs aren't created yet is passed over, not malformed.
            var github = new FakeGitHub(GraphQLPullRequest(Head),
                mainRuns: MainRuns((9, "in_progress", null, 1), (8, "completed", "cancelled", 1), (5, "completed", "success", 1)),
                jobsByRun: new Dictionary<long, string> { [9] = $$"""{"total_count":1,"jobs":[{"id":1,"name":"plan","status":"{{running}}","conclusion":{{(running == "completed" ? "\"success\"" : "null")}},"run_attempt":1}]}""",
                    [8] = CancelledHoldingNothing });
            var config = WriteConfig();
            try
            {
                var output = new StringWriter();
                MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);
                Assert.Contains(" success merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
                Assert.Contains("Main: ci.yml run 5 (attempt 1)", output.ToString(), StringComparison.Ordinal);
            }
            finally { File.Delete(config); }
        }
    }

    [Theory]
    [InlineData("queued", "success", "success")]
    [InlineData("queued", "failure", "failure")]
    [InlineData("pending", "failure", "failure")]
    [InlineData("in_progress", "success", "success")]
    [InlineData("completed", "success", "error")]
    public void An_unfinished_run_without_jobs_does_not_replace_completed_evidence(string status, string older, string state)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRuns((6, status, status == "completed" ? "success" : null, 1), (5, "completed", older, 1)),
            jobsByRun: new Dictionary<long, string> { [6] = """{"total_count":0,"jobs":[]}""" }, mainCommits: CommitHistory(6, 5));
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Equal(status != "completed", github.RestPaths.Any(p => p.Contains("/actions/runs/5/jobs?", StringComparison.Ordinal)));
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("success", "success")]
    [InlineData("failure", "failure")]
    public void A_replaced_pending_push_with_no_jobs_preserves_the_newest_finished_main_verdict(string finished, string expected)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRuns((7, "queued", null, 1), (6, "completed", "cancelled", 1), (5, "completed", finished, 1)),
            jobsByRun: new Dictionary<long, string> { [7] = """{"total_count":0,"jobs":[]}""", [6] = """{"total_count":0,"jobs":[]}""" });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains($" {expected} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Contains(github.RestPaths, p => p.Contains("/actions/runs/5/jobs?", StringComparison.Ordinal));
        }
        finally { File.Delete(config); }
    }

    // A cancelled run is never the evidence, whichever way it would judge: only once older evidence reads green is it read, for what it
    // already failed (#10436).
    [Theory]
    [InlineData("success", "success")]
    [InlineData("failure", "failure")]
    public void Cancelled_runs_do_not_replace_the_newest_completed_non_cancelled_verdict(string conclusion, string state)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRuns((6, "completed", "cancelled", 1), (5, "completed", conclusion, 1)),
            jobsByRun: new Dictionary<long, string> { [6] = CancelledHoldingNothing.Replace($"{PlanJobBase + 8}", $"{PlanJobBase + 6}", StringComparison.Ordinal) });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Equal(state == "success", github.RestPaths.Any(p => p.Contains("/actions/runs/6/jobs?", StringComparison.Ordinal)));
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("queued", null)]
    [InlineData("in_progress", null)]
    [InlineData("waiting", null)]
    [InlineData("pending", null)]
    [InlineData("requested", null)]
    [InlineData("completed", "cancelled")]
    public void Main_never_uses_cancelled_product_evidence_nor_a_running_run_whose_named_jobs_are_not_all_finished(string status, string? conclusion)
    {
        // app (win-arm64), a named job, is still running: the run is passed over for the older, finished one.
        var unfinishedJobs = """
            {"total_count":5,"jobs":[
            {"id":1,"name":"plan","status":"completed","conclusion":"success","run_attempt":1},
            {"id":2,"name":"product (ubuntu-latest)","status":"completed","conclusion":"success","run_attempt":1},
            {"id":3,"name":"light","status":"completed","conclusion":"success","run_attempt":1},
            {"id":4,"name":"app (win-x64)","status":"completed","conclusion":"success","run_attempt":1},
            {"id":5,"name":"app (win-arm64)","status":"in_progress","conclusion":null,"run_attempt":1}]}
            """;
        var jobs = conclusion == "cancelled" ? GreenMainJobs : unfinishedJobs;
        var (posted, _) = JudgeMain(MainRuns((6, status, conclusion, 1), (5, "completed", "failure", 1)), new Dictionary<long, string>(),
            jobsByRun: new Dictionary<long, string> { [6] = jobs });
        Assert.Contains("Main is red (CI c500000)", posted, StringComparison.Ordinal);
        var (none, _) = JudgeMain(MainRuns((6, status, conclusion, 1)), new Dictionary<long, string>(),
            jobsByRun: new Dictionary<long, string> { [6] = jobs });
        Assert.Contains("No completed CI product evidence", none, StringComparison.Ordinal);
    }

    const string GreenMainJobs = """
        {"total_count":5,"jobs":[
        {"id":1,"name":"plan","status":"completed","conclusion":"success","run_attempt":1},
        {"id":2,"name":"product (ubuntu-latest)","status":"completed","conclusion":"success","run_attempt":1},
        {"id":3,"name":"light","status":"completed","conclusion":"success","run_attempt":1},
        {"id":4,"name":"app (win-x64)","status":"completed","conclusion":"success","run_attempt":1},
        {"id":5,"name":"app (win-arm64)","status":"completed","conclusion":"success","run_attempt":1}]}
        """;

    // Owner P0, Dec 13 2026: a run still going (a slow job main_green doesn't name, such as an Arm64 installer) is judged once its plan
    // and every named job have finished, not left behind an older finished run until the whole run ends.
    [Theory]
    [InlineData("queued")]
    [InlineData("in_progress")]
    [InlineData("waiting")]
    public void A_running_main_run_whose_named_jobs_all_finished_green_is_judged_over_an_older_red_one(string status)
    {
        var withInstaller = GreenMainJobs.Replace("\"total_count\":5", "\"total_count\":6", StringComparison.Ordinal).Replace("}]}",
            "},\n{\"id\":6,\"name\":\"app-installer (win-arm64)\",\"status\":\"in_progress\",\"conclusion\":null,\"run_attempt\":1}]}", StringComparison.Ordinal);
        var (posted, _) = JudgeMain(MainRuns((6, status, null, 1), (5, "completed", "failure", 1)), new Dictionary<long, string>(),
            jobsByRun: new Dictionary<long, string> { [6] = withInstaller });
        Assert.DoesNotContain("Main is red", posted, StringComparison.Ordinal);
        Assert.DoesNotContain("No completed CI product evidence", posted, StringComparison.Ordinal);
        // Only green counts from a run still going: a required job that failed in it passes it over for the older run, as before, until it ends.
        var red = withInstaller.Replace("\"name\":\"light\",\"status\":\"completed\",\"conclusion\":\"success\"", "\"name\":\"light\",\"status\":\"completed\",\"conclusion\":\"failure\"", StringComparison.Ordinal);
        var (older, _) = JudgeMain(MainRuns((6, status, null, 1), (5, "completed", "failure", 1)), new Dictionary<long, string>(),
            jobsByRun: new Dictionary<long, string> { [6] = red });
        Assert.Contains("Main is red (CI c500000)", older, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    public void A_skipped_classification_does_not_replace_the_last_tested_main_and_a_failed_plan_holds_it(string planConclusion)
    {
        var skipped = JsonSerializer.Serialize(new { total_count = 5, jobs =
            new[] { "light", "app (win-x64)", "app (win-arm64)", "product", "plan" }.Select((name, id) =>
                new { id, name, status = "completed", conclusion = name == "plan" ? planConclusion : "skipped", run_attempt = 1 }),
        });
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRuns((6, "completed", "success", 1), (5, "completed", "failure", 1)),
            jobsByRun: new Dictionary<long, string> { [6] = skipped });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains($"Main is red (CI {(planConclusion == "success" ? "c500000" : "c600000")})", Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData(false, "failure")]
    [InlineData(true, "error")]
    public void History_is_paged_and_an_unreadable_later_page_never_grants_green(bool unreadable, string state)
    {
        var first = JsonSerializer.Serialize(new { total_count = 21, workflow_runs = Enumerable.Range(6, 20)
            .Select(id => new { id, head_sha = $"c{id}".PadRight(40, '0'), status = "in_progress", conclusion = (string?)null, run_attempt = 1 }) });
        var older = MainRuns((5, "completed", "failure", 1));
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: older,
            mainRunPages: unreadable ? [first] : [first, older],
            jobsByRun: Enumerable.Range(6, 20).ToDictionary(id => (long)id, _ => """{"total_count":0,"jobs":[]}"""));
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Contains(github.RestPaths, p => p.Contains("per_page=20&page=2", StringComparison.Ordinal));
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("product", "success", "success")]
    [InlineData("product (${{ matrix.os }})", "failure", "failure")]
    [InlineData(NormalizedProductName, "success", "success")]
    [InlineData(NormalizedProductName, "failure", "failure")]
    public void A_successful_plan_retry_supersedes_its_old_skipped_product_placeholder(string placeholder, string conclusion, string state)
    {
        object Entry(int id, string name, string result, int attempt) =>
            new { id, name, status = "completed", conclusion = result, run_attempt = attempt };
        var jobs = new[] { Entry(0, placeholder, "skipped", 1), Entry(1, "plan", "success", 2),
            Entry(2, "product (ubuntu-latest)", conclusion, 2), Entry(3, "light", "skipped", 2),
            Entry(4, "app (win-x64)", "skipped", 2), Entry(5, "app (win-arm64)", "skipped", 2) };
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRuns((6, "completed", conclusion, 2), (5, "completed", "success", 1)),
            jobsByRun: new Dictionary<long, string> { [6] = JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }) });
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Contains("Main: ci.yml run 6", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("product (ubuntu-latest)")]
    public void Unreadable_plan_or_product_status_cannot_fall_back_to_older_green(string unreadable)
    {
        var jobs = new[] { "plan", "product (ubuntu-latest)" }.Select((name, id) =>
            new { id, name, status = name == unreadable ? null : "completed", conclusion = "success", run_attempt = 1 }).ToArray();
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns((6, "completed", "success", 1), (5, "completed", "success", 1)),
            jobsByRun: new Dictionary<long, string> { [6] = JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }) });
        var config = WriteConfig();
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains(" error merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.DoesNotContain(github.RestPaths, p => p.Contains("/actions/runs/5/jobs?", StringComparison.Ordinal));
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("subset", "success")]
    [InlineData("absent", "error")]
    [InlineData("red", "failure")]
    [InlineData("skipped", "failure")]
    [InlineData("family-skipped", "failure")]
    public void A_selective_main_run_requires_product_but_not_unselected_product_runners(string scenario, string state)
    {
        var config = RealConfigWithoutRecordCutoff();
        var required = MergeRuleConfig.Load(config).MainGreen.Jobs;
        object Entry(string name, string conclusion) =>
            new { id = 1, name, status = "completed", conclusion, run_attempt = 1 };
        var jobs = required.Where(n => !n.StartsWith("pwa-ui (", StringComparison.Ordinal) && n.Split(" (", StringSplitOptions.None)[0] != "product")
            .Select(n => Entry(n, n is "ha-integration" or "spikes" or "spikes-linux" or "pwa-e2e" ? "skipped" : "success"))
            .Concat(scenario == "absent" ? [] : [Entry(scenario == "family-skipped" ? "product" : "product (ubuntu-latest)",
                scenario is "skipped" or "family-skipped" ? "skipped" : scenario == "red" ? "failure" : "success")])
            .Concat(scenario == "red" ? [Entry("product (windows-latest)", "success")] : [])
            .Concat([Entry("plan", "success"), Entry("pwa-ui (${{ matrix.name }})", "skipped"),
                Entry("app-installer (win-arm64)", "failure"), Entry("quality-gate", "failure")]).ToArray();
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns((5, "completed", "success", 1)),
            mainJobs: JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }));
        MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
        Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
    }

    // A finished main run with no product evidence is passed over only when nothing it owes failed or is missing (#4104). These read the
    // repository's real merge-rule.yml and catalog.yml, so the required and post-merge job names are the real ones.
    static Dictionary<string, string?> ProductRun() => new[] { "plan", "product (ubuntu-latest)", "product (windows-latest)", "product-complete", "ha-integration",
        "light-node", "light-dotnet", "light-pwa", "app-pack (win-x64)", "app-pack (win-arm64)", "app (win-x64)", "app (win-arm64)", "app-installer (win-x64)" }.ToDictionary(n => n, _ => (string?)"success");

    // Owner P0, Dec 13 2026, with the real merge-rule.yml: a run still going whose required jobs all passed decides over an older red run
    // even while an installer runs; one whose light-node failed infra-only needs an older run's result, which the running pass never reads,
    // so it is passed over and the older real failure holds.
    [Theory]
    [InlineData("success", "success")]
    [InlineData("infra", "failure")]
    public void A_running_main_run_is_green_only_by_its_own_real_results(string lightNode, string state)
    {
        var runs = new Dictionary<long, Dictionary<string, string?>>
        {
            [7] = With(With(ProductRun(), "light-node", lightNode), "app-installer (win-arm64)", "running"),
            [6] = With(ProductRun(), "light-node", "failure"),
        };
        var (posted, _) = JudgeRealMain(runs, going: 7);
        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("success", "success")]
    [InlineData("infra", "success")]
    [InlineData("failure", "failure")]
    [InlineData("running", "failure")]
    [InlineData("absent", "failure")]
    public void Main_holds_a_failed_or_missing_producer_of_either_architecture_even_when_both_self_tests_pass(string producer, string state)
    {
        foreach (var runtime in new[] { "win-x64", "win-arm64" })
        {
            var (posted, _) = JudgeRealMain(new() { [6] = With(ProductRun(), $"app-pack ({runtime})", producer) });
            Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
        }
    }

    // Design §3.10: with the release-train switch on, a push run may leave out the Arm64 app legs when their x64 siblings ran;
    // a present one still counts, a whole missing family still holds, and with the switch off a missing producer holds.
    [Theory]
    [InlineData("true", "absent", "success")]
    [InlineData("TRUE", "absent", "success")]
    [InlineData("true", "failure", "failure")]
    [InlineData("true", "success", "success")]
    [InlineData("true", "family-absent", "failure")]
    [InlineData("false", "absent", "failure")]
    [InlineData(null, "absent", "failure")]
    public void A_release_train_push_may_leave_out_only_the_Arm64_app_legs(string? train, string arm64, string state)
    {
        var jobs = ProductRun();
        if (arm64 == "family-absent")
            jobs = With(With(jobs, "app-pack (win-x64)", "absent"), "app-pack (win-arm64)", "absent");
        else
            jobs = With(With(jobs, "app-pack (win-arm64)", arm64), "app (win-arm64)", arm64);

        var (posted, _) = JudgeRealMain(new() { [6] = jobs }, train: train);

        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("green", "success")]
    [InlineData("failed", "failure")]
    [InlineData("unknown", "error")]
    [InlineData("macos", "error")]
    [InlineData("renamed", "error")]
    [InlineData("missing", "error")]
    [InlineData("arm-renamed", "error")]
    [InlineData("windows-four", "success")]
    [InlineData("windows-six", "success")]
    [InlineData("windows-seventh", "error")]
    [InlineData("ubuntu-six", "error")]
    public void Expanded_product_shards_keep_strict_family_names_and_the_exact_Arm64_waiver(string scenario, string state)
    {
        var jobs = ProductRun();
        jobs.Remove("product (ubuntu-latest)");
        jobs.Remove("product (windows-latest)");
        foreach (var os in new[] { "ubuntu-latest", "windows-latest" })
        {
            // Windows x64 legs were N/4 before Dec 12 and N/6 from #7095: main runs from before each change are still judged.
            var of = os != "windows-latest" ? 4 : scenario switch { "windows-four" => 4, "windows-six" => 6, _ => 9 };
            foreach (var shard in Enumerable.Range(1, of))
                jobs[$"product ({os}, {shard}/{of})"] = "success";
        }
        jobs["product (windows-11-arm)"] = "failure";
        if (scenario == "failed") jobs["product (windows-latest, 3/9)"] = "failure";
        if (scenario == "windows-seventh") jobs["product (windows-latest, 10/9)"] = "success";
        if (scenario == "ubuntu-six") jobs["product (ubuntu-latest, 5/6)"] = "success";
        if (scenario == "unknown") jobs["product (unknown, 1/4)"] = "success";
        if (scenario == "macos") jobs["product (macos-latest, 1/4)"] = "success";
        if (scenario == "arm-renamed")
        {
            jobs.Remove("product (windows-11-arm)");
            jobs["product (windows-11-arm, 1/4)"] = "failure";
        }
        if (scenario is "renamed" or "missing")
            foreach (var name in jobs.Keys.Where(n => n.StartsWith("product (", StringComparison.Ordinal)).ToArray())
            {
                if (scenario == "renamed") jobs[name.Replace("product (", "renamed (", StringComparison.Ordinal)] = jobs[name];
                jobs.Remove(name);
            }

        Assert.Contains($" {state} merge-rule ", JudgeRealMain(new() { [6] = jobs, [5] = ProductRun() }).Posted, StringComparison.Ordinal);
    }

    const string NoApp = "app (${{ matrix.runtime }})";
    const string HeldProductName = "${{ matrix.os == 'windows-11-arm' && 'product (windows-11-arm)' || format('product ({0}, {1}/4)', matrix.os, matrix.shard) }}";
    const string NormalizedProductName = "product (${{ (((matrix.os == 'windows-11-arm') && 'windows-11-arm') || format('{0}, {1}/4', matrix.os, matrix.shard)) }})";

    // A docs or ordinary-test change's main push: the plan leaves product, ha-integration and the app out.
    static Dictionary<string, string?> NoProductRun() => new()
    {
        ["plan"] = "success", ["product"] = "skipped", ["product-complete"] = "success", ["ha-integration"] = "skipped", ["light-node"] = "success", ["light-dotnet"] = "success", ["light-pwa"] = "success", [NoApp] = "skipped",
        ["app-pack (${{ matrix.runtime }})"] = "skipped",
    };

    [Theory]
    [InlineData("skipped", "success", "success")]
    [InlineData("skipped", "failure", "failure")]
    [InlineData("skipped", "absent", "failure")]
    [InlineData("failure", "success", "error")]
    [InlineData("success", "success", "error")]
    [InlineData("running", "success", "failure")]
    [InlineData("renamed", "success", "error")]
    [InlineData("plan-failed", "success", "failure")]
    [InlineData("aggregate-failed", "success", "failure")]
    public void The_held_conditional_product_placeholder_is_only_a_skipped_family_not_new_product_evidence(string scenario, string older, string state)
    {
        // Name/conclusion projection of run 46748826154's held skipped job 143006441228.
        var newest = NoProductRun();
        newest.Remove("product");
        newest[scenario == "renamed" ? HeldProductName.Replace("product (", "renamed (", StringComparison.Ordinal) : HeldProductName] =
            scenario is "failure" or "success" or "running" ? scenario : "skipped";
        if (scenario == "plan-failed") newest["plan"] = "failure";
        if (scenario == "aggregate-failed") newest["product-complete"] = "failure";
        var runs = new Dictionary<long, Dictionary<string, string?>> { [6] = newest };
        if (older != "absent") runs[5] = With(ProductRun(), "light-node", older);

        var (posted, output) = JudgeRealMain(runs);
        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
        if (state == "success") Assert.Contains("Main: ci.yml run 5 ", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HeldProductName)]
    [InlineData(CiPlan.ProductShardName)]
    [InlineData(NormalizedProductName)]
    [InlineData("product (${{ matrix.os }})")]
    public void A_pending_product_placeholder_waits_for_its_plan_without_replacing_older_evidence(string name)
    {
        var newest = NoProductRun();
        newest.Remove("product");
        newest["plan"] = "running";
        newest[name] = "running";
        var (posted, output) = JudgeRealMain(new() { [6] = newest, [5] = ProductRun() }, going: 6);
        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("Main: ci.yml run 5 ", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CiPlan.ProductShardName)]
    [InlineData(NormalizedProductName)]
    public void A_skipped_unexpanded_product_with_a_successful_aggregate_preserves_older_product_evidence(string name)
    {
        var newest = NoProductRun();
        newest.Remove("product");
        newest[name] = "skipped";

        var (posted, output) = JudgeRealMain(new() { [6] = newest, [5] = ProductRun() });

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("Main: ci.yml run 5 ", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    public void A_completed_normalized_product_expression_is_not_expanded_product_evidence(string conclusion)
    {
        var newest = NoProductRun();
        newest.Remove("product");
        newest[NormalizedProductName] = conclusion;

        Assert.Contains(" error merge-rule Couldn't read main's CI: CI job list has an unknown product leg",
            JudgeRealMain(new() { [6] = newest, [5] = ProductRun() }).Posted, StringComparison.Ordinal);
    }

    static Dictionary<string, string?> With(Dictionary<string, string?> jobs, string name, string? conclusion)
    {
        // An expanded app matrix replaces the skipped placeholder.
        if (name.StartsWith("app (win", StringComparison.Ordinal) && jobs.Remove(NoApp)) jobs["app (win-x64)"] = "success";
        if (conclusion == "absent") jobs.Remove(name);
        else jobs[name] = conclusion;
        return jobs;
    }

    // Conclusion "running" is an unfinished job; "infra" a setup step that failed with a 503. Run `going` is itself still in progress.
    // Every run's plan records that it relied on none, unless `records` says otherwise ("" for no record).
    static (string Posted, string Output) JudgeRealMain(Dictionary<long, Dictionary<string, string?>> runs, long going = 0,
        Dictionary<long, string>? records = null, Dictionary<long, string>? raw = null, string[]? pages = null, string? notes = null, string? train = null)
    {
        var jobs = runs.ToDictionary(run => run.Key, run => JsonSerializer.Serialize(new
        {
            total_count = run.Value.Count,
            jobs = run.Value.Select((job, i) => new
            {
                id = job.Key == "plan" ? PlanJobBase + run.Key : run.Key * 100 + i, name = job.Key,
                status = job.Value == "running" ? "in_progress" : "completed",
                conclusion = job.Value == "running" ? null : job.Value == "infra" ? "failure" : job.Value, run_attempt = 1, runner_id = 1,
                steps = job.Value == "infra" ? new[] { new { name = "Set up job", status = "completed", conclusion = "failure" } } : [],
            }),
        }));
        foreach (var (id, json) in raw ?? []) jobs[id] = json;
        var ids = runs.Keys.Concat(raw?.Keys ?? Enumerable.Empty<long>()).Concat(pages is null ? [] : [6L]).Distinct().OrderDescending().ToArray();
        var github = new FakeGitHub(GraphQLPullRequest(Head), jobsByRun: jobs, mainJobPages: pages,
            // Job-level cancellation guards need a non-cancelled overall run; whole-run cancellation is tested separately.
            mainRuns: MainRuns([.. ids.Select(id => (id, id == going ? "in_progress" : "completed", id == going ? null
                : runs.GetValueOrDefault(id)?.Values is not { } ended ? "success"
                : ended.Any(c => c is "failure" or "infra" or "cancelled") ? "failure" : "success", 1))]),
            planRecords: ids.Union(records?.Keys ?? Enumerable.Empty<long>()).Where(id => records?.GetValueOrDefault(id) != "")
                .ToDictionary(id => id, id => records?.GetValueOrDefault(id) ?? RelyNone),
            annotations: notes ?? """[{"annotation_level":"failure","message":"Response status code does not indicate success: 503."}]""");
        var output = new StringWriter();
        var config = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml");
        MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain, () => MainNow, name => name == "AB_CI_RELEASE_TRAIN" ? train : null);
        return (Assert.Single(github.Posted), output.ToString());
    }

    [Theory]
    [InlineData("light-node", "success", "success", "")]
    [InlineData("light-node", "skipped", "success", "")]
    [InlineData("app (win-arm64)", "failure", "success", "")]
    [InlineData("app-installer (win-x64)", "failure", "success", "")]
    [InlineData("plan", "failure", "failure", "(CI c600000): named job plan ")]
    [InlineData("plan", "cancelled", "failure", "named job plan ")]
    [InlineData("plan", "skipped", "failure", "named job plan ")]
    [InlineData("plan", "running", "failure", "named job plan ")]
    [InlineData("light-node", "failure", "failure", "(CI c600000): named job light-node ")]
    [InlineData("light-node", "cancelled", "failure", "named job light-node ")]
    [InlineData("light-node", "neutral", "failure", "named job light-node ")]
    [InlineData("light-node", null, "failure", "named job light-node ")]
    [InlineData("light-node", "running", "failure", "named job light-node ")]
    [InlineData("light-node", "absent", "failure", "named job light-node ")]
    [InlineData("ha-integration", "failure", "failure", "named job ha-integration ")]
    [InlineData("ha-integration", "absent", "failure", "named job ha-integration ")]
    [InlineData("app (win-x64)", "failure", "failure", "named job app (win-x64) ")]
    [InlineData(NoApp, "absent", "failure", "named job app (win-x64) ")]
    [InlineData("plan", null, "error", "no conclusion")]
    [InlineData("plan", "absent", "error", "has no plan")]
    [InlineData("product", "absent", "error", "no product family")]
    public void A_finished_main_run_without_product_evidence_is_passed_over_only_when_nothing_it_owes_failed_or_is_missing(
        string job, string? conclusion, string state, string says)
    {
        var newest = With(NoProductRun(), job, conclusion);
        if (job == "plan" && conclusion is "failure" or "cancelled" or "skipped") With(newest, "light-node", "skipped");

        var (posted, output) = JudgeRealMain(new() { [6] = newest, [5] = ProductRun() });

        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains(says, posted, StringComparison.OrdinalIgnoreCase);
        // Passed over, never green in its own right: the older product evidence is what's judged.
        if (state == "success") Assert.Contains("Main: ci.yml run 5 ", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_skipped_product_with_no_older_product_evidence_is_not_green()
        => Assert.Contains("failure merge-rule No completed CI product evidence", JudgeRealMain(new() { [6] = NoProductRun() }).Posted, StringComparison.Ordinal);

    [Fact]
    public void A_normal_main_run_with_every_required_job_green_is_green()
    {
        var (posted, output) = JudgeRealMain(new() { [6] = ProductRun() });

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains("Main: ci.yml run 6 (attempt 1) on c600000; named jobs passed.", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"total_count":0,"jobs":[]}""")]
    [InlineData("""{"total_count":0,"jobs":null}""")]
    [InlineData("""{"total_count":0}""")]
    [InlineData(null)]
    public void An_empty_null_absent_or_cut_short_job_list_on_a_finished_main_run_of_unknown_age_is_never_green(string? list)
    {
        string[]? pages = list is null ? ["""{"total_count":9,"jobs":[{"id":1,"name":"plan"}]}""", """{"total_count":9,"jobs":[]}"""] : null;

        var (posted, output) = JudgeRealMain(new() { [5] = ProductRun() }, raw: list is null ? null : new() { [6] = list }, pages: pages);

        Assert.Contains(" error merge-rule ", posted, StringComparison.Ordinal);
        Assert.DoesNotContain("unexpected commit history read", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("passed", "success")]
    [InlineData("skipped", "failure")]
    [InlineData("still-running", "failure")]
    [InlineData("relied-on-it", "failure")]
    [InlineData("covers-failed-plan", "success")]
    [InlineData("passed-after-infra", "success")]
    [InlineData("past-a-failed-plan-with-no-record", "success")]
    [InlineData("on-a-product-run", "failure")]
    public void Only_a_later_finished_runs_own_success_clears_what_a_run_without_product_evidence_holds(string later, string state)
    {
        var runs = new Dictionary<long, Dictionary<string, string?>>
        {
            [7] = NoProductRun(), [6] = With(NoProductRun(), "light-node", "failure"), [5] = ProductRun(),
        };
        if (later == "skipped") With(runs[7], "light-node", "skipped");
        // A newer success lifts only what a run without product evidence holds, never a product run's failure.
        if (later == "on-a-product-run") runs[6] = With(ProductRun(), "light-node", "failure");
        if (later == "covers-failed-plan") runs[6] = With(With(NoProductRun(), "plan", "failure"), "light-node", "skipped");
        if (later == "passed-after-infra")
        {
            // Run 6 proved nothing about light, so its judgement looks further back: run 7's success settles that too.
            (runs[6], runs[5], runs[4]) = (With(NoProductRun(), "light-node", "infra"), With(NoProductRun(), "light-node", "failure"), ProductRun());
        }

        // A newer success covers run 7's failed plan; that run, which recorded nothing, then clears nothing and stops nothing.
        if (later == "past-a-failed-plan-with-no-record")
            (runs[8], runs[7]) = (NoProductRun(), With(With(NoProductRun(), "plan", "failure"), "light-node", "skipped"));

        var (posted, _) = JudgeRealMain(runs, going: later == "still-running" ? 7 : 0,
            records: later == "relied-on-it" ? new() { [7] = Relies(6) }
                : later == "past-a-failed-plan-with-no-record" ? new() { [7] = "" } : null);

        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
    }

    // When a plan job ran, and where: its start, end and runner.
    static readonly (string? Start, string? End, long? Runner) FirstPlan = ("2026-11-30T02:53:52Z", "2026-11-30T02:54:20Z", 1000152880),
        SecondPlan = ("2026-11-30T03:27:21Z", "2026-11-30T03:27:50Z", 1000152999);

    // A run's job list across its attempts, one plan execution per attempt. As GitHub lists a failed-jobs-only re-run: the plan it didn't run
    // again is a copy with a new id and attempt and the same execution. Attempt n's plan job is n * PlanJobBase + the run, so only a record
    // keyed by the run (attempt 1) or by PlanJobBase + the run (attempt 2) is ever annotated.
    static string Attempts(long run, Dictionary<string, string?> jobs, params (string? Start, string? End, long? Runner)[] plans) =>
        JsonSerializer.Serialize(new
        {
            total_count = jobs.Count * plans.Length,
            jobs = plans.SelectMany((plan, at) => jobs.Select((job, i) => new
            {
                id = job.Key == "plan" ? PlanJobBase * (at + 1) + run : run * 1000 + at * 100 + i, name = job.Key, status = "completed",
                conclusion = job.Value, run_attempt = at + 1, started_at = plan.Start, completed_at = plan.End, runner_id = plan.Runner, steps = Array.Empty<object>(),
            })),
        });

    // #4780: runs 45463848636 (two attempts) and 46343663334 (four, a product runner red in each) re-ran failed jobs only. Only the plan job of
    // attempt 1 carries the plan-base note; reading the latest attempt's copy found no record and blocked every pull request.
    [Theory]
    [InlineData(2, "success", "success", "named jobs passed")]
    [InlineData(4, "failure", "failure", "named jobs not green: product.")]
    public void A_failed_jobs_only_rerun_is_judged_with_the_record_of_the_attempt_that_ran_plan(int attempts, string product, string state, string says)
    {
        var rerun = Attempts(6, With(ProductRun(), "product (windows-latest)", product), [.. Enumerable.Repeat(FirstPlan, attempts)]);

        var (posted, output) = JudgeRealMain(new() { [5] = ProductRun() }, raw: new() { [6] = rerun });

        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains(says, output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_rerun_newer_run_without_product_evidence_still_ends_an_older_ones_hold()
    {
        var (posted, _) = JudgeRealMain(new() { [6] = With(NoProductRun(), "light-node", "failure"), [5] = ProductRun() },
            raw: new() { [7] = Attempts(7, NoProductRun(), FirstPlan, FirstPlan) });

        Assert.Contains(" success merge-rule ", posted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no-record-on-the-attempt-that-ran", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("record-not-in-the-shape", "error", "unreadable plan-base record")]
    [InlineData("notes-unreadable", "error", "Couldn't read main's CI")]
    [InlineData("only-the-copy-listed", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("other-start", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("other-end", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("other-runner", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("no-start", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("empty-start", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("no-end", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("empty-end", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("no-runner", "failure", "HOLD, no plan-base record on run 6;")]
    [InlineData("runner-never-assigned", "failure", "HOLD, no plan-base record on run 6;")]
    // Plan ran again and lost its note: an earlier attempt's note, on a job whose execution can't be told, is not borrowed.
    [InlineData("earlier-untraceable", "failure", "HOLD, no plan-base record on run 6;")]
    public void A_rerun_whose_plan_record_cannot_be_traced_and_read_is_never_green(string broken, string state, string says)
    {
        (string? Start, string? End, long? Runner) ran = broken switch
        {
            "no-start" or "earlier-untraceable" => (null, FirstPlan.End, FirstPlan.Runner),
            "empty-start" => ("", FirstPlan.End, FirstPlan.Runner),
            "no-end" => (FirstPlan.Start, null, FirstPlan.Runner),
            "empty-end" => (FirstPlan.Start, "", FirstPlan.Runner),
            "no-runner" => (FirstPlan.Start, FirstPlan.End, null),
            "runner-never-assigned" => (FirstPlan.Start, FirstPlan.End, 0),
            _ => FirstPlan,
        };
        (string? Start, string? End, long? Runner) latest = broken switch
        {
            "other-start" => (SecondPlan.Start, ran.End, ran.Runner),
            "other-end" => (ran.Start, SecondPlan.End, ran.Runner),
            "other-runner" => (ran.Start, ran.End, SecondPlan.Runner),
            "earlier-untraceable" => SecondPlan,
            _ => ran,
        };
        var list = Attempts(6, ProductRun(), ran, latest);
        if (broken == "only-the-copy-listed") list = list.Replace($"\"id\":{PlanJobBase + 6},\"name\":\"plan\"", "\"id\":1,\"name\":\"earlier\"", StringComparison.Ordinal);

        var (posted, _) = JudgeRealMain(new() { [5] = ProductRun() }, raw: new() { [6] = list },
            records: broken == "record-not-in-the-shape" ? new() { [6] = "base=x" } : broken is "no-record-on-the-attempt-that-ran" or "notes-unreadable" ? new() { [6] = "" } : null,
            notes: broken == "notes-unreadable" ? "gh cut this short" : null);

        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
        Assert.Contains(says, posted, StringComparison.Ordinal);
    }

    // The record that counts is the executing attempt's, whatever it says: a copy still relies on what plan relied on, a plan that ran again
    // is read for itself, and a relied-on parent that was re-run is read the same way.
    [Theory]
    [InlineData("copy-of-a-plan-that-relied-on-a-failed-run", "failure")]
    [InlineData("copy-of-a-plan-that-ran-again", "success")]
    [InlineData("rerun-relied-on-parent", "success")]
    public void A_reruns_reliance_is_what_the_attempt_that_ran_plan_recorded(string shape, string state)
    {
        var parent = shape == "rerun-relied-on-parent";
        var runs = new Dictionary<long, Dictionary<string, string?>> { [5] = ProductRun(), [4] = With(ProductRun(), "light-node", "failure") };
        if (parent) runs[7] = ProductRun();
        var records = new Dictionary<long, string>();
        if (shape == "copy-of-a-plan-that-relied-on-a-failed-run") records[6] = Relies(4);
        if (shape == "copy-of-a-plan-that-ran-again") (records[6], records[PlanJobBase + 6]) = (Relies(4), RelyNone);
        if (parent) records[7] = Relies(6);
        var plans = shape == "copy-of-a-plan-that-ran-again" ? new[] { FirstPlan, SecondPlan, SecondPlan } : [FirstPlan, FirstPlan];

        var (posted, _) = JudgeRealMain(runs, raw: new() { [6] = Attempts(6, ProductRun(), plans) }, records: records);

        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
    }

    // A newer passed-over run that should have a plan-base record and has none can't say it relied on nothing (#4615): it clears nothing an older
    // run holds or still owes, and the hold names the run to rerun.
    [Theory]
    [InlineData("failure")]
    [InlineData("infra")]
    public void A_passed_over_run_that_lost_its_record_clears_nothing_and_holds_main_naming_it(string older)
    {
        var runs = new Dictionary<long, Dictionary<string, string?>> { [7] = NoProductRun(), [6] = With(NoProductRun(), "light-node", older), [5] = ProductRun() };

        var (posted, _) = JudgeRealMain(runs, records: new() { [7] = "" });

        Assert.Contains(" failure merge-rule Main is red (CI c600000): HOLD, no plan-base record on run 7; rerun its plan job", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_without_product_evidence_whose_job_proved_nothing_is_held_by_that_jobs_older_failure()
    {
        var (posted, _) = JudgeRealMain(new()
        {
            [6] = With(NoProductRun(), "light-node", "infra"), [5] = With(NoProductRun(), "light-node", "failure"), [4] = ProductRun(),
        });

        Assert.Contains("named job light-node (run 5) ", posted, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_required_name_matches_the_workflows_static_matrix_or_dynamic_family()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var config = MergeRuleConfig.Load(Path.Combine(root, "quality", "merge-rule.yml"));
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", config.MainGreen.Workflow))));
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        foreach (var group in config.MainGreen.Jobs.GroupBy(n => n.Split(" (", StringSplitOptions.None)[0]))
        {
            var job = (YamlMappingNode)jobs.Children[new YamlScalarNode(group.Key)];
            var expanded = new List<string>();
            if (!job.Children.TryGetValue(new YamlScalarNode("strategy"), out var strategy))
            {
                if (job.Children.TryGetValue(new YamlScalarNode("name"), out var display))
                    Assert.Contains($"'{group.Key}'", ((YamlScalarNode)display).Value!, StringComparison.Ordinal);
                expanded.Add(group.Key);
            }
            else
            {
                var matrix = (YamlMappingNode)((YamlMappingNode)strategy).Children[new YamlScalarNode("matrix")];
                if (matrix.Children.ContainsKey(new YamlScalarNode("include")))
                    // Every leg, post-merge ones too: main runs both tiers (#3209).
                    expanded.AddRange(CiPlan.Legs(group.Key, job)!.Value.All);
                else
                {
                    // Product's static shard/exclude axes are checked by CiPlan; only its OS axis is plan-selected.
                    IEnumerable<YamlNode> selected = group.Key == "product" ? [matrix["os"]] : matrix.Children.Values;
                    Assert.All(selected, value =>
                        Assert.Contains("needs.plan.outputs.", Assert.IsType<YamlScalarNode>(value).Value!, StringComparison.Ordinal));
                    expanded.Add(group.Key);
                }
            }
            Assert.Equal(expanded.Order(StringComparer.Ordinal), group.Order(StringComparer.Ordinal));
        }
    }

    // A fixed clock for the tests (the waiver itself no longer expires, owner decision #2454).
    static readonly DateTimeOffset WaiverExpiry = new(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);

    const string WaiverYaml = """
        arm64_waiver:
          jobs: [app (win-arm64), app-installer (win-arm64), product (windows-11-arm)]
        """;

    [Theory]
    [InlineData("app (win-arm64)", true)]
    [InlineData("app-installer (win-arm64)", true)]
    [InlineData("product (windows-11-arm)", true)]
    [InlineData("light", false)]
    [InlineData("app (win-x64)", false)]
    public void The_repository_arm64_waiver_is_permanent_and_has_an_exact_job_scope(string job, bool allowed)
    {
        // Owner, Nov 22 (#2454): Arm64 jobs run and report but never gate; no switch, no expiry.
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        var waiver = Assert.IsType<Arm64WaiverConfig>(config.Arm64Waiver);

        Assert.Equal(allowed, waiver.Allows(job, "failure"));
    }

    [Fact]
    public void The_three_job_waiver_config_loads_and_allows_only_its_exact_failures()
    {
        var path = WriteConfig(arm64Waiver: true);
        try
        {
            var yaml = File.ReadAllText(path);
            MergeRuleConfig? config = null;
            var error = Record.Exception(() => config = MergeRuleConfig.Parse(yaml));
            Assert.Null(error);
            Assert.NotNull(config);
            Assert.Equal(["app (win-arm64)", "app-installer (win-arm64)", "product (windows-11-arm)"], config.Arm64Waiver!.Jobs);
            Assert.True(config.Arm64Waiver.Allows("app (win-arm64)", "failure"));
            Assert.True(config.Arm64Waiver.Allows("app-installer (win-arm64)", "failure"));
            Assert.True(config.Arm64Waiver.Allows("product (windows-11-arm)", "failure"));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("app-installer (win-arm64)", "app-installer (win-x64)")]
    public void An_incomplete_or_broadened_waiver_config_is_rejected(string before, string after)
    {
        var yaml = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        Assert.Throws<FormatException>(() => MergeRuleConfig.Parse(yaml.Replace(before, after, StringComparison.Ordinal)));
    }

    // The waiver is permanent (#2454): the block takes only its jobs, so a leftover until: or switch: fails the load.
    [Theory]
    [InlineData("until: 2026-11-27T08:00:00Z")]
    [InlineData("switch: ARM64_WAIVER")]
    public void A_leftover_until_or_switch_in_the_arm64_waiver_block_fails_the_config_load(string leftover)
    {
        var yaml = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        Assert.Contains("\n  jobs:", yaml.ReplaceLineEndings("\n"), StringComparison.Ordinal);

        Assert.ThrowsAny<Exception>(() => MergeRuleConfig.Parse(yaml.ReplaceLineEndings("\n").Replace("\n  jobs:", "\n  " + leftover + "\n  jobs:", StringComparison.Ordinal)));
    }

    static string WaiverPullRequest(string name = "app (win-arm64)", string result = "FAILURE",
        string workflow = "CI", string gate = "SUCCESS", string receipt = "CLEAN claude-opus-5.5 500",
        string runResult = "FAILURE", string slug = "github-actions", params object[] extraJobs) =>
        GraphQLPullRequest(Head, extraSuites: [Suite(slug, Workflow(500, workflow), "COMPLETED", runResult,
            [Job(5000, name, "COMPLETED", result), Job(5001, "quality-gate", "COMPLETED", gate), .. extraJobs])],
            extraStatuses: [new { context = "independent-review", state = "SUCCESS", description = receipt,
                createdAt = "2026-11-03T20:01:00Z", creator = new { login = "danswett" } }]);

    [Theory]
    [InlineData(null, -1)]
    [InlineData("on", -1)]
    [InlineData("on", 1)]
    [InlineData("off", 3650)]
    [InlineData("ON", 400)]
    public void The_arm64_waiver_ignores_the_clock_and_any_switch_value(string? value, int days)
    {
        // Owner, Nov 22 (#2454): permanent. A failed Arm64 job never blocks, whatever ARM64_WAIVER says or the date.
        var config = WriteConfig(arm64Waiver: true);
        var github = new FakeGitHub(WaiverPullRequest());
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain,
                () => new DateTimeOffset(2026, 11, 27, 8, 0, 0, TimeSpan.Zero).AddDays(days), name => name == "ARM64_WAIVER" ? value : null);
            Assert.Contains(" success merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("app (win-arm64)", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "success")]
    [InlineData("app-installer (win-arm64)", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "success")]
    [InlineData("product (windows-11-arm)", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "success")]
    [InlineData("app (win-x64)", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("relay-image-sarif", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("pwa-e2e", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("app-installer (win-x64)", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("product (ubuntu-latest)", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("lint", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64 )", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("APP (win-arm64)", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "CANCELLED", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "TIMED_OUT", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "SKIPPED", "CI", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "FAILURE", "Other", "SUCCESS", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "FAILURE", "CI", "SKIPPED", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "FAILURE", "CI", "FAILURE", "500", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "FAILURE", "CI", "SUCCESS", "CLEAN", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "FAILURE", "CI", "SUCCESS", "15000", "FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "FAILURE", "CI", "SUCCESS", "500", "CANCELLED", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "FAILURE", "CI", "SUCCESS", "500", "TIMED_OUT", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "FAILURE", "CI", "SUCCESS", "500", "STARTUP_FAILURE", "github-actions", "failure")]
    [InlineData("app (win-arm64)", "FAILURE", "CI", "SUCCESS", "500", "FAILURE", "another-app", "failure")]
    public void Only_exact_arm64_CI_failures_with_a_green_gate_and_a_receipt_naming_the_run_are_waived(
        string name, string result, string workflow, string gate, string receipt, string runResult, string slug, string state)
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        using var doc = JsonDocument.Parse(WaiverPullRequest(name, result, workflow, gate, receipt, runResult, slug));
        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), config, arm64Waiver: true) with { Whole = 1 };
        Assert.Equal(state, MergeRule.Evaluate(config, MainGreen, facts)!.State);
    }

    [Fact]
    public void Both_authorized_arm64_failures_are_waived_on_one_pull_request_run()
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        using var doc = JsonDocument.Parse(WaiverPullRequest(extraJobs: [Job(5002, "app-installer (win-arm64)", "COMPLETED", "FAILURE")]));
        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), config, arm64Waiver: true) with { Whole = 1 };
        Assert.Equal("success", MergeRule.Evaluate(config, MainGreen, facts)!.State);
    }

    [Fact]
    public void The_latest_authorized_first_receipt_must_name_this_run_not_a_previous_run_or_the_second_receipt()
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        using var doc = JsonDocument.Parse(WaiverPullRequest());
        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), config, arm64Waiver: true) with { Whole = 1 };
        var named = First() with { Description = "CLEAN claude-opus-5.5 500" };
        StatusFact[][] invalid = [[], [named with { Creator = "github-actions" }], [named with { State = "failure" }],
            [First(), Second() with { Description = "CLEAN gpt-6.1-sol 500" }],
            [named, First() with { CreatedAt = named.CreatedAt.AddMinutes(1) }]];
        Assert.All(invalid, statuses => Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen, facts with { Statuses = statuses })!.State));
        Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen,
            facts with { Checks = facts.Checks.Select(c => c.WaivedRunId is null ? c : c with { WaivedRunId = 501 }).ToArray() })!.State);
    }

    [Fact]
    public void Missing_waiver_config_or_adding_x64_to_the_job_list_never_waives_a_failure()
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        config.Arm64Waiver!.Jobs.Add("app (win-x64)");
        using var x64 = JsonDocument.Parse(WaiverPullRequest(name: "app (win-x64)"));
        var facts = MergeRuleCommand.ParseFacts(x64.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), config, arm64Waiver: true) with { Whole = 1 };
        Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen, facts)!.State);
        config.Arm64Waiver = null;
        using var arm = JsonDocument.Parse(WaiverPullRequest());
        facts = MergeRuleCommand.ParseFacts(arm.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), config, arm64Waiver: true) with { Whole = 1 };
        Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen, facts)!.State);
    }

    [Theory]
    [InlineData("app (win-x64)")]
    [InlineData("")]
    public void A_waived_arm64_job_never_hides_another_failed_or_unnamed_job(string name)
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        using var doc = JsonDocument.Parse(WaiverPullRequest(extraJobs: [Job(5002, name, "COMPLETED", "FAILURE")]));
        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), config, arm64Waiver: true) with { Whole = 1 };
        Assert.Equal("failure", MergeRule.Evaluate(config, MainGreen, facts)!.State);
        Assert.Contains(facts.Checks, c => c.Name == "CI" && c.State == "failure");
    }

    const string TierCatalog = """
        suites:
          - id: arm
            where: ci.yml app, product
            tier: post-merge
            tier_jobs: [app (win-arm64), product (windows-11-arm), product]
          - id: typo
            where: ci.yml light
            tier: postmerge
            tier_jobs: [light]
        """;

    // Owner P0, Dec 13 2026: in a run still going, a post-merge job still running (app (win-arm64) here) holds nothing; a running bare
    // family instance the catalog doesn't name exactly (product (ubuntu-latest)) still does, and the run is passed over.
    [Theory]
    [InlineData("app (win-arm64)", "success")]
    [InlineData("product (ubuntu-latest)", "failure")]
    public void A_running_main_run_is_judged_once_its_blocking_jobs_finished_and_post_merge_ones_need_not(string running, string state)
    {
        var jobs = new[] { "plan", "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)" }
            .Select((name, id) => new { id, name, status = name == running ? "in_progress" : "completed",
                conclusion = name == running ? null : "success", run_attempt = 1 }).ToArray();
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRuns((6, "in_progress", null, 1), (5, "completed", "failure", 1)),
            jobsByRun: new Dictionary<long, string> { [6] = JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }) });
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"tier-{Guid.NewGuid():N}")).FullName;
        var config = Path.Combine(folder, "merge-rule.yml");
        File.Move(WriteConfig(), config);
        File.WriteAllText(Path.Combine(folder, "catalog.yml"), TierCatalog);
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("app (win-arm64)", "failure", true, "success")]
    [InlineData("product (windows-11-arm)", "failure", true, "success")]
    [InlineData("product (windows-11-arm)", null, true, "success")]
    [InlineData("light", "failure", true, "failure")]
    [InlineData("app (win-x64)", "failure", true, "failure")]
    [InlineData("product (ubuntu-latest)", "failure", true, "failure")]
    [InlineData("app (win-arm64)", "failure", false, "failure")]
    public void Main_green_ignores_but_shows_post_merge_jobs_and_an_unknown_tier_or_no_catalog_still_holds(
        string failed, string? conclusion, bool catalog, string state)
    {
        var jobs = new[] { "plan", "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)", failed }.Distinct()
            .Select((name, id) => new { id, name, status = name == failed && conclusion is null ? "in_progress" : "completed",
                conclusion = name == failed ? conclusion : "success", run_attempt = 1 }).ToArray();
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainJobs: JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }));
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"tier-{Guid.NewGuid():N}")).FullName;
        var config = Path.Combine(folder, "merge-rule.yml");
        File.Move(WriteConfig(), config);
        if (catalog) File.WriteAllText(Path.Combine(folder, "catalog.yml"), TierCatalog);
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            // A bare family name in tier_jobs never excuses a failed blocking instance of it.
            Assert.Contains($"Main job [{(catalog && failed.Contains("arm", StringComparison.Ordinal) ? "post-merge" : "required")}]: {failed}: ",
                output.ToString(), StringComparison.Ordinal);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("app (win-arm64)", "app (renamed)", "failure", "failure")]
    [InlineData("app (win-arm64)", "app (renamed)", "success", "failure")]
    [InlineData("pwa-ui (webkit 1/3)", "pwa-ui (webkit renamed)", "failure", "failure")]
    [InlineData("pwa-ui (webkit 1/3)", "pwa-ui (webkit renamed)", "success", "failure")]
    [InlineData("app (win-arm64)", null, "failure", "error")]
    [InlineData("app (win-arm64)", "", "failure", "error")]
    [InlineData("app (win-arm64)", " ", "failure", "error")]
    [InlineData("app (win-arm64)", "missing-property", "failure", "error")]
    [InlineData("app (win-arm64)", "absent", "success", "success")]
    public void Main_tiering_rejects_renamed_or_unnamed_jobs_but_allows_absent_post_merge_jobs(
        string target, string? replacement, string conclusion, string state)
    {
        var folder = Fixture.ScratchFolder();
        var config = Path.Combine(folder, "merge-rule.yml");
        File.Move(WriteConfig(), config);
        File.WriteAllText(config, File.ReadAllText(config).Replace("jobs: [light,",
            "jobs: [pwa-ui (chromium 1/3), pwa-ui (webkit 1/3), light,", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(folder, "catalog.yml"), TierCatalog + """

              - id: ui
                where: ci.yml pwa-ui
                tier: post-merge
                tier_jobs: [pwa-ui (webkit 1/3)]
            """);
        var jobs = new[] { "plan", "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)",
                "pwa-ui (chromium 1/3)", "pwa-ui (webkit 1/3)" }
            .Where(n => n != target || replacement != "absent").Select((name, id) => new Dictionary<string, object?>
            {
                ["id"] = id, ["name"] = name == target ? replacement : name, ["status"] = "completed",
                ["conclusion"] = name == target ? conclusion : "success", ["run_attempt"] = 1,
            }).ToArray();
        if (replacement == "missing-property")
            jobs.Single(j => (string?)j["name"] == replacement).Remove("name");
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainJobs: JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }));
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData(true, "failure", "failure")]
    [InlineData(true, "skipped", "failure")]
    [InlineData(true, "success", "success")]
    [InlineData(false, "failure", "failure")]
    [InlineData(false, "success", "success")]
    public void Main_leg_families_check_present_blocking_results_without_reading_post_merge_annotations(
        bool partial, string blocking, string state)
    {
        var folder = Fixture.ScratchFolder();
        var config = Path.Combine(folder, "merge-rule.yml");
        File.Move(WriteConfig(), config);
        File.WriteAllText(config, File.ReadAllText(config).Replace("jobs: [light,",
            "leg_families: [[pwa-ui (chromium 1/3), pwa-ui (webkit 1/3), pwa-ui (webkit 2/3)]], infra_steps: { pwa-ui: [Setup] }, jobs: [light,",
            StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(folder, "catalog.yml"), TierCatalog + """

              - id: ui
                where: ci.yml pwa-ui
                tier: post-merge
                tier_jobs: [pwa-ui (webkit 1/3), pwa-ui (webkit 2/3)]
            """);
        var jobs = new[] { "plan", "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)",
                "pwa-ui (chromium 1/3)", "pwa-ui (webkit 1/3)", "pwa-ui (webkit 2/3)" }
            .Where(n => !partial || n != "pwa-ui (webkit 2/3)").Select((name, id) => new
            {
                id, name, status = "completed", run_attempt = 1,
                conclusion = name == "pwa-ui (chromium 1/3)" ? blocking : name.StartsWith("pwa-ui (webkit", StringComparison.Ordinal) ? "failure" : "success",
                steps = name.StartsWith("pwa-ui (webkit", StringComparison.Ordinal)
                    ? new[] { new { name = "Setup", status = "completed", conclusion = "failure" } } : [],
            }).ToArray();
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainJobs: JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }));
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            // Only the plan job's (id 0) annotation is read, for the run's plan-base record: never a post-merge or other job's.
            Assert.All(github.RestPaths.Where(p => p.Contains("/annotations", StringComparison.Ordinal)), p => Assert.Contains("/check-runs/0/annotations", p, StringComparison.Ordinal));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("SUCCESS", null, true, "success")]
    [InlineData("SUCCESS", "pwa-ui (chromium 1/3)", true, "failure")]
    [InlineData("FAILURE", null, true, "failure")]
    [InlineData("SUCCESS", null, false, "failure")]
    public void A_pull_request_does_not_count_a_failed_post_merge_job_but_shows_it(string gate, string? alsoFailed, bool postMerge, string state)
    {
        var config = MergeRuleConfig.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
        using var doc = JsonDocument.Parse(WaiverPullRequest("pwa-ui (webkit 1/3)", gate: gate,
            extraJobs: alsoFailed is null ? [] : [Job(5002, alsoFailed, "COMPLETED", "FAILURE")]));
        var facts = MergeRuleCommand.ParseFacts(doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest"), config,
            postMerge: postMerge ? new HashSet<string> { "pwa-ui (webkit 1/3)" } : null) with { Whole = 1 };
        var verdict = MergeRule.Evaluate(config, MainGreen, facts)!;
        Assert.Equal(state, verdict.State);
        Assert.Equal(postMerge, verdict.Reasons.Contains("post-merge, not counted: pwa-ui (webkit 1/3) failure"));
        if (state == "success")
            Assert.EndsWith("; post-merge, not counted: pwa-ui (webkit 1/3) failure", verdict.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app (win-arm64)", -1, "success")]
    [InlineData("product (windows-11-arm)", -1, "success")]
    [InlineData("app (win-x64)", -1, "failure")]
    [InlineData("product (windows-latest)", -1, "failure")]
    [InlineData("app (win-arm64)", 0, "success")]
    [InlineData("product (ubuntu-latest)", -1, "failure")]
    public void Main_green_waives_only_the_exact_failed_arm64_instances(string failed, int seconds, string state)
    {
        var jobs = new[] { "plan", "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)", failed }
            .Distinct().Select((name, id) => new { id, name, status = "completed", conclusion = name == failed ? "failure" : "success", run_attempt = 1 }).ToArray();
        var github = new FakeGitHub(GraphQLPullRequest(Head), mainJobs: JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }));
        var config = WriteConfig(arm64Waiver: true);
        try
        {
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], new StringWriter(), github, OnMain,
                () => WaiverExpiry.AddSeconds(seconds), name => name == "ARM64_WAIVER" ? "on" : null);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("old", "success", "")]
    [InlineData("new", "success", "")]
    [InlineData("missing-old", "failure", "pwa-ui (webkit 3/3)")]
    [InlineData("missing-new", "failure", "pwa-ui (webkit 5/5)")]
    [InlineData("missing-common", "failure", "pwa-ui (chromium 1/3)")]
    [InlineData("mixed", "failure", "mixed")]
    [InlineData("both", "failure", "mixed")]
    [InlineData("neither", "failure", "no leg family")]
    [InlineData("failed-old", "failure", "pwa-ui (webkit 3/3)")]
    [InlineData("failed-new", "failure", "pwa-ui (webkit 5/5)")]
    [InlineData("skipped-old", "failure", "pwa-ui (webkit 3/3)")]
    [InlineData("skipped-new", "failure", "pwa-ui (webkit 5/5)")]
    [InlineData("unexpected", "failure", "pwa-ui (webkit 6/6)")]
    [InlineData("universal-red", "failure", "light")]
    [InlineData("pending-new", "failure", "no completed")]
    [InlineData("unset", "success", "")]
    [InlineData("empty", "success", "")]
    public void Leg_families_require_one_complete_exact_set(string scenario, string state, string reason)
    {
        var old = Enumerable.Range(1, 3).Select(i => $"pwa-ui (chromium {i}/3)")
            .Concat(Enumerable.Range(1, 3).Select(i => $"pwa-ui (webkit {i}/3)")).ToArray();
        var newer = old.Take(3).Concat(Enumerable.Range(1, 5).Select(i => $"pwa-ui (webkit {i}/5)")).ToArray();
        var selected = (scenario.EndsWith("new", StringComparison.Ordinal) ? newer : old).ToList();
        var missing = scenario == "missing-common" ? old[0]
            : scenario.EndsWith("new", StringComparison.Ordinal) ? newer[^1] : old[^1];
        if (scenario.StartsWith("missing", StringComparison.Ordinal)) selected.Remove(missing);
        if (scenario == "mixed") selected.Add(newer[^1]);
        if (scenario == "both") selected.AddRange(newer.Skip(3));
        if (scenario == "unexpected") selected.Add("pwa-ui (webkit 6/6)");
        if (scenario is "neither" or "unset" or "empty") selected.Clear();
        var config = WriteConfig();
        try
        {
            if (scenario != "unset")
            {
                var families = scenario == "empty" ? "[]" : JsonSerializer.Serialize(new[] { old, newer });
                File.WriteAllText(config, File.ReadAllText(config).Replace(
                    "jobs: [light, app (win-x64), app (win-arm64), product]",
                    $"jobs: [light, app (win-x64), app (win-arm64), product], leg_families: {families}"));
            }
            var jobs = new[] { "plan", "product (ubuntu-latest)", "light", "app (win-x64)", "app (win-arm64)" }
                .Concat(selected).Select((name, id) => new { id, name,
                    status = scenario == "pending-new" && name == missing ? "in_progress" : "completed", run_attempt = 1,
                    conclusion = (scenario.StartsWith("failed", StringComparison.Ordinal) && name == missing)
                        || (scenario == "universal-red" && name == "light") ? "failure"
                        : scenario == "pending-new" && name == missing ? null
                        : scenario.StartsWith("skipped", StringComparison.Ordinal) && name == missing ? "skipped" : "success" }).ToArray();
            var github = new FakeGitHub(GraphQLPullRequest(Head), mainRuns: MainRuns((5,
                scenario == "pending-new" ? "in_progress" : "completed", scenario == "pending-new" ? null : "success", 1)),
                mainJobs: JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }));
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            if (reason.Length > 0) Assert.Contains(reason, output.ToString(), StringComparison.Ordinal);
            if (state == "success")
                foreach (var name in selected)
                    Assert.Contains($"Main job [required]: {name}:", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Fact]
    public void Leg_families_do_not_allow_unknown_policy_keys()
    {
        var config = WriteConfig();
        try
        {
            Assert.Throws<YamlDotNet.Core.YamlException>(() => MergeRuleConfig.Parse(
                File.ReadAllText(config).Replace("jobs: [light", "leg_familiez: [], jobs: [light")));
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("infra-only", "success")]
    [InlineData("mixed", "failure")]
    [InlineData("unknown", "failure")]
    [InlineData("cancelled-before-tests", "success")]
    [InlineData("cancelled-run", "failure")]
    [InlineData("cancelled-after-tests", "failure")]
    [InlineData("cancelled-during-setup", "success")]
    [InlineData("setup-failed-then-cancelled", "failure")]
    [InlineData("setup-503-then-cancelled", "success")]
    [InlineData("runner-never-started", "success")]
    [InlineData("no-step-data", "failure")]
    [InlineData("empty-step-data", "failure")]
    [InlineData("rerun-used", "success")]
    [InlineData("infra-then-infra", "success")]
    [InlineData("prior-test-failure", "failure")]
    [InlineData("skipped-after-failure", "failure")]
    [InlineData("no-evidence", "failure")]
    [InlineData("npm-ci", "failure")]
    [InlineData("system-packages", "failure")]
    [InlineData("product-infra", "success")]
    [InlineData("build-failure", "failure")]
    [InlineData("wrong-job", "failure")]
    public void Main_classifies_infra_per_job_and_flags_only_one_rerun(string scenario, string state)
    {
        var config = RealConfigWithoutRecordCutoff();
        var required = MergeRuleConfig.Load(config).MainGreen.Jobs;
        // The jobs the merge waits on are the FAST lane's (S2, #4104): product, ha-integration, the light-* jobs and the app build. The browser jobs are
        // the FULL lane's, so the node-setup family stands in for them here (light-node's infra_steps); a step of another family is the wrong job.
        var target = scenario is "product-infra" or "build-failure" or "prior-test-failure" || scenario.EndsWith("then-cancelled", StringComparison.Ordinal) ? "product (ubuntu-latest)"
            : scenario == "wrong-job" ? "ha-integration" : "light-node";
        var attempt = scenario is "rerun-used" or "prior-test-failure" or "infra-then-infra" or "skipped-after-failure" ? 2 : 1;
        object Step(string name, string conclusion) => new { name, status = "completed", conclusion };
        var setup = target.StartsWith("product", StringComparison.Ordinal) ? "Run actions/setup-dotnet@v6"
            : scenario == "npm-ci" ? "Run npm ci"
            : scenario == "system-packages" ? "Download Playwright's system packages"
            : scenario == "wrong-job" ? "Playwright's browsers from main's cache"
            : "Run actions/setup-node@v6";
        var steps = new List<object>
        {
            Step(scenario == "unknown" ? "Unknown step" : setup, "failure"),
            Step("Run tests", scenario == "mixed" ? "failure" : "skipped"),
        };
        // A step that failed before the job was cancelled is judged by its own evidence.
        var conclusion = scenario.EndsWith("then-cancelled", StringComparison.Ordinal) ? "cancelled" : "failure";
        if (scenario.StartsWith("cancelled", StringComparison.Ordinal) || scenario == "runner-never-started")
        {
            conclusion = "cancelled";
            steps = [Step(scenario == "cancelled-during-setup" ? setup : "Set up job", scenario == "cancelled-during-setup" ? "cancelled" : "success"),
                Step("Run tests", scenario == "cancelled-after-tests" ? "success" : "skipped")];
            if (scenario == "runner-never-started")
            {
                conclusion = "failure";
                steps = [Step("Set up job", "skipped"), Step("Run tests", "skipped")];
            }
        }
        if (scenario == "build-failure") steps = [Step("Build", "failure")];
        if (scenario == "skipped-after-failure")
        {
            conclusion = "skipped";
            steps = [Step(setup, "skipped"), Step("Run tests", "skipped")];
        }
        var jobs = required.Select(n => n == "product" ? "product (ubuntu-latest)" : n).Append("plan")
            .Select((name, id) => new Dictionary<string, object?>
            {
                ["id"] = id, ["name"] = name, ["status"] = "completed",
                ["conclusion"] = name == target ? conclusion : "success",
                ["run_attempt"] = name == target ? attempt : 1,
                ["runner_id"] = scenario == "runner-never-started" && name == target ? 0 : 1,
            }).ToArray();
        if (scenario != "no-step-data")
            jobs.Single(j => (string)j["name"]! == target)["steps"] = scenario == "empty-step-data" ? [] : steps;
        // Attempt 1 failed its tests (or, for infra-then-infra, its setup); the rerun then failed in
        // setup, before the tests ran (or, for skipped-after-failure, was skipped).
        if (scenario is "prior-test-failure" or "infra-then-infra" or "skipped-after-failure")
            jobs = [.. jobs, new Dictionary<string, object?>
            {
                ["id"] = 99, ["name"] = target, ["status"] = "completed", ["conclusion"] = "failure",
                ["run_attempt"] = 1, ["runner_id"] = 1, ["steps"] = scenario == "infra-then-infra"
                    ? new[] { Step(setup, "failure"), Step("Run tests", "skipped") }
                    : new[] { Step(setup, "success"), Step("Run tests", "failure") },
            }];
        // A step's name says where it failed, never why: only network or runner evidence exempts it.
        var evidence = scenario switch
        {
            "no-evidence" => "Process completed with exit code 1.",
            "product-infra" => "Process completed with exit code 124.",
            "setup-failed-then-cancelled" => "Version 99.0.x is not a valid .NET SDK version.",
            "cancelled-during-setup" => "The operation was canceled.",
            _ => "Response status code does not indicate success: 503 (Service Unavailable).",
        };
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRuns((5, "completed", scenario == "cancelled-run" ? "cancelled" : "failure", attempt)),
            mainJobs: JsonSerializer.Serialize(new { total_count = jobs.Length, jobs }),
            annotations: JsonSerializer.Serialize(new[] { new { annotation_level = "failure", message = evidence } }));
        var output = new StringWriter();
        MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain);
        var posted = Assert.Single(github.Posted);
        Assert.Contains($" {state} merge-rule ", posted, StringComparison.Ordinal);
        if (state == "failure")
            Assert.DoesNotContain("INFRA", posted, StringComparison.Ordinal);
        else if (attempt > 1)
            Assert.Contains($"INFRA-PERSISTENT {target}: rerun used, open an issue", posted, StringComparison.Ordinal);
        else
        {
            Assert.Contains("ALERT infra-only", posted, StringComparison.Ordinal);
            Assert.Contains("rerun needed (once)", posted, StringComparison.Ordinal);
            Assert.Contains(target, output.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Infra_alerts_follow_the_blocking_reason_compactly_and_the_report_ignores_them()
    {
        var main = MainGreen with { Alerts = [.. new[] { "1/3", "2/3", "3/3" }.Select(s => $"ALERT infra-only pwa-ui (webkit {s}): rerun needed (once)")] };
        var held = MergeRule.Evaluate(Config, main, Pr(labels: ["hold"], statuses: [First()]))!;

        Assert.Equal("Held by the label 'hold'; ALERT infra-only pwa-ui (webkit 1/3): rerun needed (once) (+2 more)", held.Description);
        Assert.Equal("held", WeeklyReport.Category(held.Description));
        Assert.Equal("held", WeeklyReport.Category("ALERT infra-only light: rerun needed (once); Held by the label 'hold'"));
        Assert.Equal("held", WeeklyReport.Category("INFRA-PERSISTENT light: rerun used, open an issue; Held by the label 'hold'"));
    }

    // Run 6 (newer) has no real product (or light) result; run 5 (older) passed or failed its tests.
    // "unusable": run 5 never ran product but failed light's tests; run 4 is green.
    // "cleared": run 5's product passed, then its rerun failed only in setup; run 4 failed its tests.
    [Theory]
    [InlineData("skipped-retry", "success", "failure")]
    [InlineData("skipped-placeholder", "success", "failure")]
    [InlineData("light-infra", "unusable", "failure")]
    [InlineData("infra", "failure", "failure")]
    [InlineData("infra", "success", "success")]
    [InlineData("infra", "cleared", "success")]
    [InlineData("infra", "rerunning", "failure")]
    [InlineData("success-then-infra", "failure", "success")]
    [InlineData("success-then-skipped", "failure", "success")]
    [InlineData("cancelled-before-tests", "failure", "failure")]
    [InlineData("two-failed-steps", "success", "failure")]
    [InlineData("two-steps-one-note", "success", "failure")]
    [InlineData("two-infra-notes", "success", "failure")]
    [InlineData("deterministic-note", "success", "failure")]
    [InlineData("zero-jobs-cancelled", "success", "success")]
    [InlineData("arm-waiver-on", "failure", "success")]
    [InlineData("arm-waiver-off", "failure", "success")]
    [InlineData("arm-waiver-on-retried", "success", "success")]
    [InlineData("arm-waiver-off-retried", "success", "success")]
    public void A_newer_run_without_a_real_result_never_hides_an_older_failure_or_a_deterministic_one(string scenario, string older, string state)
    {
        object Step(string name, string conclusion) => new { name, status = "completed", conclusion };
        object Entry(int id, string name, string conclusion, int attempt, params object[] steps) =>
            new { id, name, status = "completed", conclusion, run_attempt = attempt, runner_id = 1, steps };
        const string product = "product (ubuntu-latest)", arm = "app (win-arm64)";
        var replaced = scenario == "light-infra" ? "light" : scenario.StartsWith("arm", StringComparison.Ordinal) ? arm : null;
        object[] retried = [Entry(10, product, "success", 1), scenario == "success-then-skipped" ? Entry(11, product, "skipped", 2)
            : Entry(11, product, "failure", 2, Step("Set up job", "failure"), Step("Run tests", "skipped"))];
        object[] tried = scenario switch
        {
            "skipped-retry" or "skipped-placeholder" => [Entry(10, product, "failure", 1, Step("Set up job", "success"), Step("Run tests", "failure")),
                Entry(11, scenario == "skipped-retry" ? product : "product", "skipped", 2)],
            "light-infra" => [Entry(10, product, "success", 1), Entry(12, "light", "failure", 1, Step("Set up job", "failure"), Step("Run tests", "skipped"))],
            // "retried": a waivable arm64 test failure, then a rerun cancelled before its tests.
            _ when replaced == arm => [Entry(10, product, "success", 1), .. scenario.EndsWith("retried", StringComparison.Ordinal)
                ? new[] { Entry(13, arm, "failure", 1, Step("Run tests", "failure")), Entry(14, arm, "cancelled", 2, Step("Set up job", "success"), Step("Run tests", "skipped")) }
                : [Entry(13, arm, "failure", 1, Step("Set up job", "failure"), Step("Run tests", "skipped"))]],
            "success-then-infra" or "success-then-skipped" => retried,
            "cancelled-before-tests" => [Entry(10, product, "cancelled", 1, Step("Set up job", "success"), Step("Run tests", "skipped"))],
            _ => [Entry(10, product, "failure", 1, Step("Set up job", "failure"), Step("Run tests", "skipped"),
                Step("Post Run actions/checkout@v4", scenario.StartsWith("two-", StringComparison.Ordinal) ? "failure" : "success"))],
        };
        string[] names = ["plan", "light", "app (win-x64)", "app (win-arm64)"];
        var settled = names.Select((name, id) => Entry(id, name, "success", 1)).ToArray();
        var jobs = settled.Where((_, id) => names[id] != replaced).Concat(tried).ToArray();
        // "rerunning": run 5's product failed its tests and its retry is still running; run 4 is green.
        object[]? fifth = older switch
        {
            "unusable" => [Entry(0, "plan", "success", 1), Entry(1, "product", "skipped", 1), Entry(2, "light", "failure", 1, Step("Run tests", "failure")),
                Entry(3, "app (win-x64)", "success", 1), Entry(4, "app (win-arm64)", "success", 1)],
            "cleared" => [.. settled, .. retried],
            "rerunning" => [.. settled, Entry(10, product, "failure", 1, Step("Run tests", "failure")),
                new { id = 11, name = product, status = "in_progress", conclusion = (string?)null, run_attempt = 2, runner_id = 1 }],
            _ => null,
        };
        const string unavailable = "Response status code does not indicate success: 503 (Service Unavailable).";
        var notes = new[] { unavailable, scenario switch
            {
                "two-failed-steps" => "fatal: bad config line 1 in file .git/config. Process completed with exit code 1.",
                "deterministic-note" => "Version 99.0.x is not a valid .NET SDK version.",
                "two-infra-notes" => unavailable,
                _ => null,
            } }.OfType<string>().Select(message => new { annotation_level = "failure", message });
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: MainRuns((6, "completed", scenario.Contains("cancelled", StringComparison.Ordinal) ? "cancelled" : "failure", 1), (5, "completed", older, 1),
                (4, "completed", older == "cleared" ? "failure" : "success", 1)),
            jobsByRun: new Dictionary<long, string> { [6] = JsonSerializer.Serialize(scenario == "zero-jobs-cancelled"
                ? new { total_count = 0, jobs = Array.Empty<object>() } : new { total_count = jobs.Length, jobs }),
                [fifth is null ? 0 : 5] = JsonSerializer.Serialize(new { total_count = fifth?.Length ?? 0, jobs = fifth ?? [] }) },
            annotations: JsonSerializer.Serialize(notes));
        var config = WriteConfig(arm64Waiver: replaced == arm);
        try
        {
            File.WriteAllText(config, File.ReadAllText(config).Replace("jobs: [light",
                "infra_steps: { product: [Set up job, Post Run actions/checkout@*], light: [Set up job], app: [Set up job] }, jobs: [light", StringComparison.Ordinal));
            var output = new StringWriter();
            // The waiver ignores the switch: with the config present it is always on (off scenarios prove it).
            MergeRuleCommand.Run(["--all", "--config", config, "--post"], output, github, OnMain,
                () => WaiverExpiry.AddSeconds(-1), name => name == "ARM64_WAIVER" && scenario.StartsWith("arm-waiver-on", StringComparison.Ordinal) ? "on" : null);
            Assert.Contains($" {state} merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            if (scenario == "infra" && older != "cleared")
                Assert.Contains($"ALERT infra-only {product}: rerun needed (once)", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    // The real config, for its job names, minus its plan-base record cutoff: the fixtures that read it carry no run dates and no records.
    static string RealConfigWithoutRecordCutoff()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"merge-rule-{Guid.NewGuid():N}.yml");
        File.WriteAllLines(path, File.ReadAllLines(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml")).Where(l => !l.Contains("reliance_record_from", StringComparison.Ordinal)));
        return path;
    }
    static string WriteConfig(bool arm64Waiver = false, string? recordFrom = null)
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"merge-rule-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, """
            base: main
            status_poster: github-actions
            copilot_reviewer: copilot-pull-request-reviewer
            hold_labels: [hold]
            independent_review: { context: independent-review, posters: [danswett] }
            codeql: { workflow: CodeQL, check: CodeQL }
            main_green: { workflow: ci.yml, exempt_labels: [fixes-main], exempt_paths: [tests/AgentBridge.*.Tests/**], jobs: [light, app (win-x64), app (win-arm64), product] }
            copilot_waiver: { second_review: independent-review-2 }
            sensitive_paths: [docs/old.md]
            """.Replace("jobs: [light,", recordFrom is null ? "jobs: [light," : $"reliance_record_from: \"{recordFrom}\", jobs: [light,", StringComparison.Ordinal) + (arm64Waiver ? "\n" + WaiverYaml : ""));
        return path;
    }

    // Main's CI runs as REST lists them, newest first: an id, then its status, conclusion and attempt.
    // Runs created AgeMinutes before now, newest first as given.
    static string MainRunsAged(DateTimeOffset now, params (long Id, string Status, string? Conclusion, int Attempt, int AgeMinutes)[] runs) =>
        JsonSerializer.Serialize(new
        {
            total_count = runs.Length,
            workflow_runs = runs.Select(r => new
            {
                id = r.Id, head_sha = $"c{r.Id}".PadRight(40, '0'), status = r.Status, conclusion = r.Conclusion, run_attempt = r.Attempt,
                created_at = now.AddMinutes(-r.AgeMinutes).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            }),
        });

    // A run with a status and conclusion as given (or none), for the values GitHub does not document.
    static string MainRunsRaw(DateTimeOffset now, long id, string? status, string? conclusion, int ageMinutes, long olderId, string olderStatus, string? olderConclusion) =>
        JsonSerializer.Serialize(new
        {
            total_count = 2,
            workflow_runs = new object[]
            {
                status is null
                    ? new { id, head_sha = $"c{id}".PadRight(40, '0'), conclusion, run_attempt = 1, created_at = now.AddMinutes(-ageMinutes).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) }
                    : (object)new { id, head_sha = $"c{id}".PadRight(40, '0'), status, conclusion, run_attempt = 1, created_at = now.AddMinutes(-ageMinutes).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) },
                new { id = olderId, head_sha = $"c{olderId}".PadRight(40, '0'), status = olderStatus, conclusion = olderConclusion, run_attempt = 1, created_at = now.AddMinutes(-ageMinutes - 60).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) },
            },
        });

    static string MainRuns(params (long Id, string Status, string? Conclusion, int Attempt)[] runs) =>
        JsonSerializer.Serialize(new
        {
            total_count = runs.Length,
            workflow_runs = runs.Select(r => new { id = r.Id, head_sha = $"c{r.Id}".PadRight(40, '0'), status = r.Status, conclusion = r.Conclusion, run_attempt = r.Attempt }),
        });

    static object Suite(string slug, object? run, string status, string? conclusion, params object[] checkRuns) =>
        new { app = new { slug }, workflowRun = run, status, conclusion, checkRuns = new { nodes = checkRuns } };

    static object TruncatedSuite(string slug, object run, params object[] checkRuns) =>
        new { app = new { slug }, workflowRun = run, status = "COMPLETED", conclusion = "SUCCESS", checkRuns = new { totalCount = 70, nodes = checkRuns } };

    static object Workflow(long id, string name) => new { databaseId = id, @event = "pull_request", workflow = new { name } };

    static object Job(long id, string name, string status, string? conclusion = null) => new { databaseId = id, name, status, conclusion };

    static string GraphQLPullRequest(string head, string? commitOid = null, (string State, string Description)? mergeRule = null, string[]? labels = null, string receiptCreator = "danswett", string mergeRuleCreator = "github-actions", int number = 42, object[]? extraSuites = null, object[]? extraStatuses = null, int? labelsTotal = null, string title = "A change", string reviewBody = GenuineReview, bool secondReceipt = true)
    {
        var statuses = new List<object>
        {
            new { context = "independent-review", state = "SUCCESS", description = "sec-42 CLEAN, claude-opus-5.5", createdAt = "2026-11-03T20:00:00Z", creator = new { login = receiptCreator } },
        };
        if (secondReceipt)
            statuses.Add(new { context = "independent-review-2", state = "SUCCESS", description = "sr-42b CLEAN, gpt-6.1-sol", createdAt = "2026-11-03T20:00:00Z", creator = new { login = receiptCreator } });
        if (mergeRule is { } m)
            statuses.Add(new { context = "merge-rule", state = m.State.ToUpperInvariant(), description = m.Description, createdAt = "2026-11-03T20:01:00Z", creator = new { login = mergeRuleCreator } });
        statuses.AddRange(extraStatuses ?? []);
        var pr = new
        {
            number,
            title,
            state = "OPEN",
            isDraft = false,
            baseRefName = "main",
            headRefOid = head,
            labels = new { totalCount = labelsTotal ?? (labels ?? []).Length, nodes = (labels ?? []).Select(l => new { name = l }).ToArray() },
            reviews = new
            {
                nodes = new object[]
                {
                    new { author = new { __typename = "User", login = "copilot-pull-request-reviewer" }, state = "COMMENTED", body = GenuineReview, commit = new { oid = head } },
                    new { author = new { __typename = "Bot", login = "copilot-pull-request-reviewer" }, state = "COMMENTED", body = reviewBody, commit = new { oid = head } },
                },
            },
            commits = new
            {
                nodes = new object[]
                {
                    new
                    {
                        commit = new
                        {
                            oid = commitOid ?? head,
                            status = new { contexts = statuses },
                            checkSuites = new
                            {
                                nodes = new object[]
                                {
                                    Suite("github-actions", new { databaseId = 1, @event = "pull_request", workflow = new { name = "CodeQL" } }, "COMPLETED", "SKIPPED"),
                                    Suite("github-actions", new { databaseId = 3, @event = "pull_request", workflow = new { name = "CodeQL" } }, "COMPLETED", "SUCCESS"),
                                    Suite("github-actions", new { databaseId = 4, @event = "push", workflow = new { name = "CodeQL" } }, "COMPLETED", "FAILURE"),
                                    Suite("github-actions", new { databaseId = 5, @event = "pull_request", workflow = new { name = "Imposter" } }, "COMPLETED", "SUCCESS",
                                        new { databaseId = 99, name = "CodeQL", status = "COMPLETED", conclusion = "SUCCESS" }),
                                    Suite("github-advanced-security", null, "COMPLETED", "NEUTRAL",
                                        new { databaseId = 7, name = "CodeQL", status = "COMPLETED", conclusion = "NEUTRAL" }),
                                }.Concat(extraSuites ?? []).ToArray(),
                            },
                        },
                    },
                },
            },
        };
        return JsonSerializer.Serialize(new { data = new { repository = new { pullRequest = pr } } });
    }

    /// <summary>
    /// GitHub as the command sees it: <paramref name="one"/> answers a single pull request's query,
    /// <paramref name="listed"/> (or <paramref name="one"/>) the open list's,
    /// <paramref name="statuses"/> REST's status history, and <paramref name="mainRuns"/> (or one
    /// green run) main's CI.
    /// </summary>
    // A run's plan job has the id PlanJobBase + the run's id, so a test can say what that run's plan job annotated.
    const long PlanJobBase = 1_000_000;

    static string Sha(long run) => $"c{run}".PadRight(40, '0');

    // The plan-base record of a run that diffed from its own base and relied on no parent, or on the in-flight parent run given.
    static string Relies(long parentRun) => $"base={Sha(1)} relied-parent={Sha(parentRun)}";

    static readonly string RelyNone = $"base={Sha(1)} relied-parent=none";

    sealed class FakeGitHub(string one, string[]? listed = null, string statuses = "[]", IReadOnlyDictionary<int, string>? byNumber = null, string? files = null, bool failChecks = false, bool listFailsAfterFirstPage = false, bool failStatuses = false, string? mainRuns = null, bool failMain = false, string? mainJobs = null, string? mainHead = null, string[]? mainJobPages = null, IReadOnlyDictionary<long, string>? jobsByRun = null, string[]? mainRunPages = null, string annotations = "[]", IReadOnlyDictionary<long, string>? unreadableRuns = null, IReadOnlyDictionary<long, int>? unreadableTimes = null, int restDelayMs = 0, Func<string, int>? restDelayFor = null, int overlapOf = 0, Func<string, bool>? overlapOn = null, IReadOnlyDictionary<long, string>? planRecords = null, (string Sha, string Runs)? changeAfterLookup = null, Action<string>? beforeRest = null, Action<string>? onPost = null, string? mainCommits = null) : IGitHub
    {
        public Func<string, string>? CommitHistoryFor { get; init; }
        /// <summary>Answers any REST path it returns JSON for (or throws for) before the defaults.</summary>
        public Func<string, string?>? RestFor { get; init; }
        /// <summary>Fails any GraphQL query it returns an exception for.</summary>
        public Func<string, Exception?>? GraphQLFails { get; init; }
        /// <summary>quality/merge-rule.yml at a commit (the ref asked for); null, or unset, fails the read; "!base64 " sends the rest as the content.</summary>
        public Func<string, string?>? MergeRuleAt { get; init; }
        public bool RespectLightQueries { get; init; } = true;
        public List<string> Posted { get; } = [];
        public List<(string Sha, string State, string Generation)> Checkpoints { get; } = [];
        public int? CheckpointLimit { get; init; }
        public string? CurrentRuns { get; set; }
        public string[]? CurrentListed { get; set; }
        public string CheckpointPoster { get; set; } = "github-actions[bot]";
        public string? OldCheckpointPoster { get; init; }
        public bool MixedCaseCheckpoints { get; init; }
        /// <summary>The open pull requests GitHub says there are; unset: as many as are listed.</summary>
        public int? OpenTotal { get; init; }

        /// <summary>What every read of main's CI fails with, while set (failMain's is HTTP 502).</summary>
        public string? MainError { get; set; } = failMain ? "gh: HTTP 502" : null;

        // Main's runs as they are now: after the first lookup of changeAfterLookup's sha, the runs it names (a run that was going has finished).
        bool changed;

        string Runs() => CurrentRuns ?? (changed && changeAfterLookup is { } change ? change.Runs : mainRuns ?? MainRuns((1, "completed", "success", 1)));

        // What was recorded, as a copy: a read still in flight may add to it while a test looks, and a list
        // enumerated while it is written throws.
        public List<string> RestPaths { get { lock (this) return [.. restPaths]; } }

        readonly List<string> restPaths = [];

        /// <summary>Every GraphQL query's text, and the pull request numbers asked for one at a time.</summary>
        public List<string> Queries { get { lock (this) return [.. queries]; } }

        public List<int> NumbersRead { get { lock (this) return [.. numbersRead]; } }

        readonly List<string> queries = [];

        readonly List<int> numbersRead = [];

        readonly Dictionary<long, int> unreadableSeen = [];

        // Whether this read of an unreadable run fails: always, or only the first few times (a blip).
        bool Fails(long id)
        {
            if (unreadableTimes is null || !unreadableTimes.TryGetValue(id, out var times)) { return true; }
            var seen = unreadableSeen.GetValueOrDefault(id);
            unreadableSeen[id] = seen + 1;
            return seen < times;
        }

        /// <summary>The most REST reads that were in flight at once, and how many were made.</summary>
        public int MaxConcurrentRest { get; private set; }
        public int MaxConcurrentPosts { get; private set; }

        int inFlight;
        int posting;

        // A rendezvous, not a delay: each read that overlapOn picks (all, when null) waits until overlapOf of them
        // are in flight at once, then they all go. Reads that really overlap pass at once however slow the machine;
        // reads made one after another never meet, and the first fails after the safety wait (a failure path only:
        // a pass never waits on the clock).
        readonly ManualResetEventSlim overlapped = new(false);

        int meeting;

        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables)
        {
            lock (this)
            {
                var result = GraphQLCore(query, variables);
                if (!RespectLightQueries || query.Contains("checkSuites", StringComparison.Ordinal))
                    return result;
                using (result)
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(result.RootElement.GetRawText())!;
                    var repo = node["data"]!["repository"]!;
                    IEnumerable<System.Text.Json.Nodes.JsonNode?> prs = variables.ContainsKey("number")
                        ? new[] { repo["pullRequest"] } : repo["pullRequests"]!["nodes"]!.AsArray();
                    foreach (var pr in prs)
                        pr!["commits"]!["nodes"]![0]!["commit"]!.AsObject().Remove("checkSuites");
                    return JsonDocument.Parse(node.ToJsonString());
                }
            }
        }

        JsonDocument GraphQLCore(string query, IReadOnlyDictionary<string, object> variables)
        {
            queries.Add(query);
            if (GraphQLFails?.Invoke(query) is { } boom) throw boom;
            if (failChecks && query.Contains("checkSuites", StringComparison.Ordinal))
                throw new InvalidOperationException("gh: HTTP 502");
            if (variables.TryGetValue("number", out var number))
            {
                numbersRead.Add((int)number);
                return JsonDocument.Parse(byNumber?.GetValueOrDefault((int)number) ?? one);
            }
            if (listFailsAfterFirstPage && variables.ContainsKey("cursor"))
                throw new InvalidOperationException("gh: HTTP 502");
            var nodes = (CurrentListed ?? listed ?? [one]).Select(json =>
            {
                using var pr = JsonDocument.Parse(json);
                return pr.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest").GetRawText();
            });
            var pageInfo = listFailsAfterFirstPage ? """{"hasNextPage": true, "endCursor": "c1"}""" : """{"hasNextPage": false, "endCursor": null}""";
            var total = OpenTotal ?? nodes.Count();
            return JsonDocument.Parse("""{"data": {"repository": {"pullRequests": {"totalCount": """ + total + """, "pageInfo": """ + pageInfo + """, "nodes": [""" + string.Join(",", nodes) + "]}}}}");
        }

        public JsonDocument Rest(string path)
        {
            var now = Interlocked.Increment(ref inFlight);
            lock (this)
                MaxConcurrentRest = Math.Max(MaxConcurrentRest, now);
            try
            {
                if (overlapOf > 0 && (overlapOn?.Invoke(path) ?? true))
                {
                    if (Interlocked.Increment(ref meeting) >= overlapOf) { overlapped.Set(); }
                    if (!overlapped.Wait(TimeSpan.FromSeconds(20)))
                        throw new InvalidOperationException($"reads were never in flight together: {path}");
                }
                var delay = restDelayFor?.Invoke(path) ?? restDelayMs;
                if (delay > 0)
                    Thread.Sleep(delay);
                beforeRest?.Invoke(path);
                lock (this)
                    return RestCore(path);
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }

        JsonDocument RestCore(string path)
        {
            restPaths.Add(path);
            if (RestFor?.Invoke(path) is { } given)
                return JsonDocument.Parse(given);
            if (path.Contains("/contents/quality/merge-rule.yml?ref=", StringComparison.Ordinal))
                return MergeRuleAt?.Invoke(path[(path.LastIndexOf('=') + 1)..]) is { } yaml
                    ? JsonDocument.Parse(JsonSerializer.Serialize(new { encoding = "base64", content = yaml.StartsWith("!base64 ", StringComparison.Ordinal) ? yaml[8..] : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(yaml)) }))
                    : throw new InvalidOperationException("gh: Not Found (HTTP 404)");
            if (path.Contains("/commits?sha=", StringComparison.Ordinal))
                return JsonDocument.Parse(CommitHistoryFor?.Invoke(path) ?? mainCommits ?? throw new InvalidOperationException("unexpected commit history read"));
            if (path.Contains("/git/ref/heads/", StringComparison.Ordinal))
            {
                if (MainError is not null) throw new InvalidOperationException(MainError);
                using var all = JsonDocument.Parse(Runs());
                return JsonDocument.Parse(JsonSerializer.Serialize(new { @object = new
                {
                    sha = mainHead ?? all.RootElement.GetProperty("workflow_runs").EnumerateArray().FirstOrDefault().GetProperty("head_sha").GetString(),
                } }));
            }
            if (path.Contains("&head_sha=", StringComparison.Ordinal))
            {
                using var all = JsonDocument.Parse(Runs());
                var matching = all.RootElement.GetProperty("workflow_runs").EnumerateArray()
                    .Where(run => run.GetProperty("head_sha").GetString() == path[(path.LastIndexOf('=') + 1)..]).ToArray();
                var answer = JsonDocument.Parse(JsonSerializer.Serialize(new { total_count = matching.Length, workflow_runs = matching }));
                if (changeAfterLookup is { } change && path.EndsWith($"head_sha={change.Sha}", StringComparison.Ordinal)) { changed = true; }
                return answer;
            }
            if (path.Contains("/actions/workflows/", StringComparison.Ordinal))
            {
                if (mainRunPages is not null)
                {
                    var page = int.Parse(path[(path.LastIndexOf('=') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
                    return page > mainRunPages.Length ? throw new InvalidOperationException("gh: HTTP 502") : JsonDocument.Parse(mainRunPages[page - 1]);
                }
                return MainError is not null ? throw new InvalidOperationException(MainError) : JsonDocument.Parse(Runs());
            }
            if (path.Contains("/actions/runs/", StringComparison.Ordinal))
            {
                // A run whose jobs gh can't give: a 404 or another non-2xx (gh exits 1 and says so), or a body that is empty or cut short.
                if (unreadableRuns is not null)
                    foreach (var (id, kind) in unreadableRuns)
                        if (path.Contains($"/actions/runs/{id}/jobs?", StringComparison.Ordinal)
                            && Fails(id))
                            throw kind switch
                            {
                                "404" => new InvalidOperationException($"gh api repos/danswett/agent-bridge/actions/runs/{id}/jobs failed (1): gh: Not Found (HTTP 404)"),
                                "500" => new InvalidOperationException($"gh api repos/danswett/agent-bridge/actions/runs/{id}/jobs failed (1): gh: Internal Server Error (HTTP 500)"),
                                "empty" => new JsonException("The input does not contain any JSON tokens."),
                                _ => new JsonException("Expected depth to be zero at the end of the JSON payload."),
                            };
                if (jobsByRun is not null)
                    foreach (var (id, json) in jobsByRun)
                        if (path.Contains($"/actions/runs/{id}/jobs?", StringComparison.Ordinal))
                            return JsonDocument.Parse(json);
                if (mainJobPages is not null)
                {
                    var page = int.Parse(path[(path.LastIndexOf('=') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
                    return JsonDocument.Parse(mainJobPages[page - 1]);
                }
                if (mainJobs is not null) return JsonDocument.Parse(mainJobs);
                using var all = JsonDocument.Parse(Runs());
                var run = all.RootElement.GetProperty("workflow_runs").EnumerateArray().Single(r =>
                    path.Contains($"/actions/runs/{r.GetProperty("id").GetInt64()}/jobs?", StringComparison.Ordinal));
                return JsonDocument.Parse(JsonSerializer.Serialize(new { total_count = 5, jobs =
                    new[] { "light", "app (win-x64)", "app (win-arm64)", "product (ubuntu-latest)", "plan" }.Select((name, id) => new
                    {
                        id = name == "plan" ? PlanJobBase + run.GetProperty("id").GetInt64() : id, name, status = name == "plan" ? "completed" : run.GetProperty("status").GetString(),
                        conclusion = name == "plan" ? "success" : run.GetProperty("conclusion").GetString(), run_attempt = run.GetProperty("run_attempt").GetInt32(),
                    }),
                }));
            }
            if (path.Contains("/check-runs/", StringComparison.Ordinal) && path.Contains("/annotations", StringComparison.Ordinal))
            {
                var checkRun = long.Parse(path[(path.IndexOf("/check-runs/", StringComparison.Ordinal) + "/check-runs/".Length)..path.IndexOf("/annotations", StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture);
                if (checkRun >= PlanJobBase && planRecords is not null && planRecords.TryGetValue(checkRun - PlanJobBase, out var record))
                    return JsonDocument.Parse(JsonSerializer.Serialize(new[] { new { title = "plan-base", message = record, annotation_level = "notice" } }));
                return JsonDocument.Parse(annotations);
            }
            if (path.Contains($"/commits/{MainCommit}/statuses", StringComparison.Ordinal))
            {
                var page = path.Contains("&page=", StringComparison.Ordinal)
                    ? int.Parse(path[(path.LastIndexOf('=') + 1)..], System.Globalization.CultureInfo.InvariantCulture) : 0;
                var history = Checkpoints.Select((c, i) =>
                    new { id = 1000L + i, context = MixedCaseCheckpoints && i < 2 ? "MERGE-RULE-GENERATION" : "merge-rule-generation",
                        state = c.State, description = c.Generation,
                        creator = new { login = c.Generation == "old" ? OldCheckpointPoster ?? CheckpointPoster : CheckpointPoster } }).Reverse();
                if (page > 0) history = history.Skip((page - 1) * 100).Take(100);
                return JsonDocument.Parse(JsonSerializer.Serialize(history));
            }
            if (failStatuses && path.Contains("/statuses", StringComparison.Ordinal))
                throw new InvalidOperationException("gh: HTTP 502");
            return JsonDocument.Parse(path.Contains("/statuses", StringComparison.Ordinal)
                ? statuses
                : files ?? """{"files": [{"filename": "docs/status.md", "additions": 1, "deletions": 0}, {"filename": "docs/new.md", "previous_filename": "docs/old.md", "additions": 1, "deletions": 0}]}""");
        }

        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl)
        {
            if (context == "merge-rule-generation" && CheckpointLimit is { } limit && Checkpoints.Count >= limit)
                throw new InvalidOperationException("GitHub status limit reached");
            var now = Interlocked.Increment(ref posting);
            lock (this) MaxConcurrentPosts = Math.Max(MaxConcurrentPosts, now);
            try
            {
                onPost?.Invoke(sha);
                lock (this)
                    if (context == "merge-rule-generation") Checkpoints.Add((sha, state, description));
                    else Posted.Add($"{sha} {state} {context} {description} {targetUrl}");
            }
            finally { Interlocked.Decrement(ref posting); }
        }
    }
}

using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public class ResolveBotThreadsTests
{
    const string Good = "independent_review:\n  context: independent-review\n  posters: [danswett]\n\ncopilot_waiver:\n  second_review: independent-review-2\n";

    [Fact]
    public void The_real_rule_file_parses()
    {
        var (exit, output) = Run(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml")));

        Assert.Equal(0, exit);
        Assert.Contains("independent-review-2", output);
    }

    [Theory]
    [InlineData("")]
    [InlineData("independent_review:\n  posters: []\n")]
    [InlineData("independent_review:\n  context: independent-review\n  posters: [danswett]\n")]
    [InlineData("independent_review:\n  context: independent-review-2\n  posters: [danswett]\n\ncopilot_waiver:\n  second_review: independent-review-2\n")]
    [InlineData("independent_review:\n  context: independent-review\n  posters: [danswett]\n\ncopilot_waiver:\n  second_review: independent-review-22\n")]
    [InlineData("independent_review:\n  context: independent-review\n  posters: [danswett]\n\ncopilot_waiver:\n  second_review: independent-review\n")]
    // Keys only in a comment, or in the wrong section.
    [InlineData("# context: independent-review\nindependent_review:\n  posters: [danswett]\n\ncopilot_waiver:\n  second_review: independent-review-2\n")]
    [InlineData("independent_review:\n  context: independent-review\n  posters: [danswett]\n\ncopilot_waiver:\n  # second_review: independent-review-2\n")]
    [InlineData("other:\n  posters: [danswett]\nindependent_review:\n  context: independent-review\n\ncopilot_waiver:\n  second_review: independent-review-2\n")]
    public void A_near_miss_in_the_rule_file_is_refused(string rule)
    {
        var (exit, _) = Run(rule);

        Assert.NotEqual(0, exit);
    }

    [Fact]
    public void The_exact_keys_are_read()
    {
        var (exit, output) = Run(Good);

        Assert.Equal(0, exit);
        Assert.Contains("\"posters\":\"danswett\"", output);
    }

    [Theory]
    [InlineData("", "null")]
    [InlineData("'a', \"b\"", "[\"a\",\"b\"]")]
    [InlineData("\"a&b\"", "\"a&b\"")]
    public void Parse_only_preserves_poster_json_shape_and_never_calls_GitHub(string posters, string json)
    {
        var (code, text) = Run(Good.Replace("[danswett]", $"[{posters}]").Replace("\n", "\r\n", StringComparison.Ordinal));
        Assert.Equal(0, code);
        Assert.Equal($"{{\"posters\":{json},\"second\":\"independent-review-2\"}}{Environment.NewLine}", text);
    }

    [Fact]
    public void PowerShell_parameter_spellings_still_parse_without_GitHub()
    {
        Assert.Equal(0, Run(Good, legacy: true).Exit);
    }

    static (int Exit, string Output) Run(string rule, bool legacy = false)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var file = Path.Combine(folder, "rule.yml");
            File.WriteAllText(file, rule);
            using var output = new StringWriter();
            string[] args = legacy ? ["-Pr", "1", "-RuleFile", file, "-ParseRuleOnly"] : ["--pr", "1", "--rule-file", file, "--parse-rule-only"];
            try { return (ResolveBotThreadsCommand.Run(args, output, _ => throw new Exception("No GitHub")), output.ToString()); }
            catch (ArgumentException e) { return (2, e.Message); }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    static object Status(string context, string state, string description, string login = "danswett", string? type = null) =>
        new { context, state, description, creator = new { login, type = type ?? (login.EndsWith("[bot]", StringComparison.Ordinal) ? "Bot" : "User") } };
    static object Comment(string? login, string kind = "Bot") =>
        new { author = login is null ? null : new { login, __typename = kind } };
    static object Thread(string id, object[] comments, bool resolved = false, bool more = false) =>
        new { id, path = "file.cs", isResolved = resolved, comments = new { nodes = comments, pageInfo = new { hasNextPage = more } } };

    static (int Code, string Text, List<string[]> Calls) Execute(object[] threads, object[]? statuses = null, bool apply = false, bool paginate = false,
        Func<string[], string?>? answer = null, List<string[]>? requests = null, string rule = Good)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var ruleFile = Path.Combine(folder, "rule.yml"); File.WriteAllText(ruleFile, rule);
            using var output = new StringWriter { NewLine = "\n" }; var calls = requests ?? [];
            string Gh(string[] args)
            {
                calls.Add(args);
                if (answer?.Invoke(args) is { } replaced) return replaced;
                if (args.Contains("--slurp")) return JsonSerializer.Serialize((statuses ?? [
                        Status("independent-review", "success", "gpt-6.1-sol"), Status("independent-review-2", "success", "claude-sonnet-5.5")]).Chunk(1));
                if (args.Any(a => a.StartsWith("query=mutation", StringComparison.Ordinal)))
                    return """{"data":{"resolveReviewThread":{"thread":{"id":"a","isResolved":true}}}}""";
                return JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        repository = new
                        {
                            pullRequest = new
                            {
                                headRefOid = "head",
                                reviewThreads = new
                                {
                                    nodes = threads,
                                    pageInfo = new
                                    {
                                        hasNextPage = paginate && !args.Contains("after=next"),
                                        endCursor = "next"
                                    }
                                }
                            }
                        }
                    }
                });
            }
            var code = ResolveBotThreadsCommand.Run(["--pr", "1", "--rule-file", ruleFile, .. apply ? new[] { "--apply" } : []], output, Gh);
            return (code, output.ToString(), calls);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("copilot-pull-request-reviewer")]
    [InlineData("COPILOT[bot]")]
    [InlineData("chatgpt-codex-connector[bot]")]
    [InlineData("codex")]
    public void Only_complete_unresolved_bot_only_threads_are_selected(string bot)
    {
        var result = Execute([
            Thread("yes", [Comment(bot), Comment("codex")]), Thread("resolved", [Comment(bot)], resolved: true),
                Thread("truncated", [Comment(bot)], more: true), Thread("empty", []),
                Thread("human", [Comment(bot), Comment("person", "User")]), Thread("deleted", [Comment(null)]),
                Thread("spoof", [Comment("copilot", "User")]), Thread("other", [Comment("other-bot")])]);
        Assert.Equal(0, result.Code);
        Assert.Equal("Would resolve yes (file.cs)\nDry run: 1 thread(s). Re-run with -Apply to resolve.\n", result.Text);
        Assert.Equal(2, result.Calls.Count);
    }

    [Theory]
    [InlineData("missing", "success", "gpt-6", "claude-sonnet")]
    [InlineData("outsider", "success", "gpt-6", "claude-sonnet")]
    [InlineData("secondmissing", "success", "gpt-6", "claude-sonnet")]
    [InlineData("first", "failure", "gpt-6", "claude-sonnet")]
    [InlineData("second", "pending", "gpt-6", "claude-sonnet")]
    [InlineData("models", "success", "gpt-6", "gpt-5")]
    [InlineData("models", "success", "unknown", "claude-sonnet")]
    [InlineData("models", "success", "gpt-6", "unknown")]
    [InlineData("models", "success", "gpt-6 and claude-sonnet", "claude-sonnet")]
    public void Missing_failed_untrusted_or_overlapping_receipts_refuse_all_writes(string mode, string state, string a, string b)
    {
        object[] statuses = mode == "missing" ? [] : [
            Status("independent-review", mode == "first" ? state : "success", a, mode == "outsider" ? "other" : "danswett"),
                Status(mode == "secondmissing" ? "irrelevant" : "independent-review-2", mode == "second" ? state : "success", b)];
        var result = Execute([Thread("a", [Comment("copilot")])], statuses, apply: true);
        Assert.Equal(1, result.Code); Assert.StartsWith("Refusing to resolve threads on #1 (head): ", result.Text);
        Assert.Equal(2, result.Calls.Count);
    }

    [Fact]
    public void Latest_authorized_status_wins_and_status_pages_are_read()
    {
        var result = Execute([], [Status("independent-review", "failure", "gpt-6"),
                Status("independent-review", "success", "gpt-6"), Status("independent-review-2", "success", "claude-sonnet")]);
        Assert.Equal(1, result.Code);
        Assert.Contains("--paginate", result.Calls[1]);
        Assert.Equal("#1 (head): no unresolved bot-only threads.\n", Execute([]).Text);
        Assert.Equal(0, Execute([], [Status("independent-review", "failure", "gpt-6", "other"),
            new { context = "independent-review", creator = (object?)null }, Status("independent-review", "success", "GPT-6"),
            Status("independent-review-2", "success", "CLAUDE-sonnet")]).Code);
    }

    [Theory]
    [InlineData("slipgates-reviewers[bot]", "Bot", 0)]
    [InlineData("slipgates-reviewers[bot]", "User", 1)]
    [InlineData("slipgates-reviewers", "User", 0)]
    [InlineData("other[bot]", "Bot", 1)]
    public void A_reviewer_App_receipt_counts_under_its_listed_poster_name(string app, string type, int code)
    {
        var rule = Good.Replace("[danswett]", "[danswett, slipgates-reviewers]", StringComparison.Ordinal);
        var result = Execute([], [Status("independent-review", "success", "gpt-6.1-sol", app, type),
            Status("independent-review-2", "success", "claude-sonnet-5.5", app, type)], rule: rule);
        Assert.Equal(code, result.Code);
    }
    [Fact]
    public void Apply_paginates_threads_and_never_retries_a_failed_mutation()
    {
        var result = Execute([Thread("a", [Comment("copilot")])], apply: true, paginate: true);
        Assert.Equal("Resolved a (file.cs)\nResolved a (file.cs)\n", result.Text);
        Assert.Equal(5, result.Calls.Count);
        Assert.Contains("after=next", result.Calls[1]);
        var requests = new List<string[]>();
        Assert.Throws<InvalidOperationException>(() => Execute([Thread("a", [Comment("copilot")])], apply: true, requests: requests,
            answer: a => a.Contains("id=a") ? """{"errors":[{"message":"refused"}]}""" : null));
        Assert.Equal(3, requests.Count);
    }

    [Theory]
    [InlineData("""{"errors":[{"message":"refused"}],"data":{"repository":{"pullRequest":null}}}""", typeof(InvalidOperationException))]
    [InlineData("""{"data":{"repository":{"pullRequest":null}}}""", typeof(ArgumentException))]
    [InlineData("not json", typeof(JsonException))]
    public void Unreadable_or_missing_PR_refuses_before_reading_statuses_or_writing(string response, Type error)
    {
        var requests = new List<string[]>();
        Assert.IsAssignableFrom(error, Record.Exception(() => Execute([], apply: true, answer: _ => response, requests: requests)));
        Assert.Single(requests);
    }
}

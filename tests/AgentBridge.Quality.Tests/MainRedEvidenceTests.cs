using System.Text.Json;
using static AgentBridge.Quality.MainRed;

namespace AgentBridge.Quality.Tests;

public class MainRedEvidenceTests
{
    const string Prefix = "repos/o/r/", Sha = "abcdef0123456789";
    static string RunJson(long id = 100, int attempt = 1, string conclusion = "failure", string status = "completed") =>
        $$$"""{"id":{{{id}}},"run_number":{{{id}}},"run_attempt":{{{attempt}}},"conclusion":"{{{conclusion}}}","head_sha":"{{{Sha}}}","status":"{{{status}}}","path":".github/workflows/ci.yml","event":"push","head_branch":"main","head_repository":{"full_name":"o/r"}}""";
    static string IssueJson(int number, string author = "github-actions", string state = "open", string body = "old") =>
        $$"""{"number":{{number}},"user":{"login":"{{author}}"},"body":"{{body}}","state":"{{state}}","title":"incident"}""";
    static string JobJson(int id, string name, string conclusion = "failure") =>
        $$"""{"id":{{id}},"name":"{{name}}","conclusion":"{{conclusion}}"}""";

    [Fact]
    public void Selection_reads_missing_attempts_once_and_preserves_run_metadata()
    {
        var fake = new Fake();
        fake.Json["actions/runs/100"] = RunJson();
        fake.Json["actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100"] =
            $$"""{"workflow_runs":[{{RunJson(attempt: 4, conclusion: "", status: "in_progress")}}]}""";
        fake.Json["actions/runs/100/attempts/3"] = RunJson(attempt: 3, conclusion: "cancelled");
        fake.Json["actions/runs/100/attempts/2"] = RunJson(attempt: 2, conclusion: "success");
        var reader = new MainRedEvidence(fake, "o/r", TextWriter.Null);
        var trigger = reader.ReadRun(100);
        Assert.Equal(new Run(100, 100, 1, "failure", Sha), trigger);
        var selection = reader.Select(trigger);
        Assert.Equal(new[] { 1, 2 }, selection.Publish.Select(r => r.Attempt));
        Assert.Equal(2, selection.Recovery!.Attempt);
        Assert.Equal(new[] { "actions/runs/100", "actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100",
            "actions/runs/100/attempts/3", "actions/runs/100/attempts/2" }, fake.Calls);
        fake.Json["actions/runs/100/attempts/2"] = RunJson(101, 2);
        Assert.Throws<InvalidOperationException>(() => reader.ReadRun(100, 2));
        fake.Json["actions/runs/100/attempts/2"] = RunJson(100, 1);
        Assert.Throws<InvalidOperationException>(() => reader.ReadRun(100, 2));
        fake.Json["actions/runs/100"] = RunJson(101);
        Assert.Throws<InvalidOperationException>(() => reader.ReadRun(100));
        Assert.Throws<ArgumentException>(() => new MainRedEvidence(fake, "bad\nrepo", TextWriter.Null));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadRun(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadRun(100, 0));
    }

    [Theory]
    [InlineData("pwa-e2e", "quality-gate", false)]
    [InlineData("app-installer (win-x64)", "app-gate", true)]
    [InlineData("app-installer (win-x64)", "quality-gate", false)]
    public void Gather_pages_incident_comments_and_jobs_and_feeds_existing_evaluator(string job, string gate, bool postOnly)
    {
        var fake = new Fake();
        fake.Json["issues?labels=main-red&state=all&per_page=100"] =
            "[" + IssueJson(9, state: "closed") + "," + IssueJson(10) + "," + IssueJson(11, "stranger") + "]";
        fake.Json["issues/10/comments?per_page=100&page=1"] = "[" + string.Join(",", Enumerable.Repeat(
            """{"user":{"login":"stranger"},"body":"untrusted","created_at":"2026-11-20T12:00:00Z"}""", 100)) + "]";
        fake.Json["issues/10/comments?per_page=100&page=2"] =
            """[{"user":{"login":"github-actions"},"body":"older entry","created_at":"2026-11-20T12:00:01Z"}]""";
        fake.Json["actions/runs/100/attempts/1/jobs?per_page=100&page=1"] =
            """{"jobs":[""" + string.Join(",", Enumerable.Range(1, 100).Select(i => JobJson(i, "ok", "success"))) + "]}";
        fake.Json["actions/runs/100/attempts/1/jobs?per_page=100&page=2"] =
            $$"""{"jobs":[{{JobJson(101, job)}},{{JobJson(102, gate, "timed_out")}}]}""";
        fake.Logs["actions/jobs/101/logs"] = "\x1b[31m2026-11-20T12:00:00Z  Failed A.B.C.Method(args) [1 ms]\x1b[0m\n" +
            "  1) [webkit] \u203a path/login.spec.mjs:43:1 \u203a title\n  Failed A.B.C.Method [2 ms]";
        fake.Logs["actions/jobs/102/logs"] = "Build FAILED.";
        var path = Path.Combine(Path.GetTempPath(), $"main-red-{Guid.NewGuid():N}.yml");
        try
        {
            File.WriteAllText(path, "suites:\n  - id: pwa\n    tier_jobs: [pwa-e2e, 'probe, light', 'app-installer (win-x64)']\n    tier: post-merge\n" +
                "  - id: blocking\n    tier_jobs: [product]\n    tier: blocking\nother:\n    tier_jobs: [wrong]");
            var evidence = new MainRedEvidence(fake, "o/r", TextWriter.Null).Gather(new(100, 100, 1, "failure", Sha), null, path);
            Assert.Equal(3, evidence.Issues!.Count);
            Assert.Equal(101, evidence.Comments!.Count);
            Assert.Equal(DateTimeOffset.Parse("2026-11-20T12:00:01Z"), evidence.Comments[^1].CreatedAt);
            Assert.Equal(new[] { "A.B.C.Method", "path/login.spec.mjs:43" }, evidence.Jobs![0].Tests);
            Assert.Equal(new[] { "pwa-e2e", "probe, light", "app-installer (win-x64)" }, Assert.Single(evidence.Tiers!).TierJobs);
            Assert.Equal(2, evidence.Jobs.Count);
            var plan = Evaluate(new(100, 100, 1, "failure", Sha), "o/r", null, evidence);
            Assert.Equal(Step.Comment, plan.Step);
            Assert.Equal(10, plan.Issue!.Number);
            Assert.Contains(postOnly ? "post-merge tier only" : "CI failing", plan.Title);
            Assert.Contains($"Job (post-merge-tier): {job}\n  A.B.C.Method\n  path/login.spec.mjs:43", plan.Body);
            Assert.Contains($"Job: {gate}\n  no test name was found", plan.Body);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Unreadable_logs_are_explicit_and_overlong_names_remain_raw_until_formatting()
    {
        var fake = new Fake();
        fake.Json["issues?labels=main-red&state=all&per_page=100"] = "[]";
        fake.Json["actions/runs/100/attempts/1/jobs?per_page=100&page=1"] =
            $$"""{"jobs":[{{JobJson(1, "pwa-e2e")}},{{JobJson(2, "pwa-e2e")}},{{JobJson(3, "other")}}]}""";
        var longName = "A.B." + new string('C', 400);
        fake.Logs["actions/jobs/2/logs"] = "  Failed " + longName + " [1 ms]";
        fake.Logs["actions/jobs/3/logs"] = "  Failed A.B.C [1 ms]\n\x1b[?25l";
        using var warnings = new StringWriter();
        var evidence = new MainRedEvidence(fake, "o/r", warnings).Gather(new(100, 100, 1, "failure", Sha), null, "missing-catalog");
        Assert.False(evidence.Jobs![0].LogReadable);
        Assert.Empty(evidence.Jobs[0].Tests);
        Assert.Equal(longName, Assert.Single(evidence.Jobs[1].Tests));
        Assert.True(evidence.Jobs[2].LogReadable);
        Assert.Empty(evidence.Jobs[2].Tests);
        Assert.Empty(evidence.Tiers!);
        var body = Evaluate(new(100, 100, 1, "failure", Sha), "o/r", null, evidence).Body!;
        Assert.Contains("log was unreadable", body);
        Assert.Contains(longName[..300] + " [truncated]", body);
        Assert.DoesNotContain(longName, body);
        Assert.Contains("log was unreadable", warnings.ToString());
        Assert.DoesNotContain("private error", warnings.ToString());
        Assert.Contains("catalog", warnings.ToString());
    }

    [Fact]
    public void Green_and_duplicate_entries_do_not_read_jobs_or_catalog_and_read_errors_propagate()
    {
        var fake = new Fake();
        fake.Json["issues?labels=main-red&state=open&per_page=100"] = "[]";
        var reader = new MainRedEvidence(fake, "o/r", TextWriter.Null);
        Assert.Null(reader.Gather(new(100, 100, 1, "success", Sha), null, "unused").Jobs);
        Assert.Single(fake.Calls);
        fake.Json["issues?labels=main-red&state=all&per_page=100"] =
            "[" + IssueJson(1, body: "main-red: run=100 attempt=1 sha=abcdef01") + "]";
        fake.Json["issues/1/comments?per_page=100&page=1"] = "[]";
        Assert.Null(reader.Gather(new(100, 100, 1, "failure", Sha), null, "unused").Jobs);
        fake.Json.Clear();
        Assert.Throws<InvalidOperationException>(() => reader.Gather(new(100, 100, 1, "failure", Sha), null, "unused"));
        fake.Json["issues?labels=main-red&state=all&per_page=100"] = "{";
        Assert.ThrowsAny<JsonException>(() => reader.Gather(new(100, 100, 1, "failure", Sha), null, "unused"));
        Assert.Throws<InvalidOperationException>(() => reader.Jobs(new(100, 100, 1, "failure", Sha)));
        fake.Json["issues/1/comments?per_page=100&page=1"] = """[{"user":null,"body":"deleted author","created_at":"invalid"}]""";
        Assert.Throws<FormatException>(() => reader.Comments(1));
    }

    [Fact]
    public void Flaky_coverage_distinguishes_empty_unreadable_full_and_pull_requests()
    {
        var fake = new Fake();
        using var warnings = new StringWriter();
        var reader = new MainRedEvidence(fake, "o/r", warnings);
        const string key = "issues?labels=flaky&state=open&per_page=100";
        Assert.Null(reader.FlakyIssues());
        fake.Json[key] = "{";
        Assert.Null(reader.FlakyIssues());
        fake.Json[key] = "[]";
        Assert.Empty(reader.FlakyIssues()!);
        fake.Json[key] = "[" + IssueJson(7, "danswett") + "," + IssueJson(8)[..^1] + ",\"pull_request\":{}}]";
        Assert.Equal(7, Assert.Single(reader.FlakyIssues()!).Number);
        fake.Json[key] = "[" + string.Join(",", Enumerable.Repeat(IssueJson(7), 100)) + "]";
        Assert.Null(reader.FlakyIssues());
        fake.Json[key] = "[" + string.Join(",", Enumerable.Repeat(IssueJson(7), 99)) + "," + IssueJson(8)[..^1] + ",\"pull_request\":{}}]";
        Assert.Null(reader.FlakyIssues());
        Assert.Contains("coverage", warnings.ToString());
        Assert.DoesNotContain("private error", warnings.ToString());
    }

    [Fact]
    public void Catalog_boundaries_never_split_quoted_commas_or_reuse_another_suites_names()
    {
        var path = Path.Combine(Path.GetTempPath(), $"main-red-{Guid.NewGuid():N}.yml");
        try
        {
            File.WriteAllText(path, "suites:\n  - id: one\n    TIER: POST-MERGE # allowed\n    tier_jobs: [\"probe, light\", PWA, PWA]\n" +
                "  - id: two\n    tier: post-merge\n  - id: three\n    tier_jobs: [blocking]\nnext:\n    tier: post-merge");
            var tiers = new MainRedEvidence(new Fake(), "o/r", TextWriter.Null).Tiers(path);
            Assert.Equal(new[] { "probe, light", "PWA" }, Assert.Single(tiers).TierJobs);
            Assert.DoesNotContain("probe", tiers[0].TierJobs);
            Assert.DoesNotContain("pwa", tiers[0].TierJobs);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Legacy_entry_family_and_safe_text_helpers_keep_exact_boundaries()
    {
        Assert.Equal("login.spec.mjs", MainRedEvidence.TestFamily("path/login.spec.mjs:43"));
        Assert.Equal("Class", MainRedEvidence.TestFamily("A.Class.Method"));
        Assert.Null(MainRedEvidence.TestFamily("A.Class.Method:bad"));
        Assert.Null(MainRedEvidence.TestFamily("Method"));
        var body = "ignored\n```\nJob: product\n  A.B.C\n  log was unreadable\nJob (post-merge-tier): pwa\n  a.spec.mjs:1\n  no test name was found\n```\n  outside";
        Assert.Equal(new[] { "A.B.C", "a.spec.mjs:1" }, MainRedEvidence.EntryTests(body).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { body, "comment" }, MainRedEvidence.EntryBodies(new(1, "bot", body), [new("bot", ""), new("bot", "comment")]));
        Assert.Equal("&#91;at&#93;x '/&#91;a&#93;&#38;", MainRedEvidence.SafeText("@x `|\n[a]&"));
        Assert.Equal("abc [truncated]", MainRedEvidence.SafeText("abcdef", 3));
        var markup = MainRedEvidence.SafeText("![x](https://example.test/a_b)<img>*x*~x~\\&");
        Assert.DoesNotMatch(@"[\\\[\]()*_!<>~]", markup);
        Assert.Contains("&#38;", markup);
        Assert.Contains("&#91;", markup);
    }

    sealed class Fake : IGitHub
    {
        internal readonly Dictionary<string, string> Json = [], Logs = [];
        internal readonly List<string> Calls = [];
        string Key(string path) { Assert.StartsWith(Prefix, path); var key = path[Prefix.Length..]; Calls.Add(key); return key; }
        public JsonDocument Rest(string path) => JsonDocument.Parse(Json.TryGetValue(Key(path), out var value) ? value :
            throw new InvalidOperationException("private error"));
        public string RestText(string path) => Logs.TryGetValue(Key(path), out var value) ? value :
            throw new InvalidOperationException("private error");
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) => throw new NotSupportedException();
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl) =>
            throw new Xunit.Sdk.XunitException("Read-only evidence must never write.");
    }
}

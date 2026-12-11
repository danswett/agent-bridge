using System.Text.Json;
using static AgentBridge.Quality.MainRed;
namespace AgentBridge.Quality.Tests;
public class MainRedCommandTests
{
    [Fact]
    public void Registered_command_explains_its_inputs_and_write_free_dry_run()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["main-red", "--help"], output));
        Assert.Contains("--run-id N", output.ToString());
        Assert.Contains("--dry-run", output.ToString());
    }
    [Theory]
    [InlineData("unknown flag: --allow-escape-sequences")] [InlineData("unexpected EOF")]
    public void Opens_the_incident_with_legacy_text_and_renames_a_blocking_recurrence(string readFailure)
    {
        var fake = new Fake { ReadFailure = readFailure };
        fake.Run();
        Assert.Equal(2, fake.ReadFailures);
        Assert.Equal(new[] { "label create", "issue create" }, fake.Writes.Select(a => a[0] + " " + a[1]));
        var body = fake.Field(fake.Writes[^1], "--body");
        Assert.Equal("main-red: run=100 attempt=1 sha=abcdef01\nCI on main: https://github.com/o/r/actions/runs/100\n\n```\n" +
            "Job: product\n  no test name was found\n```\n\nclassification (#2558): INFRA 1\n\n" +
            "| job | test | verdict | evidence |\n|---|---|---|---|\n| product | - | INFRA | no test failed in its log &#40;build, timeout or runner&#41; |", body);
        fake = new Fake { Incident = new(9, "github-actions", "old", Title: "Main red, post-merge tier only (old)") };
        fake.Run();
        Assert.Equal(new[] { "issue edit", "issue comment" }, fake.Writes.Select(a => a[0] + " " + a[1]));
        fake = new Fake { Attempt = 2, Log = "  Failed A.B.Test [1 ms]", ReadFailure = readFailure,
            Incident = new(9, "github-actions", "main-red: run=100 attempt=1 sha=abcdef01\n```\nJob: product\n  A.B.Test\n```", "CLOSED") };
        fake.Run();
        Assert.Contains("FLAKE-REPEATED", fake.Field(fake.Writes[^1], "--body"));
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Recovery_comments_once_and_retries_a_failed_close(bool recorded)
    {
        var fake = new Fake { Conclusion = "success", Attempt = 2,
            Incident = new(9, "github-actions", "main-red: run=100 attempt=1 sha=abcdef01\n```\nJob: product\n  A.B.Test\n```") };
        fake.Comments = recorded ? [new("github-actions", "main-red: green again, run=100 attempt=2, sha=abcdef01")] : [];
        fake.Run();
        Assert.Equal(recorded ? 1 : 2, fake.Writes.Count);
        Assert.Equal("close", fake.Writes[^1][1]);
        if (!recorded) Assert.Contains("flake confirmed, passed on retry: A.B.Test", fake.Field(fake.Writes[0], "--body"));
        Assert.DoesNotContain(fake.Reads, p => p.Contains("/jobs", StringComparison.Ordinal));
    }
    [Theory]
    [InlineData("on", true, true)] [InlineData("off", true, false)] [InlineData("ON", true, false)] [InlineData("on", false, false)]
    public void Stores_intent_before_the_guarded_generator_and_completion(string flag, bool exists, bool requested)
    {
        var fake = Repeated();
        fake.Run(flag: flag, exists: exists);
        Assert.Equal(requested ? 1 : 0, fake.Requests);
        Assert.Contains("quarantine-request: test=A.B.Test", fake.Field(fake.Writes[0], "--body"));
        Assert.Equal(requested ? 2 : 1, fake.Writes.Count);
        if (requested) Assert.Equal("quarantine-completed: test=A.B.Test run=100 attempt=2", fake.Field(fake.Writes[^1], "--body"));
        fake = Repeated(); fake.FailWrite = true;
        Assert.Throws<InvalidOperationException>(() => fake.Run(flag: "on", exists: true));
        Assert.Equal(1, fake.FailedWrites);
        Assert.Equal(0, fake.Requests);
        fake = Repeated(); fake.GeneratorResult = false;
        fake.Run(flag: "on", exists: true);
        Assert.Single(fake.Writes);
    }
    [Theory]
    [InlineData("failure", false)] [InlineData("failure", true)] [InlineData("success", true)]
    public void Dry_run_never_writes_issues_summary_or_quarantine(string conclusion, bool existing)
    {
        var fake = existing ? Repeated() : new Fake();
        fake.Conclusion = conclusion;
        var summary = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".md");
        fake.Run(dry: true, flag: "on", exists: true, summary: summary);
        Assert.Empty(fake.Writes); Assert.Equal(0, fake.Requests); Assert.False(File.Exists(summary));
        Assert.Contains("dry run", fake.Output.ToString());
    }
    [Fact]
    public void Replayed_entries_and_bad_inputs_make_no_effects()
    {
        var fake = new Fake { Incident = new(9, "github-actions", "main-red: run=100 attempt=1 sha=abcdef01") };
        fake.Run(); Assert.Empty(fake.Writes);
        foreach (var args in new string[][] { [], ["--run-id", "0"], ["--run-id", "1", "--repository", "bad\nrepo"],
            ["--run-id", "1", "--run-id", "2"], ["--wat"] })
            Assert.Throws<ArgumentException>(() => MainRedCommand.Run(args, TextWriter.Null, fake.Execute, (_, _, _) => false));
    }
    [Fact]
    public void Completed_event_keeps_red_evidence_before_a_newer_retry_recovery()
    {
        var fake = new Fake { Attempt = 2, Conclusion = "success", Log = "  Failed A.NewTests.Method [1 ms]", Flaky = "[]" };
        var completedEvent = "{\"workflow_run\":" + fake.RunJson().Replace("\"run_attempt\":2", "\"run_attempt\":1").Replace("\"success\"", "\"failure\"") + "}";
        fake.Run(eventJson: completedEvent);
        Assert.Contains("suspects: no green main", fake.Field(fake.Writes[1], "--body"));
        Assert.Equal("close", fake.Writes[^1][1]);
        Assert.Single(fake.Reads, p => p.StartsWith("actions/workflows/", StringComparison.Ordinal));
        Assert.DoesNotContain("actions/runs/100", fake.Reads);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Large_classification_replaces_partial_comments_before_committing_the_entry(bool existing)
    {
        var fake = new Fake { Incident = existing ? new(9, "github-actions", "old") : null, Comments = [
            new("github-actions", "classification continuation: run=100 attempt=1 part=2\nstale", Id: 12)],
            Log = string.Join("\n", Enumerable.Range(1, 800).Select(n => $"  Failed A.B.Test{n}\u00e9 [1 ms]")) };
        fake.Run();
        if (existing) Assert.Equal(new[] { "api", "-X", "DELETE", "repos/o/r/issues/comments/12" }, fake.Writes[0]);
        var bodies = fake.Writes.Where(a => a.Contains("--body")).Select(a => fake.Field(a, "--body")).ToArray();
        Assert.True(bodies.Length > 1);
        Assert.All(bodies, b => Assert.True(System.Text.Encoding.UTF8.GetByteCount(b) < 60000));
        Assert.Contains("Test800\u00e9", string.Join('\n', bodies));
        Assert.StartsWith("classification continuation:", bodies[0]);
        Assert.StartsWith("main-red: run=100 attempt=1", bodies[^1]);
    }
    [Fact]
    public void New_failures_rank_suspects_from_one_batched_pull_file_read()
    {
        var fake = new Fake { Log = "  Failed A.NewTests.Method [1 ms]", Flaky = "[]" };
        var green = fake.RunJson().Replace(":100", ":99").Replace("\"failure\"", "\"success\"").Replace("abcdef0123456789", "1111111123456789");
        fake.Answers["actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100"] = "{\"workflow_runs\":[" + fake.RunJson() + "," + green + "]}";
        fake.Answers["compare/1111111123456789...abcdef0123456789"] = """{"total_commits":1,"commits":[{"sha":"abcdef0123456789","commit":{"message":"fix @mention\nbody"}}]}""";
        fake.Answers["graphql"] = """{"data":{"repository":{"c0":{"associatedPullRequests":{"nodes":[{"number":5,"files":{"nodes":[{"path":"tests/NewTests.cs"}],"pageInfo":{"hasNextPage":false}}}]}}}}}""";
        fake.Run();
        Assert.Contains("classification (#2558): NEW 1", fake.Field(fake.Writes[^1], "--body"));
        Assert.Contains("- abcdef01 #5 fix &#91;at&#93;mention (touches NewTests)", fake.Field(fake.Writes[^1], "--body"));
        Assert.Single(fake.Reads, p => p == "graphql");
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void A_failed_continuation_commits_no_entry_and_retries_reuse_or_replace_partials(bool existing)
    {
        var fake = new Fake { Incident = existing ? new(9, "github-actions", "old") : null, Flaky = "[]", FailBody = b => b.Contains("part=3", StringComparison.Ordinal),
            Log = string.Join("\n", Enumerable.Range(1, 240).Select(n => $"  Failed A.B.C.Test{n:D3}{new string('\u754c', 160)} [1 s]")) };
        string[] Published() => [.. new[] { fake.Incident?.Body }.OfType<string>(), .. fake.Comments.Select(c => c.Body)];
        Assert.StartsWith("gh issue failed", Assert.Throws<InvalidOperationException>(() => fake.Run()).Message);
        Assert.DoesNotContain(Published(), b => b.StartsWith("main-red: ", StringComparison.Ordinal));
        var writes = fake.Writes.Count;
        Assert.Throws<InvalidOperationException>(() => fake.Run());
        Assert.Equal(writes, fake.Writes.Count);
        fake.Comments = [.. fake.Comments, new("github-actions", "classification continuation: run=100 attempt=1 part=99\n| p | A.B.C.Test999 | NEW | obsolete |", Id: 99)];
        fake.Flaky = """[{"number":70,"user":{"login":"danswett"},"body":"","state":"open","title":"Flaky: A.B.C.Other"}]"""; fake.FailBody = null;
        fake.Run();
        Assert.Contains(fake.Writes, w => w[^1] == "repos/o/r/issues/comments/99");
        var published = Published();
        Assert.All(published, b => Assert.True(System.Text.Encoding.UTF8.GetByteCount(b) <= 60000));
        Assert.Equal(240, System.Text.RegularExpressions.Regex.Matches(string.Join('\n', published), @"(?m)^\| product \| A\.B\.C\.Test\d+").Count);
        Assert.DoesNotContain("| NEW |", string.Join('\n', published));
        Assert.Single(published, b => b.StartsWith("main-red: ", StringComparison.Ordinal));
        Assert.StartsWith("main-red: ", fake.Comments[^1].Body);
    }
    [Theory]
    [InlineData(false, false)] [InlineData(true, false)] [InlineData(true, true)]
    public void A_delayed_red_ranks_from_the_preceding_green_and_an_unreadable_baseline_stays_advisory(bool unreadable, bool knownFlake)
    {
        var fake = new Fake { Attempt = 2, Conclusion = "success", Log = "  Failed A.NewTests.Method [1 ms]",
            Flaky = knownFlake ? """[{"number":41,"user":{"login":"danswett"},"body":"","state":"open","title":"Flaky: A.NewTests.Method"}]""" : "[]" };
        var older = fake.RunJson().Replace(":100", ":99").Replace("\"run_attempt\":2", unreadable ? "\"run_attempt\":2" : "\"run_attempt\":1")
            .Replace("\"success\"", unreadable ? "\"failure\"" : "\"success\"").Replace("abcdef0123456789", "9999999999999999");
        fake.Answers["actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100"] = "{\"workflow_runs\":[" + fake.RunJson() + "," + older + "]}";
        fake.Answers["compare/9999999999999999...abcdef0123456789"] = """{"total_commits":1,"commits":[{"sha":"d4d4d4d4d4","commit":{"message":"Change C"}}]}""";
        fake.Answers["graphql"] = """{"data":{"repository":{"c0":{"associatedPullRequests":{"nodes":[]}}}}}""";
        var summary = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".md");
        try
        {
            fake.Run(summary: summary, eventJson: "{\"workflow_run\":" + fake.RunJson().Replace("\"run_attempt\":2", "\"run_attempt\":1").Replace("\"success\"", "\"failure\"") + "}");
            Assert.EndsWith(knownFlake ? "| A.NewTests.Method | FLAKE | #41 exact |" : unreadable ? "\n\nsuspects: unavailable (green baseline unreadable)"
                : "\n\nsuspects since green 99999999 (1 commit(s)):\n- d4d4d4d4 Change C", fake.Field(fake.Writes[1], "--body"));
            Assert.Equal("close", fake.Writes[^1][1]);
            Assert.StartsWith($"### Main red: run 100 attempt 1\n\nclassification (#2558): {(knownFlake ? "FLAKE" : "NEW")} 1\n", File.ReadAllText(summary));
        }
        finally { File.Delete(summary); }
    }
    [Theory]
    [InlineData("quality-gate", null, false)]
    [InlineData("quality-gate", null, true)]
    [InlineData("quality-gate", "pwa-e2e", false)]
    [InlineData("quality-gate", "app (win-x64)", true)]
    [InlineData("app-gate", null, true)]
    [InlineData("app-gate", "product", false)]
    [InlineData("product-complete", null, true)]
    [InlineData("product-complete", "product-other", false)]
    public void Unexplained_gate_failures_remain_infrastructure(string gate, string? input, bool unreadable)
    {
        var fake = FailedGate(gate, input, unreadable);
        fake.Run();
        var body = fake.Field(fake.Writes[^1], "--body");
        Assert.Contains("classification (#2558): " + (input is null ? "" : "FLAKE 1, ") + "INFRA 1", body);
        Assert.Contains($"| {gate} | - | INFRA |", body);
        Assert.DoesNotContain("AGGREGATE", body);
    }
    [Theory]
    [InlineData("quality-gate", "plan", true)]
    [InlineData("quality-gate", "runner-pool", true)]
    [InlineData("quality-gate", "product", true)]
    [InlineData("quality-gate", "product (windows-latest, 2/4)", true)]
    [InlineData("quality-gate", "product-complete", true)]
    [InlineData("quality-gate", "ha-integration", true)]
    [InlineData("quality-gate", "light", true)]
    [InlineData("app-gate", "app-pack", true)]
    [InlineData("app-gate", "app-pack (win-x64)", true)]
    [InlineData("app-gate", "app", true)]
    [InlineData("app-gate", "app (win-x64)", true)]
    [InlineData("app-gate", "app-installer", true)]
    [InlineData("app-gate", "app-installer (win-x64)", true)]
    [InlineData("product-complete", "product", true)]
    [InlineData("product-complete", "product (windows-latest, 2/4)", true)]
    [InlineData("quality-gate", "product", false)]
    [InlineData("app-gate", "app", false)]
    [InlineData("product-complete", "product", false)]
    public void Gate_echoes_do_not_invent_infrastructure_failures(string gate, string input, bool unreadable)
    {
        var fake = FailedGate(gate, input, unreadable);
        fake.Run();
        var body = fake.Field(fake.Writes[^1], "--body");
        Assert.Contains("classification (#2558): AGGREGATE 1, FLAKE 1", body);
        Assert.Contains($"| {gate} | - | AGGREGATE | sums the other jobs |", body);
        Assert.DoesNotContain("INFRA", body);
    }
    static Fake FailedGate(string gate, string? input, bool unreadable)
    {
        var fake = new Fake { FailedJobs = input is null ? [gate] : [gate, input],
            FirstLogUnreadable = unreadable, Log = "  Failed A.B.Test [1 ms]" };
        fake.Answers["actions/jobs/1/logs"] = "Build FAILED.";
        return fake;
    }
    static Fake Repeated() => new() { Attempt = 2, PostMerge = true, Log = "  Failed A.B.Test [1 ms]",
        Incident = new(9, "github-actions", "main-red: run=100 attempt=1 sha=abcdef01\n```\nJob (post-merge-tier): pwa\n  A.B.Test\n```") };
    sealed class Fake
    {
        internal Issue? Incident;
        internal Comment[] Comments = [];
        internal string Conclusion = "failure", Log = "Build FAILED.", Flaky = """[{"number":7,"user":{"login":"github-actions"},"body":"A.B.Test","state":"open","title":"flake"}]""";
        internal int Attempt = 1, Requests, ReadFailures, FailedWrites;
        internal string? ReadFailure;
        internal bool PostMerge, FailWrite, FirstLogUnreadable, GeneratorResult = true;
        internal string[]? FailedJobs;
        internal Func<string, bool>? FailBody;
        internal readonly List<string[]> Writes = [];
        internal readonly List<string> BodyFiles = [], Reads = [];
        internal readonly Dictionary<string, string> Answers = [];
        internal readonly StringWriter Output = new();
        internal string Field(string[] args, string name) => args[Array.IndexOf(args, name) + 1];
        internal string RunJson() => $$$"""{"id":100,"run_number":100,"run_attempt":{{{Attempt}}},"conclusion":"{{{Conclusion}}}","head_sha":"abcdef0123456789","status":"completed","path":".github/workflows/ci.yml","event":"push","head_branch":"main","head_repository":{"full_name":"o/r"}}""";
        internal (int Exit, string Out, string Err) Execute(IReadOnlyList<string> args)
        {
            Assert.True(args.Sum(a => a.Length + 3) < 32767, "Mutation exceeded the Windows command-line limit.");
            var file = args.ToList().IndexOf("--body-file");
            if (file >= 0) {
                BodyFiles.Add(args[file + 1]);
                args = [.. args.Take(file), "--body", File.ReadAllText(args[file + 1]), .. args.Skip(file + 2)];
            }
            if (FailWrite && (args[0] != "api" || args.Contains("-X")) || FailBody is not null && args.Contains("--body") && FailBody(Field([.. args], "--body")))
            { FailedWrites++; return (1, "", "unexpected EOF"); }
            if (FirstLogUnreadable && args.Contains("repos/o/r/actions/jobs/1/logs")) return (1, "", "log unavailable");
            if (ReadFailure is not null && args.Contains(ReadFailure == "unexpected EOF" ? "repos/o/r/actions/runs/100" : "repos/o/r/actions/jobs/1/logs") && ReadFailures++ == 0)
                return (1, "", ReadFailure);
            return (0, Gh(args), "");
        }
        internal string Gh(IReadOnlyList<string> args)
        {
            if (args[0] != "api" || args.Contains("-X"))
            {
                Writes.Add(args.ToArray());
                if (args[0] == "issue" && args[1] == "create") Incident = new(9, "github-actions", Field(args.ToArray(), "--body"), Title: Field(args.ToArray(), "--title"));
                if (args[0] == "issue" && args[1] == "edit" && args.Contains("--body")) Incident = Incident! with { Body = Field(args.ToArray(), "--body") };
                if (args[0] == "issue" && args[1] == "comment") Comments = [.. Comments, new("github-actions", Field(args.ToArray(), "--body"), Id: 50 + Comments.Length)];
                if (args.Contains("DELETE")) Comments = [.. Comments.Where(c => args[^1] != $"repos/o/r/issues/comments/{c.Id}")];
                return args[1] == "create" && args[0] == "issue" ? "https://github.com/o/r/issues/9\n" : "";
            }
            var path = args[1] == "graphql" ? "graphql" : args.First(a => a.StartsWith("repos/", StringComparison.Ordinal))["repos/o/r/".Length..];
            Reads.Add(path);
            if (Answers.TryGetValue(path, out var answer)) return answer;
            return path switch
            {
                "actions/runs/100" => RunJson(),
                "actions/runs/100/attempts/1" => RunJson().Replace($"\"run_attempt\":{Attempt}", "\"run_attempt\":1").Replace("\"success\"", "\"failure\""),
                "actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100" => "{\"workflow_runs\":[" + RunJson() + "]}",
                "issues?labels=main-red&state=all&per_page=100" or "issues?labels=main-red&state=open&per_page=100" => JsonSerializer.Serialize(Incident is null ? [] :
                    new[] { new { number = Incident.Number, user = new { login = Incident.Author }, body = Incident.Body, state = Incident.State, title = Incident.Title } }),
                "issues/9/comments?per_page=100&page=1" => JsonSerializer.Serialize(Comments.Select(c => new { id = c.Id, user = new { login = c.Author }, body = c.Body, created_at = "2026-11-20T12:00:00Z" })),
                var p when p.EndsWith("/jobs?per_page=100&page=1", StringComparison.Ordinal) => JsonSerializer.Serialize(new {
                    jobs = (FailedJobs ?? [PostMerge ? "pwa" : "product"]).Select((name, index) => new { id = index + 1, name, conclusion = "failure" }) }),
                var p when p.StartsWith("actions/jobs/", StringComparison.Ordinal) && p.EndsWith("/logs", StringComparison.Ordinal) => Log,
                "issues?labels=flaky&state=open&per_page=100" => Flaky,
                _ => throw new InvalidOperationException("Unexpected fake read: " + path)
            };
        }
        internal void Run(bool dry = false, string? flag = null, bool exists = false, string? summary = null, string? eventJson = null)
        {
            var catalog = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".yml");
            try
            {
                File.WriteAllText(catalog, "suites:\n  - id: pwa\n    tier: post-merge\n    tier_jobs: [pwa]");
                MainRedCommand.Run(["--run-id", "100", "--repository", "o/r", .. dry ? new[] { "--dry-run" } : []], Output, Execute,
                    (_, _, _) => { Assert.NotEmpty(Writes); Requests++; return GeneratorResult; }, flag, exists, catalog, summary, eventJson);
            }
            finally { File.Delete(catalog); Assert.All(BodyFiles, path => Assert.False(File.Exists(path))); }
        }
    }
}

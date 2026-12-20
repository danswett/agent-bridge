using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace AgentBridge.Quality.Tests;

public sealed class RerunKnownFlakesTests
{
    static readonly OpenIssue[] Issues = [
        new(1, "flaky: A.B.C.Method", "", [], "danswett"),
        new(2, "flaky: file.spec.mjs:430", "", [], "app/github-actions"),
        new(3, "flaky: X.Y.Z", "", [], "stranger"),
        new(4, "flaky: reduced-motion.spec.mjs:20 and e2e/deep.spec.mjs:7", "", [], "danswett")];

    [Fact]
    public void Missing_time_zone_keeps_a_UTC_timestamp_instead_of_losing_issue_comments()
    {
        var utc = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal("2026-11-09 12:00 UTC", RerunKnownFlakesCommand.Pacific(utc, "missing-zone"));
    }

    [Fact]
    public void Log_parser_finds_distinct_dotnet_and_Playwright_failures_not_summary_or_build_errors()
    {
        var log = "2026-11-09T05:00:00.0000000Z   Failed AgentBridge.Transport.Tests.ChannelTests.Revalidation_waits(outbound: True) [1 s]\n" +
            "2026-11-09T05:00:01.0000000Z   Failed AgentBridge.Core.Tests.Thing.Other [5 ms]\n" +
            "2026-11-09T05:00:02.0000000Z Failed!  - Failed:     2, Passed:    10, Skipped:     0\n" +
            "2026-11-09T05:00:03.0000000Z   Failed to load the dll\n  1) [webkit] › history.spec.mjs:43:1 › it works";
        Assert.Equal(["AgentBridge.Core.Tests.Thing.Other", "AgentBridge.Transport.Tests.ChannelTests.Revalidation_waits", "history.spec.mjs:43"],
            RerunKnownFlakesCommand.FailedTests(log + "\n" + log));
        Assert.Empty(RerunKnownFlakesCommand.FailedTests("Build FAILED. error CS1002"));
        Assert.Empty(RerunKnownFlakesCommand.FailedTests("  failed A.B.C.Method [1 s]"));
        Assert.Equal(["A.B.C", "a.b.c"], RerunKnownFlakesCommand.FailedTests("  Failed A.B.C [1 s]\n  Failed a.b.c [1 s]"));
    }

    [Theory]
    [InlineData("A.B.C.Method", 1)] [InlineData("a.b.c.method", 1)] [InlineData("A.B.C", null)] [InlineData("A.B.C.Method.More", null)]
    [InlineData("file.spec.mjs:43", null)] [InlineData("motion.spec.mjs:20", null)] [InlineData("deep.spec.mjs:7", null)]
    [InlineData("reduced-motion.spec.mjs:20", 4)] [InlineData("file.spec.mjs:430", 2)] [InlineData("X.Y.Z", null)]
    public void Only_standalone_names_in_trusted_issues_count(string test, int? issue) =>
        Assert.Equal(issue, RerunKnownFlakesCommand.FindIssue(test, Issues)?.Number);

    [Theory]
    [InlineData("github-actions")] [InlineData("github-actions[bot]")] [InlineData("app/github-actions")] [InlineData("danswett")]
    [InlineData("APP/GitHub-Actions")] [InlineData("GitHub-Actions[bot]")]
    public void Each_legacy_trusted_author_and_a_body_match_are_preserved(string author) =>
        Assert.NotNull(RerunKnownFlakesCommand.FindIssue("A.B.C.Method", [new(1, "", "`A.B.C.Method`", [], author)]));

    // The hunt's own form, and texts that path-qualify, hyphenate, extend, bracket or nest a name.
    static readonly OpenIssue[] Hunted = [
        new(10, "Flaky on ubuntu-latest: HomeAssistant.Tests LaunchTests.Grace",
            "<!-- flake-hunt: flaky AgentBridge.HomeAssistant.Tests LaunchTests.Grace -->\n- **Test:** `LaunchTests.Grace`", [], "app/github-actions"),
        new(11, "flaky", "see src/Ns.Cls.Path and x-Ns.Cls.Dash, Ns.Cls.Longer.More, Ns.Cls.Word2, Ns.Cls.Slash/x", [], "danswett"),
        new(12, "flaky (Ns.Cls.Paren) [Ns.Cls.Bracket]", "Outer+Inner.Nested; --Ns.Cls.Option ns.cls.case", [], "github-actions"),
        new(13, "flaky: Ns.Cls.Untrusted", "", [], "stranger")];

    [Theory]
    [InlineData("LaunchTests.Grace", 10)] [InlineData("AgentBridge.HomeAssistant.Tests.LaunchTests.Grace", null)]
    [InlineData("Ns.Cls.Path", null)] [InlineData("Cls.Path", null)] [InlineData("Ns.Cls.Dash", null)] [InlineData("Ns.Cls.Longer", null)]
    [InlineData("Ns.Cls.Word", null)] [InlineData("Ns.Cls.Slash", null)] [InlineData("Ns.Cls.Paren", 12)] [InlineData("Ns.Cls.Bracket", 12)]
    [InlineData("Outer+Inner.Nested", 12)] [InlineData("Inner.Nested", 12)] [InlineData("Ns.Cls.Option", 12)] [InlineData("Ns.Cls.Case", 12)]
    [InlineData("Ns.Cls.Untrusted", null)] [InlineData("A.B.C.Method", 1)]
    public void The_known_flake_list_names_a_test_exactly_where_the_whole_issue_does(string test, int? issue)
    {
        OpenIssue[] all = [.. Hunted, .. Issues];
        var listed = KnownFlakes.Decode(KnownFlakes.Encode(all.Where(i => RerunKnownFlakesCommand.Trusted(i.Author))));
        Assert.Equal(issue, RerunKnownFlakesCommand.FindIssue(test, all)?.Number);
        Assert.Equal(issue, KnownFlakes.Find(test, listed));
    }

    [Theory]
    [InlineData("listed", 0)] [InlineData("too-many", 1)] [InlineData("no-output", 1)] [InlineData("bad-repository", 1)] [InlineData("gh-fails", 1)]
    public void The_plan_lists_only_trusted_issues_once_and_writes_nothing_it_cannot_complete(string scenario, int exit)
    {
        var root = Fixture.ScratchFolder();
        try
        {
            var outputFile = Path.Combine(root, "github-output");
            OpenIssue[] open = scenario == "too-many" ? [.. Enumerable.Range(1, 1000).Select(n => new OpenIssue(n, "flaky", "", [], "danswett"))] : [.. Hunted, .. Issues];
            var asked = new List<IReadOnlyList<string>>();
            string Gh(IReadOnlyList<string> args)
            {
                asked.Add(args);
                if (scenario == "gh-fails") throw new InvalidOperationException("gh issue failed (1); no retry was attempted.");
                return JsonSerializer.Serialize(open.Select(i => new { number = i.Number, title = i.Title, body = i.Body, author = new { login = i.Author } }));
            }
            string? Env(string name) => name switch
            {
                "GITHUB_OUTPUT" => scenario == "no-output" ? null : outputFile,
                "GITHUB_REPOSITORY" => scenario == "bad-repository" ? "not a repo" : "danswett/agent-bridge",
                _ => null,
            };
            var output = new StringWriter();
            Assert.Equal(exit, KnownFlakes.Run([], output, Gh, Env));
            if (exit != 0)
            {
                Assert.False(File.Exists(outputFile));
                Assert.Contains("No known-flake retry on this run.", output.ToString());
                return;
            }
            var asks = Assert.Single(asked);
            Assert.Equal("1000", asks[asks.ToList().IndexOf("--limit") + 1]);
            var line = Assert.Single(File.ReadAllLines(outputFile));
            Assert.StartsWith("known-flakes=", line);
            Assert.Equal([10, 11, 12, 1, 2, 4], KnownFlakes.Decode(line["known-flakes=".Length..]).Select(i => i.Number));
        }
        finally { Fixture.Delete(root); }
    }

    [Theory]
    [InlineData("%%%")] [InlineData("bm90IGd6aXA=")] [InlineData("malformed")]
    public void An_unreadable_known_flake_list_throws_instead_of_reading_as_empty(string encoded)
    {
        if (encoded == "malformed")
        {
            using var buffer = new MemoryStream();
            using (var zip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest))
                zip.Write(System.Text.Encoding.UTF8.GetBytes("7422 LaunchTests.Grace"));
            encoded = Convert.ToBase64String(buffer.ToArray());
        }
        Assert.Throws<InvalidDataException>(() => KnownFlakes.Decode(encoded));
        Assert.Empty(KnownFlakes.Decode(KnownFlakes.Encode([])));
    }

    [Theory]
    [InlineData(0, false)] [InlineData(1, true)] [InlineData(2, true)] [InlineData(3, false)] [InlineData(4, false)]
    public void Every_failed_job_and_test_must_be_covered(int scenario, bool rerun)
    {
        var failed = new Dictionary<string, string[]>();
        if (scenario > 0) failed["w"] = ["A.B.C.Method"];
        if (scenario == 2) failed["p"] = ["file.spec.mjs:430"];
        if (scenario == 3) failed["w"] = ["A.B.C.Method", "New.Real.Failure"];
        if (scenario == 4) failed["b"] = [];
        Assert.Equal(rerun, RerunKnownFlakesCommand.Decide(failed, Issues).Rerun);
    }

    [Theory]
    [InlineData("TypedDeliveryContractTests.Delivers")] [InlineData("AgentBridge.Host.Tests.TypedDeliveryContractGuardTests.Guard")]
    [InlineData("Outer+typeddeliverycontracttests.Delivers")]
    [InlineData("DeliveryLaneSchedulerTests.TypedDelivery_probe")] [InlineData("AgentBridge.Host.Tests.TypedDeliveryOwnerPriorityTests.Probe")]
    public void A_typed_delivery_contract_failure_stays_red_even_with_a_flake_issue(string test)
    {
        OpenIssue[] issues = [new(5, "flaky: " + test, "", [], "danswett")];
        Assert.NotNull(RerunKnownFlakesCommand.FindIssue(test, issues));
        var decision = RerunKnownFlakesCommand.Decide(new Dictionary<string, string[]> { ["w"] = [test] }, issues);
        Assert.False(decision.Rerun);
        Assert.EndsWith("is a never-retried contract test", decision.Reason);
    }

    [Theory]
    [InlineData("  Failed TypedDeliveryContractTests.Delivers(lane: 1) [1 s]\n\x1b[?25l", "unreadable log")]
    [InlineData("\x1b[38:5:196mFailed TypedDeliveryContractTests.Delivers\x1b[0m", "unreadable log")]
    [InlineData("\x1b[?25lstill running", "unreadable log")]
    [InlineData("[xUnit.net 00:00:01.23]     TypedDeliveryContractTests.Delivers(lane: 1) [FAIL]", "unparsed typed-delivery contract failure")]
    [InlineData("[xUnit.net 00:00:01.23]     AgentBridge.Host.Tests.TypedDeliveryContractTests.Delivers(lane: 1) [FAIL]", "unparsed typed-delivery contract failure")]
    [InlineData("  Failed TypedDeliveryContractTests.Delivers(lane: 1) [1 s]", "is a never-retried contract test")]
    [InlineData("  Failed DeliveryLaneSchedulerTests.TypedDelivery_probe [1 s]", "is a never-retried contract test")]
    [InlineData("[xUnit.net 00:00:01.23]     DeliveryLaneSchedulerTests.TypedDelivery_probe [FAIL]", "unparsed typed-delivery contract failure")]
    [InlineData("  Failed A.B.C.Method [1 s]", null)] [InlineData("", null)]
    public void A_timed_out_log_that_cannot_rule_out_a_contract_failure_stays_red(string log, string? reason)
    {
        var hold = RerunKnownFlakesCommand.ContractHold(log, "w");
        if (reason is null) Assert.Null(hold); else Assert.Contains(reason, hold, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("known", "owner/repo", true)] [InlineData("known", ".github/workflows/ci.yml", true)]
    [InlineData("known", "push", true)] [InlineData("known", "main", true)]
    [InlineData("known", "failure", true)] [InlineData("timeout-run", "timed_out", true)]
    [InlineData("newer", ".github/workflows/ci.yml", false)] [InlineData("cancelled-job", "cancelled", false)]
    [InlineData("windows-timeout", "timed_out", true)] [InlineData("windows-timeout", "windows-latest", true)]
    [InlineData("arm-timeout", "windows-11-arm", true)] [InlineData("complete-failure", "product (", true)]
    [InlineData("complete-failure", "failure", true)] [InlineData("complete-timeout", "timed_out", true)]
    [InlineData("gate", "quality-gate", true)] [InlineData("complete-failure", "product-complete", true)]
    [InlineData("case-duplicate", "", true)]
    public void Legacy_comparisons_ignore_case_without_losing_rerun_evidence(string scenario, string upper, bool eligible)
    {
        var fake = new Fake(scenario);
        using var output = new StringWriter();
        Assert.Equal(0, RerunKnownFlakesCommand.Run(["--run-id", "100", "--repository", "owner/repo"], output, args =>
        { var text = fake.Gh(args); return upper.Length == 0 ? text : text.Replace(upper, upper.ToUpperInvariant(), StringComparison.Ordinal); }));
        Assert.Contains(eligible ? "Covered failures:" : "Left as it is:", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(eligible, fake.Calls.Any(c => c[0] == "run"));
        if (scenario == "newer") Assert.Contains("a newer push run", output.ToString(), StringComparison.Ordinal);
        if (eligible) Assert.Contains(fake.Timeout ? "reason=Windows timeout" : "reason=known flake: A.B.C.Method (issue #1)", output.ToString(), StringComparison.Ordinal);
        if (scenario == "case-duplicate") Assert.Contains("job=9 name=PRODUCT (WINDOWS-LATEST) attempt=1 reason=known flake: A.B.C.Method (issue #1)", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("known", true)] [InlineData("ansi", true)] [InlineData("ansi-unknown", false)]
    [InlineData("colon-escape", false)] [InlineData("private-escape", false)] [InlineData("dry", true)]
    [InlineData("gate", true)] [InlineData("gate-unknown", false)] [InlineData("gate-alone", false)]
    [InlineData("app-gate", true)] [InlineData("app-gate-unknown", false)] [InlineData("app-gate-alone", false)]
    [InlineData("app-gate-unrelated", false)] [InlineData("app-gate-build", false)] [InlineData("app-gate-contract", false)]
    [InlineData("app-gate-installer", true)] [InlineData("app-gate-timeout", true)] [InlineData("app-gate-linux-timeout", false)]
    [InlineData("app-gate-quality", false)]
    [InlineData("complete-failure", true)] [InlineData("complete-timeout", true)]
    [InlineData("complete-alone", false)] [InlineData("complete-unrelated", false)]
    [InlineData("complete-unknown", false)] [InlineData("complete-build", false)]
    [InlineData("attempt", false)] [InlineData("cancelled-run", false)] [InlineData("newer", false)]
    [InlineData("unknown", false)] [InlineData("build", false)] [InlineData("linux-timeout", false)]
    [InlineData("linux-flake", true)] [InlineData("windows-timeout", true)] [InlineData("arm-timeout", true)]
    [InlineData("timeout-run", true)] [InlineData("timeout-attempt", false)] [InlineData("timeout-dry", true)]
    [InlineData("mixed", true)] [InlineData("mixed-unknown", false)] [InlineData("mixed-build", false)]
    [InlineData("mixed-winui", false)] [InlineData("cancelled-job", false)] [InlineData("contract-timeout", false)]
    [InlineData("contract-timeout-escape", false)] [InlineData("timeout-escape", false)] [InlineData("contract-failed-mixed", false)]
    [InlineData("wrong-workflow", false)] [InlineData("wrong-event", false)] [InlineData("wrong-branch", false)]
    [InlineData("wrong-repository", false)] [InlineData("green-run", false)] [InlineData("no-jobs", false)]
    [InlineData("app-gate-pack", true)] [InlineData("empty-windows-timeout", true)] [InlineData("empty-arm-timeout", true)]
    [InlineData("contract-xunit-timeout", false)]
    [InlineData("many-issues", true)] [InlineData("capped-issues", false)] [InlineData("capped-issues-timeout", true)]
    public void Offline_scenarios_preserve_rerun_comments_and_evidence(string scenario, bool eligible)
    {
        var fake = new Fake(scenario);
        var path = Path.Combine(Path.GetTempPath(), $"rerun-{Guid.NewGuid():N}.txt");
        try
        {
            using var output = new StringWriter();
            var dry = scenario.Contains("dry", StringComparison.Ordinal);
            Assert.Equal(0, RerunKnownFlakesCommand.Run(["--run-id", "100", "--repository", "owner/repo", .. dry ? new[] { "--dry-run" } : []],
                output, fake.Gh, path));
            Assert.Contains(eligible ? "Covered failures:" : "Left as it is:", output.ToString(), StringComparison.Ordinal);
            if (scenario == "capped-issues") Assert.Contains("1000 open flaky issues reach the list's limit", output.ToString(), StringComparison.Ordinal);
            var writes = fake.Calls.Where(c => c[0] != "api" && c[1] != "list").ToArray();
            Assert.Equal(eligible && !dry ? 1 : 0, writes.Count(c => c[0] == "run"));
            var comments = writes.Where(c => c[0] == "issue").ToArray();
            Assert.Equal(eligible && !dry && fake.HasFailedTest ? 1 : 0, comments.Length);
            if (eligible && !dry)
            {
                Assert.Equal(["run", "rerun", "100", "--repo", "owner/repo", "--failed"], writes[0]);
                var evidence = File.ReadAllText(path);
                Assert.Contains("run 100 once from attempt=1", evidence, StringComparison.Ordinal);
                Assert.Contains("job=7", evidence, StringComparison.Ordinal);
                Assert.DoesNotContain("name=product-complete", evidence, StringComparison.Ordinal);
                Assert.DoesNotContain("name=app-gate", evidence, StringComparison.Ordinal);
                if (fake.Timeout) Assert.Contains("Windows timeout", evidence, StringComparison.Ordinal);
                if (comments.Length > 0) Assert.Contains($"rerun-known-flakes: test=A.B.C.Method run=100 attempt=1 job={fake.FailedName}", comments[0][^1], StringComparison.Ordinal);
            }
            if (dry) Assert.False(File.Exists(path));
            if (!eligible) Assert.DoesNotContain("Re-ran", File.Exists(path) ? File.ReadAllText(path) : "", StringComparison.Ordinal);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Legacy_flags_are_accepted_and_read_or_write_failures_stop_without_retry()
    {
        using var output = new StringWriter();
        var fake = new Fake("known");
        Assert.Equal(0, RerunKnownFlakesCommand.Run(["-RunId", "100", "-Repository", "owner/repo", "-DryRun"], output, fake.Gh));
        Assert.DoesNotContain(fake.Calls, c => c[0] == "run" || c[1] == "comment");
        foreach (var failAt in Enumerable.Range(1, 7))
        {
            var calls = 0;
            fake = new Fake("known");
            Assert.Equal(2, RerunKnownFlakesCommand.Run(["--run-id", "100", "--repository", "owner/repo"], output, a =>
            { if (++calls == failAt) throw new InvalidOperationException("fake failure"); return fake.Gh(a); }));
            Assert.Equal(failAt, calls);
        }
        Assert.Equal(2, RerunKnownFlakesCommand.Run(["--run-id", "100", "--repository", "owner/repo"], output, _ => "{"));
        Assert.Equal(2, RerunKnownFlakesCommand.Run(["--unexpected"], output, _ => throw new Xunit.Sdk.XunitException("must not read")));
        var workflow = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "rerun-known-flakes.yml"));
        Assert.Contains("workflow_run.conclusion == 'timed_out'", workflow, StringComparison.Ordinal);
    }

    sealed class Fake
    {
        readonly JsonObject run = JsonNode.Parse("""{"path":".github/workflows/ci.yml","event":"push","head_branch":"main","head_repository":{"full_name":"owner/repo"},"conclusion":"failure","run_attempt":1,"created_at":"2026-11-09T05:00:00Z","html_url":"https://example/run/100","head_sha":"abcdef0123456789"}""")!.AsObject();
        readonly JsonArray jobs = [];
        readonly Dictionary<string, string> logs = new();
        readonly string scenario;
        public readonly List<string[]> Calls = [];
        public bool Timeout { get; }
        public bool HasFailedTest => jobs.Any(j => j!["conclusion"]!.GetValue<string>() == "failure" && j["id"]!.GetValue<int>() is 7 or 9);
        public string FailedName => scenario.StartsWith("mixed", StringComparison.Ordinal) ? "product (ubuntu-latest)" : jobs[0]!["name"]!.GetValue<string>();
        static IEnumerable<OpenIssue> Filler(int count) =>
            Enumerable.Range(5000, count).Select(n => new OpenIssue(n, $"flaky: Other.Tests.Case{n}", "", [], "danswett"));
        static JsonObject Job(int id, string name, string conclusion, string runner = "windows-latest") =>
            new() { ["id"] = id, ["name"] = name, ["conclusion"] = conclusion, ["labels"] = new JsonArray(JsonValue.Create(runner)) };
        public Fake(string scenario)
        {
            this.scenario = scenario;
            Timeout = scenario.Contains("timeout", StringComparison.Ordinal) || scenario.StartsWith("mixed", StringComparison.Ordinal) || scenario == "cancelled-job";
            var job = Job(7, "product (windows-latest)", Timeout ? "timed_out" : "failure");
            jobs.Add(job); logs["7"] = "  Failed A.B.C.Method [1 s]";
            switch (scenario)
            {
                case "ansi": logs["7"] = "2026-11-09T05:00:00Z   \x1b[31mFailed \x1b[1mA.B.C.Method\x1b[0m [1 s]"; break;
                case "ansi-unknown": logs["7"] += "\n  \x1b[31mFailed New.Real.Failure\x1b[0m [1 s]"; break;
                case "colon-escape": logs["7"] += "\n  \x1b[38:5:196mFailed New.Real.Failure\x1b[0m [1 s]"; break;
                case "private-escape": logs["7"] += "\n  \x1b[?25lFailed New.Real.Failure\x1b[0m [1 s]"; break;
                case "attempt": case "timeout-attempt": run["run_attempt"] = 2; break;
                case "cancelled-run": run["conclusion"] = "cancelled"; break;
                case "green-run": run["conclusion"] = "success"; break;
                case "timeout-run": run["conclusion"] = "timed_out"; break;
                case "wrong-workflow": run["path"] = ".github/workflows/full.yml"; break;
                case "wrong-event": run["event"] = "pull_request"; break;
                case "wrong-branch": run["head_branch"] = "branch"; break;
                case "wrong-repository": run["head_repository"]!["full_name"] = "fork/repo"; break;
                case "arm-timeout": job["labels"] = new JsonArray("windows-11-arm"); break;
                case "linux-timeout": case "linux-flake": job["labels"] = new JsonArray("ubuntu-latest"); break;
                case "no-jobs": jobs.Clear(); break;
                case "contract-timeout": logs["7"] = "  Failed AgentBridge.Host.Tests.TypedDeliveryContractTests.Delivers(lane: 1) [1 s]"; break;
                case "contract-timeout-escape": logs["7"] = "  Failed AgentBridge.Host.Tests.TypedDeliveryContractTests.Delivers(lane: 1) [1 s]\n\x1b[?25l"; break;
                case "timeout-escape": logs["7"] = "\x1b[?25lstill running"; break;
                case "contract-failed-mixed": logs["7"] += "\n[xUnit.net 00:00:01.23]     TypedDeliveryContractTests.Delivers(lane: 1) [FAIL]"; break;
                case "contract-xunit-timeout": logs["7"] = "[xUnit.net 00:00:01.23]     AgentBridge.Host.Tests.TypedDeliveryContractTests.Delivers(lane: 1) [FAIL]"; break;
                case "empty-windows-timeout": logs["7"] = ""; break;
                case "empty-arm-timeout": logs["7"] = ""; job["labels"] = new JsonArray("windows-11-arm"); break;
                case "case-duplicate": jobs.Add(Job(9, "PRODUCT (WINDOWS-LATEST)", "failure")); logs["9"] = logs["7"]; logs["7"] = "  Failed New.Real.Failure [1 s]"; break;
            }
            if (scenario.StartsWith("gate", StringComparison.Ordinal) || scenario.StartsWith("complete", StringComparison.Ordinal))
            { jobs.Add(Job(8, "quality-gate", "failure")); logs["8"] = "Error: selected but did not succeed"; }
            if (scenario.StartsWith("app-gate", StringComparison.Ordinal))
            {
                jobs.Add(Job(8, "app-gate", "failure", "ubuntu-latest"));
                logs["8"] = "Error: selected but did not succeed";
                if (scenario != "app-gate-unrelated") job["name"] = "app (win-x64)";
                if (scenario == "app-gate-installer") job["name"] = "app-installer (win-x64)";
                if (scenario == "app-gate-pack") job["name"] = "app-pack (win-x64)";
                if (scenario == "app-gate-quality") { jobs.Add(Job(9, "quality-gate", "failure")); logs["9"] = logs["8"]; }
                if (scenario == "app-gate-linux-timeout") job["labels"] = new JsonArray("ubuntu-latest");
                if (scenario == "app-gate-alone") job["conclusion"] = "success";
                if (scenario == "app-gate-build") logs["7"] = "error CS1002: ; expected";
                if (scenario == "app-gate-contract") logs["7"] = "  Failed TypedDeliveryContractTests.Delivers [1 s]";
            }
            if (scenario.StartsWith("complete", StringComparison.Ordinal))
            {
                jobs.Add(Job(10, "product-complete", "failure", "ubuntu-latest"));
                job["name"] = scenario == "complete-unrelated" ? "light" : "product (windows-latest, 2/4)";
                logs["10"] = "Error: Process completed with exit code 1.";
            }
            if (scenario is "complete-alone" or "gate-alone") job["conclusion"] = "success";
            if (scenario.Contains("unknown", StringComparison.Ordinal) && !scenario.StartsWith("mixed", StringComparison.Ordinal) && scenario != "ansi-unknown") logs["7"] = "  Failed New.Real.Failure [1 s]";
            if (scenario is "build" or "complete-build") logs["7"] = "error CS1002: ; expected";
            if (scenario.StartsWith("mixed", StringComparison.Ordinal))
            {
                jobs.Add(Job(9, "product (ubuntu-latest)", "failure", "ubuntu-latest"));
                logs["9"] = scenario switch { "mixed-unknown" => "  Failed New.Real.Failure [1 s]", "mixed-build" => "error CS1002: ; expected",
                    "mixed-winui" => "\"failed\": [\"unrecognized WinUI check\"]", _ => "  Failed A.B.C.Method [1 s]" };
            }
            if (scenario == "cancelled-job") jobs.Add(Job(9, "cancelled", "cancelled"));
        }
        public string Gh(IReadOnlyList<string> args)
        {
            Calls.Add(args.ToArray());
            // gh pages the list itself and stops at --limit, as here; the covering issue is listed after 202 others.
            OpenIssue[] open = scenario == "many-issues" ? [.. Filler(202), .. Issues] : scenario.StartsWith("capped", StringComparison.Ordinal) ? [.. Filler(1000), .. Issues] : Issues;
            if (args[0] == "issue") return args[1] == "list" ? JsonSerializer.Serialize(open.Take(int.Parse(args[args.ToList().IndexOf("--limit") + 1])).Select(i =>
                new { number = i.Number, title = i.Title, body = i.Body, author = new { login = i.Author } })) : "";
            if (args[0] == "run") return "";
            if (args[1].Contains("/jobs/", StringComparison.Ordinal))
            { Assert.Contains("--allow-escape-sequences", args); return logs[args[1].Split('/')[5]]; }
            if (args[1].EndsWith("/jobs?per_page=100", StringComparison.Ordinal)) return new JsonObject { ["jobs"] = jobs.DeepClone() }.ToJsonString();
            if (args[1].Contains('?')) return scenario == "newer" ?
                """{"workflow_runs":[{"id":101,"path":".github/workflows/ci.yml","created_at":"2026-11-09T05:10:00Z"}]}""" : """{"workflow_runs":[]}""";
            return run.ToJsonString();
        }
    }
}

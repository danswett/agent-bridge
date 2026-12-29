using System.Diagnostics;
using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

public sealed class ProductTestRetryTests : IDisposable
{
    readonly string root = Fixture.ScratchFolder();
    public void Dispose() => Fixture.Delete(root);
    string Results => Path.Combine(root, "results");
    string Summary => Path.Combine(root, "summary.md");
    readonly List<ProcessStartInfo> calls = [];
    readonly StringWriter output = new();
    string target = "";
    static readonly ProductTrxCase Failed = new("Example.Tests", "Example.Tests.Theory", "Theory(value: \"a&b|\")", "Failed");
    static readonly ProductTrxCase Passed = Failed with { Name = "Theory(value: 2)", Outcome = "Passed" };
    void Setup()
    {
        foreach (var name in new[] { "Example.Tests", "Other.Tests" })
            File.WriteAllText(Path.Combine(root, name + ".csproj"), "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(root, "all.slnx"), "<Solution><Project Path=\"Example.Tests.csproj\" /><Project Path=\"Other.Tests.csproj\" /></Solution>");
        target = Path.Combine(root, "selected.slnf");
        File.WriteAllText(target, System.Text.Json.JsonSerializer.Serialize(new
        { solution = new { path = Path.Combine(root, "all.slnx"), projects = new[] { "Example.Tests.csproj", "Other.Tests.csproj" } } }));
    }
    static void Trx(string directory, string assembly, params ProductTrxCase[] rows)
    {
        Directory.CreateDirectory(directory);
        new XElement("TestRun",
            new XElement("Results", rows.Select((r, i) => new XElement("UnitTestResult", new XAttribute("testId", i),
                new XAttribute("testName", r.Name), new XAttribute("outcome", r.Outcome)))),
            new XElement("TestDefinitions", rows.Select((r, i) => new XElement("UnitTest", new XAttribute("id", i),
                new XAttribute("storage", r.Assembly + ".dll"), new XElement("TestMethod",
                    new XAttribute("className", r.FullyQualifiedName[..r.FullyQualifiedName.LastIndexOf('.')]),
                    new XAttribute("name", r.FullyQualifiedName[(r.FullyQualifiedName.LastIndexOf('.') + 1)..]))))),
            new XElement("ResultSummary", new XAttribute("outcome", "Completed"), new XElement("Counters",
                new XAttribute("total", rows.Length), new XAttribute("executed", rows.Count(r => r.Outcome != "NotExecuted")),
                new XAttribute("passed", rows.Count(r => r.Outcome == "Passed")), new XAttribute("failed", rows.Count(r => r.Outcome == "Failed")),
                new XAttribute("error", 0), new XAttribute("aborted", 0), new XAttribute("timeout", 0))))
            .Save(Path.Combine(directory, assembly + ".trx"));
    }
    int Run(string scenario, Dictionary<string, string>? environment = null, Func<bool>? windowsArm64 = null, Func<int, bool>? reserve = null)
    {
        Setup();
        if (scenario == "stale") Directory.CreateDirectory(Results);
        string? Env(string name) => name == "GITHUB_STEP_SUMMARY" && scenario != "no-summary" ? Summary : environment?.GetValueOrDefault(name);
        return ProductTestRetry.Run(["--target", target, "--filter", "Category!=Process", "--results", Results], output, Env, start =>
        {
            calls.Add(start);
            if (calls.Count == 1)
            {
                var failed = scenario == "contract" ? Failed with { FullyQualifiedName = "TypedDeliveryContractTests.Contract" } : Failed;
                if (scenario == "guard-contract") failed = failed with { FullyQualifiedName = "TypedDeliveryContractGuardTests.Contract" };
                if (scenario == "six-failed")
                    Trx(Results, "Example.Tests", [.. Enumerable.Range(0, 6).Select(i => Failed with { FullyQualifiedName = $"Example.Tests.Theory{i}", Name = $"Theory{i}" })]);
                else if (scenario == "collided") Trx(Results, "Example.Tests", failed, failed with { Outcome = "Passed" }, Passed);
                else Trx(Results, "Example.Tests", failed, scenario == "ambiguous" ? failed : Passed);
                if (scenario != "missing-project") Trx(Results, "Other.Tests", Passed with { Assembly = "Other.Tests", Outcome = scenario == "multiple" ? "Failed" : "Passed" });
                if (scenario == "foreign") Trx(Results, "Foreign", Passed with { Assembly = "Foreign" });
                if (scenario == "malformed") File.WriteAllText(Path.Combine(Results, "Other.Tests.trx"), "<broken>");
                return (scenario == "green" ? 0 : scenario == "bad-exit" ? 2 : 1,
                    scenario == "error" ? "x.cs(1,2): error CS0001: bad" : scenario == "hung"
                        ? "Data collector 'Blame' message: The specified inactivity time of 5 minutes has elapsed" : "");
            }
            var args = start.ArgumentList.ToList();
            var directory = args[args.IndexOf("--results-directory") + 1];
            var assembly = Path.GetFileNameWithoutExtension(args[1]);
            if (scenario == "multiple" && assembly == "Other.Tests")
            { Trx(directory, assembly, Passed with { Assembly = assembly }); return (0, ""); }
            if (scenario is "contract" or "guard-contract")
            { Trx(directory, assembly, Failed with { FullyQualifiedName = scenario == "contract" ? "TypedDeliveryContractTests.Contract" : "TypedDeliveryContractGuardTests.Contract", Outcome = "Passed" }); return (0, ""); }
            if (scenario == "collided")
            { Trx(directory, assembly, Failed with { Outcome = "Passed" }, Failed with { Outcome = "Passed" }, Passed); return (0, ""); }
            if (scenario != "no-retry-trx")
                Trx(directory, assembly, scenario switch
                {
                    "wrong-case" => Passed,
                    "skipped" => Failed with { Outcome = "NotExecuted" },
                    "broadened" => Failed with { FullyQualifiedName = "Example.Tests.Unrelated", Outcome = "Passed" },
                    _ => Failed with { Outcome = "Passed" }
                }, Passed with { Outcome = scenario == "sibling-failed" ? "Failed" : "Passed" });
            return (scenario == "twice-red" ? 1 : 0, "");
        }, () => 32, windowsArm64, reserve);
    }
    [Fact]
    public void One_failed_method_retries_once_with_coverage_diagnostics_and_an_escaped_ledger()
    {
        Assert.Equal(0, Run("recovered"));
        Assert.Equal(2, calls.Count);
        var first = calls[0].ArgumentList.ToArray();
        Assert.Equal(new[] { "tool", "run", "dotnet-coverage", "collect" }, first.Take(4));
        Assert.Contains("--blame-crash", first[^1]);
        Assert.Contains("Category!=Process", first[^1]);
        var retry = calls[1].ArgumentList.ToList();
        Assert.Equal(Path.Combine(root, "Example.Tests.csproj"), retry[1]);
        Assert.Equal("FullyQualifiedName=Example.Tests.Theory", retry[retry.IndexOf("--filter") + 1]);
        Assert.Contains("--no-build", retry);
        Assert.Contains("https://github.com/danswett/agent-bridge/issues/3191", File.ReadAllText(Summary));
        Assert.Contains(System.Net.WebUtility.HtmlEncode(Failed.Name), File.ReadAllText(Summary));
        Assert.Contains("original failed TRX retained", File.ReadAllText(Summary));
        Assert.Equal("Failed", ProductTrx.Read(Results).Single(c => c.Assembly == Failed.Assembly && c.Name == Failed.Name).Outcome);
    }
    // xUnit truncates long theory arguments ("···"), so two data rows of one method can share a display name (#10591).
    // The retry already runs the whole method; it passes only if every row with that name passes again.
    [Fact]
    public void A_failed_theory_case_whose_display_name_collides_with_a_sibling_is_still_retried()
    {
        Assert.Equal(0, Run("collided"));
        Assert.Equal(2, calls.Count);
        Assert.Contains("original failed TRX retained", File.ReadAllText(Summary));
    }
    [Theory]
    [InlineData("green", 0, 1)]
    [InlineData("bad-exit", 1, 1)]
    [InlineData("error", 1, 1)]
    [InlineData("hung", 1, 1)]
    [InlineData("missing-project", 1, 1)]
    [InlineData("foreign", 1, 1)]
    [InlineData("ambiguous", 1, 1)]
    [InlineData("contract", 1, 1)]
    [InlineData("guard-contract", 1, 1)]
    [InlineData("malformed", 1, 1)]
    [InlineData("no-summary", 1, 1)]
    [InlineData("stale", 1, 0)]
    [InlineData("multiple", 0, 3)]
    [InlineData("twice-red", 1, 2)]
    [InlineData("no-retry-trx", 1, 2)]
    [InlineData("wrong-case", 1, 2)]
    [InlineData("skipped", 1, 2)]
    [InlineData("broadened", 1, 2)]
    [InlineData("sibling-failed", 1, 2)]
    public void Non_test_incomplete_ambiguous_contract_and_failed_retry_evidence_never_turn_green(string scenario, int exit, int attempts)
    {
        Assert.Equal(exit, Run(scenario));
        Assert.Equal(attempts, calls.Count);
        if (exit != 0) Assert.NotEmpty(output.ToString());
        if (scenario == "no-summary") Assert.Contains("GITHUB_STEP_SUMMARY is required", output.ToString());
    }
    [Theory]
    [InlineData("recovered", "Example.Tests.Theory", 0, 2, "passed on retry: Example.Tests.Theory (issue #7422)")]
    [InlineData("twice-red", "Example.Tests.Theory", 1, 2, "failed again: Example.Tests.Theory (issue #7422)")]
    [InlineData("recovered", "Example.Tests.Theory.More Tests.Theory", 1, 1, "Example.Tests.Theory has no open flaky issue; not retried.")]
    [InlineData("six-failed", "Example.Tests.Theory0 Example.Tests.Theory1 Example.Tests.Theory2 Example.Tests.Theory3 Example.Tests.Theory4 Example.Tests.Theory5", 1, 1, "6 tests failed, more than 5")]
    [InlineData("recovered", null, 1, 1, "not base64")]
    [InlineData("shard-full", "Example.Tests.Theory", 1, 1, "More than 5 known flaky tests failed in this shard; not retried.")]
    public void Main_Linux_shards_retry_once_only_when_every_failed_test_has_an_open_flaky_issue(string scenario, string? issue, int exit, int attempts, string reported)
    {
        var listed = issue is null ? "not base64!" : KnownFlakes.Encode([new OpenIssue(7422, "Flaky: " + issue, "", [], "app/github-actions")]);
        var reserved = new List<int>();
        Assert.Equal(exit, Run(scenario, new() { [KnownFlakes.Variable] = listed }, reserve: count => { reserved.Add(count); return scenario != "shard-full"; }));
        Assert.Equal(attempts, calls.Count);
        Assert.Equal(attempts == 2 || scenario == "shard-full" ? new[] { 1 } : [], reserved);
        Assert.Contains(reported, output.ToString());
        if (attempts == 1) { Assert.False(File.Exists(Summary)); return; }
        Assert.Contains("::notice title=Known-flake retry::1 known flaky test(s) ", output.ToString());
        Assert.Contains("### Known flakes: failed tests retried once", File.ReadAllText(Summary));
        Assert.Contains("</code> (issue #7422)", File.ReadAllText(Summary));
        Assert.Contains(exit == 0 ? "original failed TRX retained" : "job remains failed", File.ReadAllText(Summary));
    }
    [Theory]
    [InlineData("github-hosted", "bad", null)]
    [InlineData("self-hosted", "6", "6")]
    [InlineData("self-hosted", "", "3")]
    public void Caps_apply_to_child_processes_only_and_are_identical_on_both_attempts(string runner, string threads, string? expected)
    {
        Assert.Equal(0, Run("recovered", new() { ["RUNNER_ENVIRONMENT"] = runner, ["AB_TEST_THREADS"] = threads }));
        foreach (var call in calls)
        {
            if (expected is not null) Assert.Equal(expected, call.Environment["DOTNET_PROCESSOR_COUNT"]);
            Assert.Equal(expected is not null, call.ArgumentList.Any(a => a == "-m:" + expected || a.Contains("\"-m:" + expected + "\"", StringComparison.Ordinal)));
        }
    }
    [Theory]
    [InlineData(true, "12m")]
    [InlineData(false, "5m")]
    public void The_Windows_ARM_watchdog_outlasts_the_ten_minute_listing_on_both_attempts(bool windowsArm64, string timeout)
    {
        Assert.Equal(0, Run("recovered", windowsArm64: () => windowsArm64));
        Assert.Equal(2, calls.Count);
        Assert.Contains($"\"--blame-hang-timeout\" \"{timeout}\"", calls[0].ArgumentList[^1], StringComparison.Ordinal);
        var retry = calls[1].ArgumentList.ToList();
        Assert.Equal(timeout, retry[retry.IndexOf("--blame-hang-timeout") + 1]);
    }
    [Fact]
    public void Bad_caps_and_unknown_or_duplicate_options_fail_before_execution()
    {
        Assert.Equal(1, Run("recovered", new() { ["RUNNER_ENVIRONMENT"] = "self-hosted", ["AB_TEST_THREADS"] = "0" }));
        Assert.Empty(calls);
        Assert.Throws<ArgumentException>(() => ProductTestRetry.Run(["--target", target, "--wat", "x"], output, _ => null, _ => throw new Exception()));
        Assert.Throws<ArgumentException>(() => ProductTestRetry.Run(["--target", target, "--target", target], output, _ => null, _ => throw new Exception()));
    }
    [Fact]
    public void Physical_cores_are_shared_only_among_numbered_verified_sibling_runners()
    {
        var runners = Path.Combine(root, "runners");
        foreach (var name in new[] { "1", "2", "cache", "3" })
        {
            Directory.CreateDirectory(Path.Combine(runners, name));
            if (name != "3") File.WriteAllText(Path.Combine(runners, name, ".ab-ci-ready"), "");
        }
        Assert.Equal(0, Run("recovered", new() { ["RUNNER_ENVIRONMENT"] = "self-hosted",
            ["RUNNER_TEMP"] = Path.Combine(runners, "1", "_work", "_temp") }));
        Assert.All(calls, call => Assert.Equal("4", call.Environment["DOTNET_PROCESSOR_COUNT"]));
        Assert.Contains("2 runners", output.ToString());
    }
}

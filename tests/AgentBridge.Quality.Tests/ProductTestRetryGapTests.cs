using System.ComponentModel;
using System.Diagnostics;
using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

// The cases quality/test-product-retry.ps1 asserted that ProductTestRetryTests did not, with the script's expectations.
public sealed class ProductTestRetryGapTests : IDisposable
{
    readonly string root = Fixture.ScratchFolder();
    public void Dispose() => Fixture.Delete(root);
    readonly List<ProcessStartInfo> calls = [];
    readonly StringWriter output = new();
    static readonly ProductTrxCase Row1 = new("Example.Tests", "Example.Tests.Theory", "Example.Tests.Theory(value: \"  unfinished (draft)|a&b  \")", "Failed");
    static readonly ProductTrxCase Row2 = Row1 with { Name = "Example.Tests.Theory(value: \"passed\")", Outcome = "Passed" };
    static void Trx(string directory, string assembly, params ProductTrxCase[] rows)
    {
        Directory.CreateDirectory(directory);
        new XElement("TestRun",
            new XElement("Results", rows.Select((r, i) => new XElement("UnitTestResult", new XAttribute("testId", i),
                new XAttribute("testName", r.Name), new XAttribute("outcome", r.Outcome)))),
            new XElement("TestDefinitions", rows.Select((r, i) => new XElement("UnitTest", new XAttribute("id", i),
                new XAttribute("storage", assembly + ".dll"), new XElement("TestMethod",
                    new XAttribute("className", assembly), new XAttribute("name", r.FullyQualifiedName[(assembly.Length + 1)..]))))),
            new XElement("ResultSummary", new XAttribute("outcome", "Completed"), new XElement("Counters",
                new XAttribute("total", rows.Length), new XAttribute("executed", rows.Length),
                new XAttribute("passed", rows.Count(r => r.Outcome == "Passed")), new XAttribute("failed", rows.Count(r => r.Outcome == "Failed")),
                new XAttribute("error", 0), new XAttribute("aborted", 0), new XAttribute("timeout", 0))))
            .Save(Path.Combine(directory, assembly + ".trx"));
    }
    int Run(string console, ProductTrxCase[] first, Dictionary<string, string>? environment = null)
    {
        foreach (var name in new[] { "Example.Tests", "Other.Tests" })
            File.WriteAllText(Path.Combine(root, name + ".csproj"), "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(root, "all.slnx"), "<Solution><Project Path=\"Example.Tests.csproj\" /><Project Path=\"Other.Tests.csproj\" /></Solution>");
        var results = Path.Combine(root, "results");
        return ProductTestRetry.Run(["--target", Path.Combine(root, "all.slnx"), "--results", results], output,
            name => name == "GITHUB_STEP_SUMMARY" ? Path.Combine(root, "summary.md") : environment?.GetValueOrDefault(name), start =>
            {
                calls.Add(start);
                if (calls.Count == 1)
                {
                    Trx(results, "Example.Tests", first);
                    Trx(results, "Other.Tests", new ProductTrxCase("Other.Tests", "Other.Tests.Passes", "Other.Tests.Passes", "Passed"));
                    return (1, console);
                }
                var args = start.ArgumentList.ToList();
                Trx(args[args.IndexOf("--results-directory") + 1], "Example.Tests", [.. first.Select(r => r with { Outcome = "Passed" })]);
                return (0, "");
            }, () => 32);
    }
    [Theory]
    [InlineData("MSBUILD : error MSB1009: Project file does not exist.")]
    [InlineData("project.csproj : error A1B2: A custom target failed.")]
    [InlineData("project.csproj : error : A custom target failed.")]
    [InlineData("Error: Failed to collect coverage.")]
    public void Every_build_or_coverage_error_line_refuses_recovery_even_with_complete_failed_test_TRX(string line)
    {
        Assert.NotEqual(0, Run(line, [Row1, Row2]));
        Assert.Single(calls);
        Assert.Contains("Test/coverage command reported a non-test error; refusing recovery.", output.ToString());
    }
    [Theory]
    [InlineData("  Not found: \"::error::\"")]
    [InlineData("  Expected: error: x")]
    [InlineData("::error::A failed test emitted an annotation.")]
    public void Assertion_text_that_mentions_errors_does_not_prevent_one_retry(string line)
    {
        Assert.Equal(0, Run(line, [Row1, Row2]));
        Assert.Equal(2, calls.Count);
    }
    [Fact]
    public void Two_failed_rows_of_one_theory_produce_one_method_clause_and_one_retry()
    {
        Assert.Equal(0, Run("", [Row1, Row2 with { Outcome = "Failed" }]));
        Assert.Equal(2, calls.Count);
        var retry = calls[1].ArgumentList.ToList();
        Assert.Equal("FullyQualifiedName=Example.Tests.Theory", retry[retry.IndexOf("--filter") + 1]);
    }
    [Fact]
    public void A_failed_command_without_failed_test_cases_fails_closed_without_a_retry()
    {
        Assert.NotEqual(0, Run("", [Row1 with { Outcome = "Passed" }, Row2]));
        Assert.Single(calls);
    }
    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("4.5")]
    [InlineData("four")]
    [InlineData("1000")]
    [InlineData(" 4")]
    public void Invalid_AB_TEST_THREADS_is_refused_before_any_test_runs(string threads)
    {
        Assert.NotEqual(0, Run("", [Row1, Row2], new() { ["RUNNER_ENVIRONMENT"] = "self-hosted", ["AB_TEST_THREADS"] = threads }));
        Assert.Empty(calls);
        Assert.Contains("AB_TEST_THREADS must be", output.ToString());
    }
    string Machine(int ready, params string[] other)
    {
        var runners = Path.Combine(root, "runners-" + Guid.NewGuid().ToString("N"));
        foreach (var name in Enumerable.Range(1, ready).Select(n => n.ToString()).Concat(other))
            Directory.CreateDirectory(Path.Combine(runners, name));
        for (var n = 1; n <= ready; n++) File.WriteAllText(Path.Combine(runners, n.ToString(), ".ab-ci-ready"), "ready");
        return Path.Combine(runners, "1", "_work", "_temp");
    }
    int Cap(int cores, string? temp, string runner = "self-hosted", string? threads = null) =>
        ProductTestRetry.Cap(name => name switch
        {
            "RUNNER_ENVIRONMENT" => runner, "AB_TEST_THREADS" => threads, "RUNNER_TEMP" => temp, _ => null
        }, () => cores < 0 ? throw new Win32Exception("No processor information.") : cores, output);
    [Theory]
    [InlineData(16, 8, 3)]
    [InlineData(16, 6, 3)]
    [InlineData(16, 5, 3)]
    [InlineData(16, 4, 4)]
    [InlineData(32, 6, 4)]
    [InlineData(32, 8, 4)]
    [InlineData(-1, 1, 3)]
    [InlineData(0, 1, 3)]
    public void Physical_cores_over_runners_are_held_between_3_and_4(int cores, int runners, int cap) =>
        Assert.Equal(cap, Cap(cores, Machine(runners)));
    [Fact]
    public void Only_numbered_ready_runners_count_and_an_unverified_or_missing_job_folder_takes_3()
    {
        var temp = Machine(8, "9", "10", "11", "cache");
        File.WriteAllText(Path.Combine(temp, "..", "..", "..", "cache", ".ab-ci-ready"), "ready");
        Assert.Equal(4, Cap(32, temp));
        temp = Machine(3);
        File.Delete(Path.Combine(temp, "..", "..", ".ab-ci-ready"));
        Assert.Equal(3, Cap(32, temp));
        Assert.Equal(3, Cap(32, null));
        Assert.Equal(2, Cap(32, Machine(1), threads: "2"));
        Assert.Equal(0, Cap(32, Machine(1), runner: "github-hosted"));
        Assert.Equal(0, Cap(32, Machine(1), runner: ""));
    }
    [Theory]
    [InlineData(8, 2, null, 4)]
    [InlineData(16, 2, null, 4)]
    [InlineData(6, 2, null, 3)]
    [InlineData(4, 4, null, 1)]
    [InlineData(2, 0, null, 2)]
    [InlineData(1, 3, null, 1)]
    [InlineData(16, 2, "2", 2)]
    public void Linux_share_is_cpus_over_runners_from_1_to_4_unless_AB_TEST_THREADS_says(int cpus, int runners, string? threads, int cap)
    {
        Assert.Equal(cap, ProductTestRetry.LinuxCap(name => name switch
            { "RUNNER_ENVIRONMENT" => "self-hosted", "AB_TEST_THREADS" => threads, _ => null }, () => (cpus, runners), output));
        Assert.Equal(0, ProductTestRetry.LinuxCap(_ => null, () => throw new InvalidOperationException("hosted reads nothing"), output));
    }
}

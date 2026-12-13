using System.Diagnostics;
using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

// The last cases quality/test-product-retry.ps1 asserted that no native test did (watchdog kills, check faults and
// adapter-shaped recovery through the executor), with the script's expectations.
public sealed class ProductTestRetryGapTests2 : IDisposable
{
    readonly string root = Fixture.ScratchFolder();
    readonly List<ProcessStartInfo> calls = [];
    readonly StringWriter output = new();
    FileStream? locked;
    public void Dispose() { locked?.Dispose(); Fixture.Delete(root); }
    string Results => Path.Combine(root, "results");
    string Summary => Path.Combine(root, "summary.md");
    const string Killed = "Data collector 'Blame' message: The specified inactivity time of 5 minutes has elapsed. Collecting hang dumps from testhost and its child processes.";
    const string Crash = "The active test run was aborted. Reason: Test host process crashed\nThe active Test Run was aborted because the host process exited unexpectedly.\nTest Run Aborted.";
    const string Says = "killed by the inactivity watchdog after 5 minutes: last test running: ";
    static readonly ProductTrxCase Row = new("Example.Tests", "Example.Tests.Theory", "Example.Tests.Theory(value: \"  unfinished (draft)|a&b  \")", "Failed");
    static readonly ProductTrxCase Sibling = Row with { Name = "Example.Tests.Theory(value: \"passed\")", Outcome = "Passed" };
    static void Trx(string directory, string assembly, params ProductTrxCase[] rows)
    {
        Directory.CreateDirectory(directory);
        new XElement("TestRun",
            new XElement("Results", rows.Select((r, i) => new XElement("UnitTestResult", new XAttribute("testId", i),
                new XAttribute("testName", r.Name), new XAttribute("outcome", r.Outcome)))),
            new XElement("TestDefinitions", rows.Select((r, i) => new XElement("UnitTest", new XAttribute("id", i),
                new XAttribute("storage", assembly + ".dll"), new XElement("TestMethod",
                    new XAttribute("className", assembly), new XAttribute("name", r.FullyQualifiedName[(r.FullyQualifiedName.LastIndexOf('.') + 1)..]))))),
            new XElement("ResultSummary", new XAttribute("outcome", "Completed"), new XElement("Counters",
                new XAttribute("total", rows.Length), new XAttribute("executed", rows.Length),
                new XAttribute("passed", rows.Count(r => r.Outcome == "Passed")), new XAttribute("failed", rows.Count(r => r.Outcome == "Failed")),
                new XAttribute("error", 0), new XAttribute("aborted", 0), new XAttribute("timeout", 0))))
            .Save(Path.Combine(directory, assembly + ".trx"));
    }
    // A blame sequence log with each test unfinished unless named as done, as the retired watchdog-logs.ps1 fixture wrote it.
    static void Sequence(string directory, params (string Name, bool Done)[] tests)
    {
        Directory.CreateDirectory(directory);
        new XElement("TestSequence", tests.Select(t => new XElement("Test", new XAttribute("Name", t.Name), new XAttribute("DisplayName", t.Name),
            new XAttribute("Source", @"C:\work\bin\Example.Tests.dll"), new XAttribute("Completed", t.Done ? "True" : "False"))))
            .Save(Path.Combine(directory, $"Sequence_{Guid.NewGuid():N}.xml"));
    }
    static void First(string directory, bool otherFails = false)
    {
        Trx(directory, "Example.Tests", Row, Sibling);
        Trx(directory, "Other.Tests", new ProductTrxCase("Other.Tests", "Other.Tests.Case", "Other.Tests.Case", otherFails ? "Failed" : "Passed"));
    }
    // The fault the script injected with a throwing Get-WatchdogKill, made real: a results file the check cannot open.
    void Lock(string path) => locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
    int Run(Func<int, string, string, (int Exit, string Output)> attempt)
    {
        foreach (var name in new[] { "Example.Tests", "Other.Tests" })
            File.WriteAllText(Path.Combine(root, name + ".csproj"), "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(root, "all.slnx"), "<Solution><Project Path=\"Example.Tests.csproj\" /><Project Path=\"Other.Tests.csproj\" /></Solution>");
        try
        {
            return ProductTestRetry.Run(["--target", Path.Combine(root, "all.slnx"), "--results", Results], output,
                name => name == "GITHUB_STEP_SUMMARY" ? Summary : null, start =>
                {
                    calls.Add(start);
                    var args = start.ArgumentList.ToList();
                    return calls.Count == 1 ? attempt(1, Results, "") :
                        attempt(calls.Count, args[args.IndexOf("--results-directory") + 1], Path.GetFileNameWithoutExtension(args[1]));
                }, () => 32);
        }
        finally { locked?.Dispose(); locked = null; }
    }
    string[] Annotations() => [.. output.ToString().Split('\n').Select(line => line.TrimEnd('\r'))
        .Where(line => line.StartsWith("::error title=Inactivity watchdog::", StringComparison.Ordinal))];
    [Fact]
    public void A_hung_first_attempt_fails_naming_the_watchdog_and_the_test_and_is_annotated_once_with_no_retry()
    {
        Assert.NotEqual(0, Run((_, directory, _) =>
        {
            First(directory);
            Sequence(Path.Combine(directory, "blame"), ("Example.Tests.Stuck", false));
            return (1, Killed + "\n" + Crash);
        }));
        Assert.Single(calls);
        Assert.StartsWith("::error title=Inactivity watchdog::" + Says + "Example.Tests.Stuck [Example.Tests]", Assert.Single(Annotations()));
        Assert.Contains("Watchdog killed a test host. Not retried.", output.ToString());
    }
    [Fact]
    public void A_crashed_first_attempt_without_the_watchdog_message_is_refused_as_before_and_not_annotated()
    {
        Assert.NotEqual(0, Run((_, directory, _) =>
        {
            First(directory);
            Sequence(Path.Combine(directory, "blame"), ("Example.Tests.Stuck", false));
            return (1, Crash);
        }));
        Assert.Single(calls);
        Assert.Contains("Test/coverage command reported a non-test error; refusing recovery.", output.ToString());
        Assert.Empty(Annotations());
    }
    [Fact]
    public void A_hung_retry_is_annotated_with_the_watchdog_and_the_test()
    {
        Assert.NotEqual(0, Run((attempt, directory, project) =>
        {
            if (attempt == 1) { First(directory); return (1, ""); }
            Trx(directory, project, Row with { Outcome = "Passed" });
            Sequence(Path.Combine(directory, "blame"), ("Example.Tests.StuckAgain", false));
            return (1, Killed + "\n" + Crash);
        }));
        Assert.Equal(2, calls.Count);
        Assert.StartsWith("::error title=Inactivity watchdog::" + Says + "Example.Tests.StuckAgain", Assert.Single(Annotations()));
    }
    [Fact]
    public void A_later_silent_failed_retry_is_not_given_the_earlier_projects_kill()
    {
        Assert.NotEqual(0, Run((attempt, directory, project) =>
        {
            if (attempt == 1) { First(directory, otherFails: true); return (1, ""); }
            var rows = project == "Other.Tests" ? new ProductTrxCase("Other.Tests", "Other.Tests.Case", "Other.Tests.Case", "Passed") : Row with { Outcome = "Passed" };
            Trx(directory, project, rows);
            if (attempt == 3) return (1, "");
            Sequence(Path.Combine(directory, "blame"), ("Example.Tests.StuckAgain", false));
            return (1, Killed + "\n" + Crash);
        }));
        Assert.Equal(3, calls.Count);
        Assert.Single(Annotations());
    }
    [Fact]
    public void A_broken_kill_check_on_the_first_attempt_stays_red_and_retries_nothing()
    {
        Assert.Equal(1, Run((_, directory, _) =>
        {
            First(directory);
            Lock(Path.Combine(directory, "Other.Tests.trx"));
            return (1, "");
        }));
        Assert.Single(calls);
        Assert.Contains("product-test-retry: ", output.ToString());
        Assert.False(File.Exists(Summary));
    }
    [Fact]
    public void A_broken_kill_check_on_the_retry_stays_red_without_a_third_attempt()
    {
        Assert.Equal(1, Run((attempt, directory, project) =>
        {
            if (attempt == 1) { First(directory); return (1, ""); }
            Trx(directory, project, Row with { Outcome = "Passed" });
            Lock(Path.Combine(directory, project + ".trx"));
            return (1, "");
        }));
        Assert.Equal(2, calls.Count);
        Assert.Contains("product-test-retry: ", output.ToString());
        // The fault ends the run in the check, before an ordinary failed retry would be recorded.
        Assert.DoesNotContain("Retry failed; job remains failed.", output.ToString());
        Assert.DoesNotContain("Retry passed", File.ReadAllText(Summary));
    }
    [Fact]
    public void Words_or_the_whole_message_quoted_by_a_failing_test_are_not_a_watchdog_kill()
    {
        var logs = Path.Combine(root, "watchdog-logs");
        Sequence(Path.Combine(logs, "a"), ("Example.Tests.Done", true), ("Example.Tests.Stuck", false));
        Assert.Single(TestReport.Watchdog([], logs, Killed));
        Assert.Empty(TestReport.Watchdog([], logs, "Assert failed: The specified inactivity time of 5 minutes has elapsed"));
        Assert.Empty(TestReport.Watchdog([], logs, "   Expected: " + Killed));
    }
    [Theory]
    [InlineData(1339, 2, "Passed", 0)]
    [InlineData(3450, 0, "Passed", 0)]
    [InlineData(1339, 2, "Failed", 1)]
    public void Adapter_shaped_TRX_with_one_failure_retries_once_and_a_second_failure_stays_red(int passed, int skipped, string retried, int exit)
    {
        Assert.Equal(exit, Run((attempt, directory, project) =>
        {
            if (attempt == 1)
            {
                AdapterTrxFixtureCommand.Write(directory, Row.Name, passed, skipped);
                Trx(directory, "Other.Tests", new ProductTrxCase("Other.Tests", "Other.Tests.Case", "Other.Tests.Case", "Passed"));
                return (1, "");
            }
            Trx(directory, project, Row with { Outcome = retried });
            return (0, "");
        }));
        Assert.Equal(2, calls.Count);
        var retry = calls[1].ArgumentList.ToList();
        Assert.Equal(Path.Combine(root, "Example.Tests.csproj"), retry[1]);
        Assert.Equal("FullyQualifiedName=Example.Tests.Theory", retry[retry.IndexOf("--filter") + 1]);
    }
}

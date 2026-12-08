namespace AgentBridge.Quality.Tests;

public sealed class TestReportTests : IDisposable
{
    readonly string root = Fixture.ScratchFolder();
    public void Dispose() => Fixture.Delete(root);
    void Write(string path, string text)
    {
        path = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
    (string Summary, string Errors) Run()
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        Assert.Equal(0, TestReport.Run(new() { ["repo"] = root, ["results"] = root,
            ["coverage-summary"] = Path.Combine(root, "summary.json"), ["slowest"] = "1" }, output, errors));
        return (output.ToString().Replace("\r\n", "\n"), errors.ToString());
    }
    void Trx(string file, string start, string finish, string message = "", string logs = "") =>
        Write(file, $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Times start="{start}" finish="{finish}"/>
            <TestDefinitions><UnitTest storage="example.tests.dll"><TestMethod codeBase="Example.Tests.dll"/></UnitTest></TestDefinitions>
            <Results><UnitTestResult testName="Slow|test" outcome="Passed" duration="00:00:02.500"/><UnitTestResult testName="skip" outcome="NotExecuted" duration="bad"/></Results>
            <ResultSummary><Counters total="2" passed="1" failed="0" notExecuted="0"/><RunInfos><RunInfo><Text>{message}</Text></RunInfo></RunInfos>
            <CollectorDataEntries><Collector><UriAttachments>{logs}</UriAttachments></Collector></CollectorDataEntries></ResultSummary></TestRun>
            """);
    [Fact]
    public void Coverage_counts_skips_wall_span_and_slowest_rows_keep_the_report_contract()
    {
        Write("src/Product/Product.csproj", "<Project><PropertyGroup><AssemblyName>renamed</AssemblyName></PropertyGroup></Project>");
        Write("tests/Example.Tests/Example.Tests.csproj", "<Project/>");
        Write("summary.json", """{"coverage":{"assemblies":[{"name":"renamed","coverage":80,"coveredlines":8,"coverablelines":10}]},"summary":{"linecoverage":80,"branchcoverage":50,"coveredlines":8,"coverablelines":10}}""");
        Trx("a.trx", "2026-01-01T00:00:00Z", "2026-01-01T00:00:04Z");
        Trx("b.trx", "2026-01-01T00:00:02Z", "2026-01-01T00:00:05Z");
        Write("broken.trx", "<");
        var (summary, errors) = Run();
        Assert.StartsWith("## .NET tests\n\n### Coverage\n\n| Project | Assembly | Line % | Branch % | Lines covered |\n", summary);
        Assert.Contains("| Product | renamed | 80 | n/a | 8 / 10 |", summary);
        Assert.Contains("| **All** | | **80** | **50** | 8 / 10 |", summary);
        Assert.Contains("| Example.Tests | 2 | 1 | 0 | 1 | 4.0 s |", summary);
        Assert.Contains("| **All** | **4** | **2** | **0** | **2** | **5.0 s** wall |", summary);
        Assert.Single(summary.Split('\n'), x => x.Contains("Slow\\|test"));
        Assert.Contains("_Not read: broken.trx:", summary);
        Assert.Empty(errors);
        using var cli = new StringWriter();
        Assert.Equal(0, Program.Run(["test-report", "--repo", root, "--results", root, "--title", "CI report", "--slowest", "0"], cli));
        Assert.StartsWith("## CI report", cli.ToString());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_or_corrupt_inputs_are_reported_without_hiding_other_results(bool corrupt)
    {
        if (corrupt) { Write("summary.json", "{"); Write("bad.trx", "<"); }
        var report = Run().Summary;
        Assert.Contains(corrupt ? "_The coverage summary could not be read:" : "_No coverage summary:", report);
        Assert.Contains("_No TRX files: the tests did not get far enough to write them._", report);
        Assert.Contains("_None recorded._", report);
        if (corrupt) Assert.Contains("_Not read: bad.trx:", report);
    }
    [Theory]
    [InlineData("""{"coverage":{"assemblies":{}}}""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"coverage":[]}""")]
    [InlineData("""{"coverage":{"assemblies":[42]}}""")]
    [InlineData("""{"summary":[]}""")]
    public void Invalid_coverage_shapes_keep_counts_timing_and_slowest_results(string coverage)
    {
        Write("summary.json", coverage);
        Trx("a.trx", "2026-01-01T00:00:00Z", "2026-01-01T00:00:04Z");
        var (summary, errors) = Run();
        Assert.Contains("_The coverage summary could not be read:", summary);
        Assert.Contains("| example.tests | 2 | 1 | 0 | 1 | 4.0 s |", summary);
        Assert.Contains("| **All** | **2** | **1** | **0** | **1** | **4.0 s** wall |", summary);
        Assert.Contains("| 2.5 s | Passed | example.tests | Slow\\|test |", summary);
        Assert.Empty(errors);
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Watchdog_kills_are_paired_or_unknown_and_annotate_stderr_but_crashes_do_not(bool killed, bool paired)
    {
        Trx("a.trx", "2026-01-01T00:00:00Z", "2026-01-01T00:00:04Z",
            killed ? "Data collector 'Blame' message: The specified inactivity time of 5 minutes has elapsed" : "crash",
            paired ? """<UriAttachment><A href="logs/Sequence_one.xml"/></UriAttachment>""" : "");
        Write("Sequence_one.xml", """<TestSequence><Test Name="Example.Stuck%&lt;" Source="Example.Tests.dll" Completed="False"/></TestSequence>""");
        var (summary, errors) = Run();
        Assert.Equal(killed, summary.Contains("### Killed by the inactivity watchdog"));
        Assert.Equal(killed, errors.StartsWith("::error title=Inactivity watchdog::"));
        Assert.DoesNotContain("::error", summary);
        if (killed) Assert.Contains(paired ? "Example.Stuck%&lt; [Example.Tests]" : "unknown [Example.Tests]", summary);
        if (paired) Assert.Contains("Example.Stuck%25<", errors);
    }
}

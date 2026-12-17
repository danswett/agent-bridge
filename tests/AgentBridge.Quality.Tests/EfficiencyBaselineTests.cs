using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit.Abstractions;

namespace AgentBridge.Quality.Tests;

public class EfficiencyBaselineTests(ITestOutputHelper output)
{
    static string Root => ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    static Dictionary<string, EfficiencyBaseline.Target> Targets() => new()
    {
        ["host"] = new(42), ["desktop"] = new(null, "No desktop fixture."),
        ["pwa"] = new(null, "No browser collector.")
    };

    [Theory]
    [InlineData("elapsed")]
    [InlineData("exit")]
    [InlineData("replacement")]
    [InlineData("readonly")]
    [InlineData("no-survivors")]
    [InlineData("partial")]
    [InlineData("ambiguous")]
    [InlineData("metric-values")]
    [InlineData("entrypoint")]
    public void The_baseline_contract_holds_for_each_fixture(string scenario)
    {
        var fixture = JsonSerializer.Deserialize<EfficiencyBaseline.Snapshot[]>(
            File.ReadAllText(Path.Combine(Root, "tests", "fixtures", "efficiency", "process.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var targets = Targets();
        double seconds = 0;
        var index = 0;
        if (scenario == "replacement") fixture[^1] = fixture[^1] with { Identity = "42/reused" };
        if (scenario == "no-survivors")
            fixture[^1] = fixture[^1] with { Threads = fixture[^1].Threads!.Select(t => t with { Identity = t.Identity + "/new" }).ToArray() };
        if (scenario == "ambiguous")
        {
            targets["desktop"] = EfficiencyBaseline.Resolve(0, "AgentBridge", _ => [1, 2]);
            Assert.Contains("--desktop-process-id", targets["desktop"].Unavailable);
            Assert.Contains("--host-process-id", EfficiencyBaseline.Resolve(0, "agent-bridge-host", _ => [1, 2]).Unavailable);
            Assert.Contains("--desktop-process-id", EfficiencyBaseline.Resolve(0, "AgentBridge", _ => throw new Win32Exception(5)).Unavailable);
            Assert.Contains("--host-process-id", EfficiencyBaseline.Resolve(0, "agent-bridge-host", _ => []).Unavailable);
        }
        var result = EfficiencyBaseline.Collect(10, 3, targets, _ =>
        {
            var i = index++;
            return scenario == "exit" || (scenario == "partial" && i == 1)
                ? new() { Unavailable = new() { ["process"] = "Process temporarily unreadable." } } : fixture[i];
        }, () => seconds, s => seconds += s + 1,
            () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds));
        EfficiencyBaseline.Validate(result);
        Assert.True(string.CompareOrdinal((string?)result["endUtc"], (string?)result["startUtc"]) >= 0);
        foreach (var name in new[] { "host", "desktop", "pwa" })
            foreach (var metric in new[] { "gcAllocationBytesPerSecond", "network" })
            {
                Assert.Null(result["targets"]![name]![metric]);
                Assert.False(string.IsNullOrWhiteSpace((string?)result["targets"]![name]!["unavailable"]![metric]));
            }
        var host = result["targets"]!["host"]!;
        if (scenario is "exit" or "replacement" or "partial")
        {
            Assert.Null(host["cpuSecondsPerMinute"]);
            Assert.False(string.IsNullOrWhiteSpace((string?)host["unavailable"]!["process"]));
            if (scenario == "partial") Assert.Equal(("partial", 3), ((string?)host["status"], (int)host["sampleCount"]!));
        }
        else
        {
            Assert.Equal((4, 11d), ((int)result["sampleCount"]!, (double)result["elapsedSeconds"]!));
            Assert.Equal(180d / 11, (double)host["cpuSecondsPerMinute"]!, 6);
            Assert.Equal((400L, 800L), ((long)host["workingSetBytes"]!, (long)host["privateBytes"]!));
            var threads = host["topThreads"]!.AsArray();
            if (scenario == "no-survivors") Assert.Empty(threads);
            else
            {
                Assert.Single(threads);
                Assert.Equal((8, 2d), ((int)threads[0]!["id"]!, (double)threads[0]!["cpuSeconds"]!));
            }
        }
        foreach (var name in new[] { "desktop", "pwa" }) Assert.Equal("unavailable", (string?)result["targets"]![name]!["status"]);
        if (scenario == "ambiguous") Assert.Contains("Multiple AgentBridge", (string?)result["targets"]!["desktop"]!["unavailable"]!["process"]);
        if (scenario == "metric-values")
        {
            host["gcAllocationBytesPerSecond"] = 12.5;
            host["network"] = JsonNode.Parse("""{"endpoints":[{"endpoint":"relay","bytesInPerMinute":20,"bytesOutPerMinute":10,"requestsPerMinute":1}]}""");
            EfficiencyBaseline.Validate(result);
            host["network"]!["endpoints"]![0]!["unexpected"] = 1;
            Assert.Throws<InvalidOperationException>(() => EfficiencyBaseline.Validate(result));
        }
        if (scenario == "readonly")
        {
            const string forbidden = @"\bProcess\s*\.\s*Start\s*\(|\.\s*(Kill|Terminate|Suspend|Attach|Start)\s*\(|ProcessStartInfo|\bpwsh\b|\bpowershell\b";
            Assert.DoesNotMatch(forbidden, File.ReadAllText(Path.Combine(Root, "tools", "AgentBridge.Quality", "EfficiencyBaseline.cs")));
            foreach (var bad in new[] { "Process.Start(command)", "p.Kill()", "new ProcessStartInfo(command)" })
                Assert.Matches(forbidden, bad);
        }
        if (scenario == "entrypoint") CheckEntrypoint();
        output.WriteLine($"PASS: {scenario}");
    }

    static void CheckEntrypoint()
    {
        var dir = Directory.CreateTempSubdirectory("efficiency-").FullName;
        var calls = 0;
        JsonObject Collect(double duration, double interval, Dictionary<string, EfficiencyBaseline.Target> targets)
        {
            calls++;
            throw new InvalidOperationException("Sampling started before OutputPath validation.");
        }
        var options = new Dictionary<string, string>
        {
            ["duration-seconds"] = "0.01", ["sample-interval-seconds"] = "0.01",
            ["host-process-id"] = int.MaxValue.ToString(), ["desktop-process-id"] = int.MaxValue.ToString()
        };
        try
        {
            var path = Path.Combine(dir, "nested", "baseline.json");
            options["output-path"] = path;
            using var stdout = new StringWriter();
            Assert.Equal(0, Program.Run(["efficiency-baseline", .. options.SelectMany(o => new[] { "--" + o.Key, o.Value })], stdout));
            Assert.Equal(0, Program.Run(["efficiency-baseline", "-durationseconds", "0.01", "-SampleIntervalSeconds", "0.01",
                "-OutputPath", path, "-HostProcessId", int.MaxValue.ToString(), "-desktopprocessid", int.MaxValue.ToString()], stdout));
            Assert.Equal("", stdout.ToString());
            Assert.Single(Directory.GetFiles(dir, "*", SearchOption.AllDirectories));
            var actual = JsonNode.Parse(File.ReadAllText(path))!;
            EfficiencyBaseline.Validate(actual);
            foreach (var name in new[] { "host", "desktop" })
            {
                Assert.Equal("unavailable", (string?)actual["targets"]![name]!["status"]);
                Assert.Contains("Process unavailable:", (string?)actual["targets"]![name]!["unavailable"]!["process"]);
            }
            using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            foreach (var invalid in new[] { dir, path })
            {
                options["output-path"] = invalid;
                var failure = Record.Exception(() => EfficiencyBaseline.Run(options, Collect));
                Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
                Assert.Equal(0, calls);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("--duration-seconds", "NaN")]
    [InlineData("--duration-seconds", "86401")]
    [InlineData("--sample-interval-seconds", "0")]
    [InlineData("--sample-interval-seconds", "3601")]
    [InlineData("--host-process-id", "-1")]
    [InlineData("--desktop-process-id", "2147483648")]
    public void Invalid_arguments_are_rejected_before_sampling(string option, string value)
        => Assert.Throws<ArgumentException>(() => Program.Run(["efficiency-baseline", "--output-path", "unused.json", option, value], TextWriter.Null));

    [Fact]
    public void Missing_output_is_rejected_without_loading_the_catalog()
        => Assert.Throws<ArgumentException>(() => Program.Run(["efficiency-baseline"], TextWriter.Null));

    [Theory]
    [InlineData("-HostProcessId")]
    [InlineData("-DesktopProcessId")]
    public void The_preserved_explicit_id_hints_are_accepted_by_the_native_cli(string hint)
    {
        var error = Assert.Throws<ArgumentException>(() => Program.Run(["efficiency-baseline", hint, "42"], TextWriter.Null));
        Assert.Equal("--output-path is required.", error.Message);
    }

    [Theory]
    [InlineData("-OutputPath", "-HostProcessId")]
    [InlineData("-OutputPath", "-desktopprocessid")]
    [InlineData("--output-path", "-HostProcessId")]
    [InlineData("-OutputPath", "--host-process-id")]
    [InlineData("-HostProcessId", "-OutputPath")]
    public void Adjacent_options_never_consume_an_alias_as_a_value(string option, string next)
    {
        var error = Assert.Throws<ArgumentException>(() => Program.Run(["efficiency-baseline", option, next], TextWriter.Null));
        Assert.Equal(option is "-HostProcessId" ? "--host-process-id needs a value." : "--output-path needs a value.", error.Message);
    }

    public static IEnumerable<object[]> RepeatedOptions()
    {
        foreach (var (native, alias) in new[]
        {
            ("--output-path", "-OutputPath"), ("--duration-seconds", "-DurationSeconds"),
            ("--sample-interval-seconds", "-SampleIntervalSeconds"), ("--host-process-id", "-HostProcessId"),
            ("--desktop-process-id", "-DesktopProcessId")
        })
            foreach (var (first, second) in new[] { (native, native), (alias, alias.ToLowerInvariant()), (native, alias) })
                foreach (var existing in new[] { false, true })
                    yield return [native, first, second, existing];
    }

    [Theory]
    [MemberData(nameof(RepeatedOptions))]
    public void Repeated_normalized_options_are_refused_without_changing_output(
        string native, string first, string second, bool existing)
    {
        var dir = Directory.CreateTempSubdirectory("efficiency-").FullName;
        var path = Path.Combine(dir, "first.json");
        var other = Path.Combine(dir, "second.json");
        const string sentinel = "Existing baseline must survive.";
        try
        {
            if (existing)
            {
                File.WriteAllText(path, sentinel);
                File.WriteAllText(other, sentinel);
            }
            string[] args = native == "--output-path"
                ? [first, path, second, other]
                : ["--output-path", path, first, "1", second, "1"];
            var runs = 0;
            var error = Assert.Throws<ArgumentException>(() => EfficiencyBaseline.Dispatch(args, _ => { runs++; return 0; }));
            Assert.Equal($"{native} may only be specified once.", error.Message);
            Assert.Equal(0, runs);
            // An unfixed dispatcher must fail validation rather than sample any real process.
            string[] safeArgs = native == "--duration-seconds" ? args : [.. args, "--duration-seconds", "NaN"];
            var cliError = Assert.Throws<ArgumentException>(() => Program.Run(["efficiency-baseline", .. safeArgs], TextWriter.Null));
            Assert.Equal(error.Message, cliError.Message);
            if (existing)
            {
                Assert.Equal(sentinel, File.ReadAllText(path));
                Assert.Equal(sentinel, File.ReadAllText(other));
            }
            Assert.Equal(existing ? 2 : 0, Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("--output-path", "--output-path")]
    [InlineData("-OutputPath", "-outputpath")]
    [InlineData("--output-path", "-OutputPath")]
    public void Repeating_an_empty_value_still_refuses_the_duplicate(string first, string second)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            EfficiencyBaseline.Dispatch([first, "", second, "unused.json"], _ => throw new InvalidOperationException("Command ran.")));
        Assert.Equal("--output-path may only be specified once.", error.Message);
    }

    [Theory]
    [InlineData("--output-path", "--output-path")]
    [InlineData("-OutputPath", "-outputpath")]
    [InlineData("--output-path", "-OutputPath")]
    public void Repeating_an_option_without_its_value_preserves_the_missing_value_refusal(string first, string second)
    {
        var error = Assert.Throws<ArgumentException>(() => Program.Run(["efficiency-baseline", first, "unused.json", second], TextWriter.Null));
        Assert.Equal("--output-path needs a value.", error.Message);
    }

    [Fact]
    public void A_directory_output_reports_a_cli_error_instead_of_crashing()
    {
        var dir = Directory.CreateTempSubdirectory("efficiency-").FullName;
        try { Assert.Equal(2, Program.Main(["efficiency-baseline", "--output-path", dir])); }
        finally { Directory.Delete(dir); }
    }

    [Theory]
    [InlineData(0, 3, 1, "unavailable")]
    [InlineData(-1, 3, 2, "unavailable")]
    [InlineData(1, 1, 2, "unavailable")]
    [InlineData(1, 3, 2, "available")]
    public void Invalid_endpoints_never_look_idle_and_missing_threads_do_not_invalidate_cpu(double elapsed, double cpu, int count, string status)
    {
        var first = new EfficiencyBaseline.Snapshot { Identity = "42/start", CpuSeconds = 2, BuildVersion = null };
        var last = first with { CpuSeconds = cpu, Unavailable = new() { ["buildVersion"] = "Version unreadable." } };
        var samples = new[] { new EfficiencyBaseline.Sample(0, first), new EfficiencyBaseline.Sample(elapsed, last) };
        var result = EfficiencyBaseline.ConvertTarget(new(42), samples.Take(count).ToArray());
        Assert.Equal(status, (string?)result["status"]);
        if (status == "available")
        {
            Assert.Equal(60d, (double)result["cpuSecondsPerMinute"]!);
            Assert.Null(result["topThreads"]);
            Assert.Equal("Version unreadable.", (string?)result["unavailable"]!["buildVersion"]);
            Assert.Contains("endpoint", (string?)result["unavailable"]!["topThreads"]);
        }
        else Assert.Null(result["cpuSecondsPerMinute"]);
    }
}

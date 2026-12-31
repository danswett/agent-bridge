using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

public sealed class ProductTestShardsTests : IDisposable
{
    readonly string root = Fixture.ScratchFolder();
    readonly ConcurrentBag<ProcessStartInfo> calls = [];
    readonly StringWriter output = new();
    string Results => Path.Combine(root, "results");
    string Summary => Path.Combine(root, "summary.md");
    public void Dispose() => Fixture.Delete(root);

    int Run(bool windows = false, int shard = 1, string scenario = "", string filter = "Category!=Process", bool windowsArm64 = false, string? knownFlakes = null)
    {
        var names = new[] { "Example.Tests", "Whole.Tests", "Empty.Tests", "New.Tests" };
        foreach (var name in names.Append("Unselected.Tests"))
            File.WriteAllText(Path.Combine(root, name + ".csproj"), "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
        var solution = Path.Combine(root, "all.slnx");
        new XElement("Solution", names.Append("Unselected.Tests").Select(n => new XElement("Project", new XAttribute("Path", n + ".csproj")))).Save(solution);
        var target = Path.Combine(root, "selected.slnf");
        File.WriteAllText(target, JsonSerializer.Serialize(new { solution = new { path = "all.slnx", projects = names.Select(n => n + ".csproj") } }));
        var plan = Path.Combine(root, "plan.json");
        File.WriteAllText(plan, """{"shards":4,"projects":{"Example.Tests":{"1":["Example.Cases"]}},"whole":{"1":["Whole.Tests"],"2":["Empty.Tests"]}}""");
        if (scenario == "stale") Directory.CreateDirectory(Results);
        string? Env(string name) => name == "GITHUB_STEP_SUMMARY" ? (scenario == "summary" ? root : Summary) :
            name == "RUNNER_ENVIRONMENT" && scenario == "cap" ? "self-hosted" :
            name == "AB_TEST_THREADS" && scenario == "cap" ? "1" : name == KnownFlakes.Variable ? knownFlakes : null;
        return ProductTestShards.Run(["--target", scenario == "solution" ? solution : target, "--plan", plan, "--shard", shard.ToString(),
            "--of", scenario == "count" ? "3" : "4", "--filter", filter, "--results", Results], output, Env, start =>
        {
            calls.Add(start);
            Assert.Equal("dotnet", start.FileName);
            Assert.DoesNotContain(start.ArgumentList, a => a.Contains(".ps1", StringComparison.Ordinal));
            if (start.ArgumentList[0] == "test")
            {
                Assert.True(windows || knownFlakes is not null);
                var retryArgs = start.ArgumentList.ToList();
                if (scenario != "retry-six") Assert.Equal("FullyQualifiedName=Example.Cases.Works", retryArgs[retryArgs.IndexOf("--filter") + 1]);
                Assert.Contains("--blame-hang", retryArgs);
                Assert.Equal("none", retryArgs[retryArgs.IndexOf("--blame-hang-dump-type") + 1]);
                Trx(retryArgs[retryArgs.IndexOf("--results-directory") + 1], Path.GetFileNameWithoutExtension(retryArgs[1]),
                    scenario == "retry-six" ? scenario : "", retried: true);
                return (0, "");
            }
            if (start.ArgumentList.Contains("merge"))
            {
                if (scenario == "merge-exit") return (2, "");
                if (scenario != "merge-missing") File.WriteAllText(Path.Combine(Results, "coverage.cobertura.xml"), "<coverage />");
                return (0, "");
            }
            var args = start.ArgumentList.ToList();
            Assert.Contains("--no-build", args[^1]);
            Assert.Contains("--blame-crash", args[^1]);
            Assert.Contains("--blame-hang-timeout", args[^1]);
            var command = Regex.Matches(args[^1], "\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToArray();
            Assert.Contains("Release", command);
            Assert.Contains(windows && windowsArm64 ? "12m" : "5m", command);
            Assert.Contains("--blame-hang", command);
            Assert.Equal("none", command[Array.IndexOf(command, "--blame-hang-dump-type") + 1]);
            var directory = command[Array.IndexOf(command, "--results-directory") + 1];
            var selection = JsonDocument.Parse(File.ReadAllText(command[1]));
            using (selection)
            {
                Assert.Equal(solution, selection.RootElement.GetProperty("solution").GetProperty("path").GetString());
                var project = Assert.Single(selection.RootElement.GetProperty("solution").GetProperty("projects").EnumerateArray()).GetString()!;
                var assembly = Path.GetFileNameWithoutExtension(project);
                Assert.DoesNotContain("Empty.Tests", assembly, StringComparison.Ordinal);
                if (scenario != "solution") Assert.DoesNotContain("Unselected.Tests", assembly, StringComparison.Ordinal);
                var choice = ShardPlanFile.Parse(File.ReadAllText(plan)).For(assembly, shard);
                var expected = choice.Run == ShardRun.All ? filter : filter.Length > 0 ? $"({filter})&({choice.Filter})" : choice.Filter;
                if (expected?.Length > 0) Assert.Equal(expected, command[Array.IndexOf(command, "--filter") + 1]);
                else Assert.DoesNotContain("--filter", command);
                if (scenario == "cap") Assert.Equal("1", start.Environment["DOTNET_PROCESSOR_COUNT"]);
                Directory.CreateDirectory(directory);
                if (scenario != "coverage") File.WriteAllText(Path.Combine(directory, "coverage.cobertura.xml"), "<coverage />");
                if (scenario != "trx") Trx(directory, scenario == "foreign" ? "Foreign.Tests" : assembly, scenario);
                if (windows) File.WriteAllText(start.Environment["GITHUB_STEP_SUMMARY"]!, assembly + "\n");
                if (scenario == "retry" && assembly == "Example.Tests" || scenario == "retry-six" && assembly is "Example.Tests" or "Whole.Tests") return (1, "");
            }
            if (scenario == "start") throw new System.ComponentModel.Win32Exception("fake start refusal");
            return (scenario == "exit" ? 2 : 0, "");
        }, windows, () => 32, () => windowsArm64);
    }

    static void Trx(string directory, string assembly, string scenario, bool retried = false)
    {
        Directory.CreateDirectory(directory);
        var empty = scenario == "empty";
        var six = scenario == "retry-six" && assembly is "Example.Tests" or "Whole.Tests";
        var failed = !retried && (six || scenario == "retry" && assembly == "Example.Tests");
        string[] methods = empty ? [] : six ? ["Works0", "Works1", "Works2"] : ["Works"];
        new XElement("TestRun",
            new XElement("Results", methods.Select((m, i) => new XElement("UnitTestResult", new XAttribute("testId", i),
                new XAttribute("testName", "Example.Cases." + m), new XAttribute("outcome", failed ? "Failed" : "Passed")))),
            new XElement("TestDefinitions", methods.Select((m, i) => new XElement("UnitTest", new XAttribute("id", i),
                new XAttribute("storage", assembly.ToLowerInvariant() + ".dll"),
                new XElement("TestMethod", new XAttribute("className", "Example.Cases"), new XAttribute("name", m))))),
            new XElement("ResultSummary", new XAttribute("outcome", "Completed"), new XElement("Counters",
                new XAttribute("total", methods.Length), new XAttribute("executed", methods.Length),
                new XAttribute("passed", failed ? 0 : methods.Length), new XAttribute("failed", failed ? methods.Length : 0), new XAttribute("error", 0),
                new XAttribute("aborted", 0), new XAttribute("timeout", scenario == "malformed" ? 1 : 0))))
            .Save(Path.Combine(directory, "tests.trx"));
    }

    [Theory]
    [InlineData(false, 1, "Category!=Process", false)]
    [InlineData(true, 1, "Category!=Process", false)]
    [InlineData(false, 4, "", true)]
    [InlineData(true, 4, "", true)]
    public void Native_shards_select_the_same_projects_and_intersect_filters_on_both_platforms(bool windows, int shard, string filter, bool windowsArm64)
    {
        Assert.Equal(0, Run(windows, shard, filter: filter, windowsArm64: windowsArm64));
        Assert.Equal(3, calls.Count);
        var merge = Assert.Single(calls, c => c.ArgumentList.Contains("merge"));
        Assert.Equal(2, merge.ArgumentList.Count(a => a.EndsWith("coverage.cobertura.xml", StringComparison.Ordinal)) - 1);
        if (windows) Assert.Equal(2, File.ReadAllLines(Summary).Length);
    }

    [Theory]
    [InlineData("solution", false, 1)]
    [InlineData("empty", true, 1)]
    [InlineData("cap", true, 1)]
    [InlineData("", false, 3)]
    public void Whole_solutions_empty_intersections_self_hosted_caps_and_empty_shards_are_preserved(string scenario, bool windows, int shard)
    {
        Assert.Equal(0, Run(windows, shard, scenario));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(Results, "shard.json")));
        Assert.Equal(shard == 3 ? 0 : 2, manifest.RootElement.GetProperty("runningProjects").GetInt32());
        if (shard == 3) Assert.Empty(calls);
    }

    [Theory]
    [InlineData("count", 0)]
    [InlineData("stale", 0)]
    [InlineData("trx", 2)]
    [InlineData("foreign", 2)]
    [InlineData("malformed", 2)]
    [InlineData("coverage", 2)]
    [InlineData("exit", 3)]
    [InlineData("start", 2)]
    [InlineData("merge-exit", 3)]
    [InlineData("merge-missing", 3)]
    public void Missing_foreign_failed_and_stale_evidence_cannot_turn_a_shard_green(string scenario, int expectedCalls)
    {
        Assert.Equal(1, Run(scenario: scenario));
        Assert.Equal(expectedCalls, calls.Count);
        Assert.NotEmpty(output.ToString());
    }

    [Fact]
    public void Command_is_registered_and_refuses_unknown_or_duplicate_options_without_execution()
    {
        Assert.Equal(0, Program.Run(["product-test-shards", "--help"], output));
        Assert.Throws<ArgumentException>(() => ProductTestShards.Run(["--wat", "x"], output, _ => null, _ => throw new Exception(), false));
        Assert.Throws<ArgumentException>(() => ProductTestShards.Run(["--target", "x", "--target", "y"], output, _ => null, _ => throw new Exception(), false));
    }

    [Theory]
    [InlineData("coverage")]
    [InlineData("foreign")]
    [InlineData("summary")]
    public void Worker_summaries_survive_evidence_failure_and_publication_errors_fail_the_shard(string scenario)
    {
        Assert.Equal(1, Run(windows: true, scenario: scenario));
        if (scenario == "summary") Assert.Contains("product-test-shards:", output.ToString());
        else Assert.Equal(2, File.ReadAllLines(Summary).Length);
    }

    [Theory]
    [InlineData(false, 0, 4)]
    [InlineData(true, 0, 4)]
    [InlineData(true, 1, 1)]
    [InlineData(true, 2, 2)]
    [InlineData(false, 2, 2)]
    [InlineData(false, -1, 1)]
    public async Task Workers_obey_the_bound_and_dispatch_waiting_projects_when_any_worker_finishes(bool windows, int cap, int expected)
    {
        var names = Enumerable.Range(0, 24).Select(i => $"Project{i:00}.Tests").ToArray();
        foreach (var name in names)
            File.WriteAllText(Path.Combine(root, name + ".csproj"), "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
        var solution = Path.Combine(root, "workers.slnx");
        new XElement("Solution", names.Select(n => new XElement("Project", new XAttribute("Path", n + ".csproj")))).Save(solution);
        var plan = Path.Combine(root, "workers.json");
        File.WriteAllText(plan, JsonSerializer.Serialize(new { shards = 4, projects = new { }, whole = new Dictionary<string, string[]> { ["1"] = names } }));
        using var started = new BlockingCollection<string>();
        var gates = names.ToDictionary(n => n, _ => new ManualResetEventSlim());
        var executing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var peak = 0;
        string? Env(string name) => name == "GITHUB_STEP_SUMMARY" ? Summary : name == "RUNNER_ENVIRONMENT" && cap != 0 ? "self-hosted" :
            name == "AB_TEST_THREADS" && cap > 0 ? cap.ToString() : null;
        var run = Task.Factory.StartNew(() => ProductTestShards.Run(
            ["--target", solution, "--plan", plan, "--shard", "1", "--of", "4", "--results", Results],
            output, Env, start =>
            {
                executing.TrySetResult();
                if (start.ArgumentList.Contains("merge"))
                {
                    File.WriteAllText(Path.Combine(Results, "coverage.cobertura.xml"), "<coverage />");
                    return (0, "");
                }
                var command = Regex.Matches(start.ArgumentList[^1], "\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToArray();
                // A Linux runner without AB_TEST_THREADS: 8 CPUs over 2 runners gives each test host 4.
                if (cap < 0) Assert.Equal("4", start.Environment["DOTNET_PROCESSOR_COUNT"]);
                var assembly = names[int.Parse(Path.GetFileNameWithoutExtension(command[1]), System.Globalization.CultureInfo.InvariantCulture)];
                lock (gates) { active++; peak = Math.Max(peak, active); }
                started.Add(assembly);
                try { Assert.True(gates[assembly].Wait(TimeSpan.FromSeconds(30)), $"Worker {assembly} was not released."); }
                finally { lock (gates) active--; }
                var directory = command[Array.IndexOf(command, "--results-directory") + 1];
                Trx(directory, assembly, "");
                File.WriteAllText(Path.Combine(directory, "coverage.cobertura.xml"), "<coverage />");
                File.WriteAllText(start.Environment["GITHUB_STEP_SUMMARY"]!, assembly + "\n");
                return (0, "");
            }, windows, () => 32, linuxShare: () => (8, 2)), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        string Next()
        {
            Assert.True(started.TryTake(out var name, TimeSpan.FromSeconds(30)), "A free worker did not start a waiting project.");
            return name!;
        }
        try
        {
            await executing.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var running = Enumerable.Range(0, expected).Select(_ => Next()).ToArray();
            Assert.False(started.TryTake(out _, TimeSpan.FromMilliseconds(300)), "The worker bound was exceeded.");
            var fast = running[^1];
            for (var count = expected; count < names.Length; count++)
            {
                var completed = fast;
                gates[fast].Set();
                fast = Next();
                Assert.Contains(completed, File.ReadAllText(Summary));
            }
            gates[fast].Set();
            Assert.Equal(expected, peak);
        }
        finally
        {
            foreach (var gate in gates.Values) gate.Set();
            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                foreach (var gate in gates.Values) gate.Dispose();
            }
        }
        Assert.Equal(0, await run);
        Assert.Equal(names.Order(), File.ReadAllLines(Summary).Order());
    }

    [Theory]
    [InlineData(true, 0, 4)]
    [InlineData(false, 1, 3)]
    public void Only_Windows_retries_failed_cases_and_retains_each_workers_ledger(bool windows, int exit, int attempts)
    {
        Assert.Equal(exit, Run(windows, scenario: "retry"));
        Assert.Equal(attempts, calls.Count);
        if (windows) Assert.Contains("original failed TRX retained", File.ReadAllText(Summary));
    }

    [Theory]
    [InlineData("Example.Cases.Works", 0, 4)]
    [InlineData("Example.Cases.Other", 1, 3)]
    public void Linux_retries_failed_cases_only_when_main_hands_it_their_open_flaky_issues(string issue, int exit, int attempts)
    {
        var listed = KnownFlakes.Encode([new OpenIssue(7422, "Flaky: " + issue, "", [], "danswett")]);
        Assert.Equal(exit, Run(windows: false, scenario: "retry", knownFlakes: listed));
        Assert.Equal(attempts, calls.Count);
        Assert.Equal(exit == 0, output.ToString().Contains("passed on retry: Example.Cases.Works (issue #7422)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_Linux_shard_retries_no_more_than_five_known_flakes_across_its_projects()
    {
        var listed = KnownFlakes.Encode([new OpenIssue(7422, "Flaky: Example.Cases.Works0 Example.Cases.Works1 Example.Cases.Works2", "", [], "danswett")]);
        Assert.Equal(1, Run(windows: false, scenario: "retry-six", knownFlakes: listed));
        Assert.Single(calls, call => call.ArgumentList[0] == "test");
        Assert.Contains("More than 5 known flaky tests failed in this shard; not retried.", output.ToString());
        Assert.Contains("3 known flaky test(s) passed on retry", output.ToString());
    }

    const string GuardPlan = """{"shards":3,"projects":{"App.Tests":{"1":["AgentBridge.App.Tests.QuarantineTests"],"2":["AgentBridge.App.Tests.Other"]},"Host.Tests":{"1":["HostCase"]}}}""";
    static readonly string[] Guards = ["QuarantineTests", "InjectorArchitectureTests"];

    static IReadOnlyList<string> GuardScan(string assembly, string project) => assembly == "App.Tests"
        ? ["AgentBridge.App.Tests.QuarantineTests.Holds", "AgentBridge.App.Tests.Other.Works", "AgentBridge.App.Tests.Rest.Works"]
        : ["HostCase.Works", "InjectorArchitectureTests.Layers", "Ns.Outer+InjectorArchitectureTests.Nested"];

    [Theory]
    [InlineData(1, "Cat", "App.Tests=(Cat)&(FullyQualifiedName~AgentBridge.App.Tests.QuarantineTests.)&(FullyQualifiedName~AgentBridge.App.Tests.QuarantineTests.)",
        "(Cat)&FullyQualifiedName!~AgentBridge.App.Tests.QuarantineTests.")]
    [InlineData(1, "", "App.Tests=(FullyQualifiedName~AgentBridge.App.Tests.QuarantineTests.)&(FullyQualifiedName~AgentBridge.App.Tests.QuarantineTests.)",
        "FullyQualifiedName!~AgentBridge.App.Tests.QuarantineTests.")]
    [InlineData(2, "Cat", "", "Cat")]
    [InlineData(3, "Cat", "Host.Tests=(Cat)&(FullyQualifiedName!~HostCase.)&(FullyQualifiedName~InjectorArchitectureTests.|FullyQualifiedName~Ns.Outer+InjectorArchitectureTests.)",
        "(Cat)&FullyQualifiedName!~InjectorArchitectureTests.&FullyQualifiedName!~Ns.Outer+InjectorArchitectureTests.")]
    public void First_classes_run_where_the_plan_routes_them_and_leave_the_rest_of_the_shard_excluding_them(int shard, string filter, string guards, string rest)
    {
        var projects = new Dictionary<string, string> { ["App.Tests"] = "app.csproj", ["Host.Tests"] = "host.csproj" };
        var (found, after) = ProductTestShards.FirstClasses(ShardPlanFile.Parse(GuardPlan), shard, projects, filter, Guards, GuardScan);
        Assert.Equal(guards, string.Join(";", found.Select(g => $"{g.Key}={g.Value}")));
        Assert.Equal(rest, after);
    }

    [Fact]
    public void A_first_class_in_two_projects_runs_in_each_with_its_own_term()
    {
        var plan = ShardPlanFile.Parse("""{"shards":2,"projects":{}}""");
        var projects = new Dictionary<string, string> { ["A.Tests"] = "a.csproj", ["B.Tests"] = "b.csproj", ["C.Tests"] = "c.csproj" };
        var (found, rest) = ProductTestShards.FirstClasses(plan, 2, projects, "", Guards, (assembly, _) => assembly == "C.Tests" ? ["C.Case.Works"] : [$"{assembly[0]}.QuarantineTests.Holds"]);
        Assert.Equal(["A.Tests", "B.Tests"], found.Keys.Order());
        Assert.Equal("(FullyQualifiedName~A.QuarantineTests.)", found["A.Tests"]);
        Assert.Equal("(FullyQualifiedName~B.QuarantineTests.)", found["B.Tests"]);
        Assert.Equal("FullyQualifiedName!~A.QuarantineTests.&FullyQualifiedName!~B.QuarantineTests.", rest);
        Assert.Empty(ProductTestShards.FirstClasses(plan, 1, projects, "", Guards, (_, _) => ["A.QuarantineTests.Holds"]).Guards);
    }

    [Fact]
    public void First_classes_refuse_an_exclusion_over_the_filter_budget()
    {
        var names = Enumerable.Range(0, 60).Select(i => $"Guard{i}Tests").ToArray();
        var tests = names.Select(n => $"Some.Long.Namespace.For.{n}.Holds").ToArray();
        var error = Assert.Throws<InvalidDataException>(() => ProductTestShards.FirstClasses(ShardPlanFile.Parse("""{"shards":2,"projects":{}}"""), 2,
            new Dictionary<string, string> { ["A.Tests"] = "a.csproj" }, "", names, (_, _) => tests));
        Assert.Contains($"over the {ProductTestShards.MostFirstCharacters} budget", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void First_classes_run_once_into_their_own_results_then_the_main_run_merges_their_coverage()
    {
        foreach (var name in new[] { "Example.Tests", "Other.Tests" })
            File.WriteAllText(Path.Combine(root, name + ".csproj"), "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>");
        var solution = Path.Combine(root, "all.slnx");
        new XElement("Solution", new XElement("Project", new XAttribute("Path", "Example.Tests.csproj")), new XElement("Project", new XAttribute("Path", "Other.Tests.csproj"))).Save(solution);
        var plan = Path.Combine(root, "plan.json");
        File.WriteAllText(plan, """{"shards":2,"projects":{"Example.Tests":{"1":["Ns.QuarantineTests"]}},"whole":{"1":["Other.Tests"]}}""");
        var outputs = Path.Combine(root, "outputs.txt");
        string? Env(string name) => name == "GITHUB_OUTPUT" ? outputs : null;
        (int, string) Execute(ProcessStartInfo start, bool fail)
        {
            calls.Add(start);
            var args = start.ArgumentList.ToList();
            if (args.Contains("merge")) { File.WriteAllText(args[args.IndexOf("-o") + 1], "<coverage />"); return (0, ""); }
            var command = Regex.Matches(args[^1], "\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToArray();
            var directory = command[Array.IndexOf(command, "--results-directory") + 1];
            using var selection = JsonDocument.Parse(File.ReadAllText(command[1]));
            var assembly = Path.GetFileNameWithoutExtension(selection.RootElement.GetProperty("solution").GetProperty("projects")[0].GetString()!);
            Trx(directory, assembly, fail ? "retry" : "");
            File.WriteAllText(Path.Combine(directory, "coverage.cobertura.xml"), "<coverage />");
            return (fail ? 1 : 0, "");
        }
        var first = Path.Combine(Results, ProductTestShards.FirstDir);
        List<string> common = ["--target", solution, "--plan", plan, "--shard", "1", "--of", "2", "--filter", "Cat"];
        Assert.Equal(1, ProductTestShards.Run([.. common, "--results", first, "--first-classes", "QuarantineTests"], output, Env, start => Execute(start, true), true, () => 32,
            scan: (assembly, _) => assembly == "Example.Tests" ? ["Ns.QuarantineTests.Holds", "Ns.Other.Works"] : ["Other.Works"]));
        Assert.Equal("test-filter=(Cat)&FullyQualifiedName!~Ns.QuarantineTests.\n", File.ReadAllText(outputs));
        var guard = Assert.Single(calls, c => c.ArgumentList.Contains("collect"));
        Assert.Contains("\"(Cat)&(FullyQualifiedName~Ns.QuarantineTests.)&(FullyQualifiedName~Ns.QuarantineTests.)\"", guard.ArgumentList[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(calls, c => c.ArgumentList[0] == "test");
        Assert.True(File.Exists(Path.Combine(first, "coverage.cobertura.xml")));
        calls.Clear();
        Assert.Equal(0, ProductTestShards.Run([.. common, "--results", Results], output, Env, start => Execute(start, false), true, () => 32));
        Assert.Equal(2, calls.Count(c => c.ArgumentList.Contains("collect")));
        Assert.Contains(Path.Combine(first, "coverage.cobertura.xml"), Assert.Single(calls, c => c.ArgumentList.Contains("merge")).ArgumentList);
        Assert.Equal(1, ProductTestShards.Run([.. common, "--results", first, "--first-classes", "QuarantineTests"], output, Env, start => Execute(start, false), true, () => 32,
            scan: (_, _) => []));
    }
}

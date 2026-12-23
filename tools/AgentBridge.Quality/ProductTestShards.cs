using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Xml;

namespace AgentBridge.Quality;

internal static class ProductTestShards
{
    const string Usage = """
          product-test-shards --target SOLUTION --shard N --of M [--plan FILE] [--filter FILTER] [--results DIR] [--first-classes A,B]
              Execute selected product projects with bounded workers, TRX validation and merged coverage. --first-classes runs only those
              classes, where this shard's plan runs them, into TestResults/first-classes, and sets GITHUB_OUTPUT's test-filter for the rest.
        """;
    [QualityCommand("product-test-shards", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        output = TextWriter.Synchronized(output);
        return Run(args, output, Environment.GetEnvironmentVariable, start => ProductTestRetry.Execute(start, output), OperatingSystem.IsWindows());
    }

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<string, string?> env,
        Func<ProcessStartInfo, (int Exit, string Output)> execute, bool windows, Func<int>? physicalCores = null, Func<bool>? windowsArm64 = null,
        Func<(int Cpus, int Runners)>? linuxShare = null, Func<string, string, IReadOnlyList<string>>? scan = null)
    {
        if (args.Count == 1 && args[0] is ("--help" or "-h")) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--target" or "--shard" or "--of" or "--plan" or "--filter" or "--results" or "--first-classes") ||
                i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException("Expected unique product-test-shards options with values.");
        string Need(string key) => options.GetValueOrDefault(key) ?? throw new ArgumentException($"{key} is required.");
        string? scratch = null;
        output = TextWriter.Synchronized(output);
        try
        {
            var plan = ShardPlanFile.Parse(File.ReadAllText(options.GetValueOrDefault("--plan") ?? "quality/test-shards.json"));
            var shard = int.Parse(Need("--shard"), CultureInfo.InvariantCulture);
            Require(int.Parse(Need("--of"), CultureInfo.InvariantCulture) == plan.Shards && shard >= 1 && shard <= plan.Shards,
                "The shard plan does not match the requested matrix.");
            var projects = ProductTestRetry.Selection(Need("--target"), out var solution);
            var first = options.GetValueOrDefault("--first-classes")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var results = Path.GetFullPath(options.GetValueOrDefault("--results") ?? (first is null ? "TestResults" : Path.Combine("TestResults", FirstDir)));
            // The main run may follow the first classes' run, whose results are the only thing it finds there.
            Require(!Path.Exists(results) || first is null && Directory.EnumerateFileSystemEntries(results).Select(Path.GetFileName).SequenceEqual([FirstDir]),
                "A shard requires a fresh results directory.");
            var cap = windows ? ProductTestRetry.Cap(env, physicalCores ?? ProductTestRetry.PhysicalCores, output)
                : ProductTestRetry.LinuxCap(env, linuxShare ?? ProductTestRetry.LinuxShare, output);
            var workers = cap == 0 ? 4 : windows || env("AB_TEST_THREADS") is { Length: > 0 } ? cap : 1;
            var filter = options.GetValueOrDefault("--filter") ?? "";
            Dictionary<string, string>? guards = null;
            if (first is not null)
            {
                (guards, var rest) = FirstClasses(plan, shard, projects, filter, first, scan ?? ((assembly, project) =>
                    TestMethodScanner.Scan(Path.Combine(Path.GetDirectoryName(project)!, "bin", "Release", "net10.0", assembly + ".dll"))));
                // Written before any test runs, so the main step excludes them even when they fail.
                if (env("GITHUB_OUTPUT") is { Length: > 0 } outputs) File.AppendAllText(outputs, $"test-filter={rest}\n");
                output.WriteLine(guards.Count == 0 ? $"No first class runs in shard {shard}/{plan.Shards}." : $"First: {string.Join(", ", guards.Keys)}; then: {rest}");
                if (guards.Count == 0) return 0;
            }
            scratch = Path.Combine(Path.GetTempPath(), "ab-product-shard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            var jobs = new List<(string Target, string Filter, string Assembly, string Results)>();
            foreach (var (assembly, project) in projects.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var choice = plan.For(assembly, shard);
                string? combined = null;
                if (guards is not null ? !guards.TryGetValue(assembly, out combined) : choice.Run == ShardRun.None)
                {
                    if (guards is null) output.WriteLine($"{assembly} has no tests in shard {shard}/{plan.Shards}.");
                    continue;
                }
                combined ??= choice.Run == ShardRun.All ? filter : filter.Length > 0 ? $"({filter})&({choice.Filter})" : choice.Filter!;
                var target = Path.Combine(scratch, $"{jobs.Count}.slnf");
                File.WriteAllText(target, JsonSerializer.Serialize(new { solution = new { path = solution,
                    projects = new[] { Path.GetRelativePath(Path.GetDirectoryName(solution)!, project) } } }));
                jobs.Add((target, combined, assembly, Path.Combine(results, $"project-{jobs.Count}")));
            }
            Directory.CreateDirectory(results);
            File.WriteAllText(Path.Combine(results, "shard.json"), JsonSerializer.Serialize(new
                { shard, of = plan.Shards, selectedProjects = projects.Keys, runningProjects = jobs.Count }));
            var failed = 0;
            var summaryLock = new object();
            var knownFlakeBudget = KnownFlakes.MaxRetried;
            bool ReserveKnownFlakes(int count)
            {
                lock (summaryLock) { if (count > knownFlakeBudget) return false; knownFlakeBudget -= count; return true; }
            }
            var coverage = new ConcurrentBag<string>();
            var pending = new ConcurrentQueue<(string Target, string Filter, string Assembly, string Results)>(jobs);
            // Dedicated workers keep draining the queue even when every other worker is blocked.
            Task.WaitAll(Enumerable.Range(0, Math.Min(jobs.Count, workers)).Select(_ => Task.Factory.StartNew(() =>
            {
                while (pending.TryDequeue(out var job))
                {
                    try
                    {
                        var summary = Path.Combine(job.Results, "summary.md");
                        string? ChildEnv(string name) => name == "GITHUB_STEP_SUMMARY" ? (string.IsNullOrEmpty(env(name)) ? null : summary) :
                            name == "AB_TEST_THREADS" && cap != 0 ? cap.ToString(CultureInfo.InvariantCulture) : env(name);
                        (int Exit, string Output) Execute(ProcessStartInfo start)
                        {
                            if (ChildEnv("GITHUB_STEP_SUMMARY") is { } path) start.Environment["GITHUB_STEP_SUMMARY"] = path;
                            return execute(start);
                        }
                        try
                        {
                            // Linux retries only on main, where the plan lists the known flakes; elsewhere it runs once. First classes are guards: never retried.
                            var code = guards is null && (windows || env(KnownFlakes.Variable) is { Length: > 0 }) ? ProductTestRetry.Run(["--target", job.Target, "--filter", job.Filter, "--results", job.Results],
                                output, ChildEnv, Execute, physicalCores, windowsArm64, ReserveKnownFlakes) : Execute(Coverage(job.Target, job.Filter, job.Results, cap)).Exit;
                            if (code != 0) Interlocked.Increment(ref failed);
                            var rows = ProductTrx.Read(job.Results, allowEmpty: true).ToArray();
                            Require(rows.Length > 0 && rows.All(r => r.Empty || r.Assembly.Equals(job.Assembly, StringComparison.OrdinalIgnoreCase)),
                                $"Missing or unexpected TRX evidence for {job.Assembly}.");
                            var report = Path.Combine(job.Results, "coverage.cobertura.xml");
                            Require(File.Exists(report), $"Missing shard coverage: {report}");
                            coverage.Add(report);
                        }
                        finally
                        {
                            lock (summaryLock)
                                if (env("GITHUB_STEP_SUMMARY") is { Length: > 0 } destination && File.Exists(summary))
                                    File.AppendAllText(destination, File.ReadAllText(summary));
                        }
                    }
                    catch (Exception e) when (EvidenceError(e))
                    {
                        output.WriteLine($"product-test-shards: {job.Assembly}: {e.Message}");
                        Interlocked.Increment(ref failed);
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray());
            Require(coverage.Count == jobs.Count, "Missing or invalid project evidence; shard remains failed.");
            if (jobs.Count > 0)
            {
                var merged = Path.Combine(results, "coverage.cobertura.xml");
                var firstReport = Path.Combine(results, FirstDir, "coverage.cobertura.xml");
                var start = Dotnet(["tool", "run", "dotnet-coverage", "merge", .. coverage.Order(StringComparer.Ordinal),
                    .. guards is null && File.Exists(firstReport) ? [firstReport] : Array.Empty<string>(), "-f", "cobertura", "-o", merged]);
                Require(execute(start).Exit == 0 && File.Exists(merged), "Merging shard coverage failed or produced no report.");
            }
            Require(failed == 0, $"{failed} product test project(s) failed in shard {shard}/{plan.Shards}.");
            return 0;
        }
        catch (Exception e) when (EvidenceError(e)) { output.WriteLine($"product-test-shards: {e.Message}"); return 1; }
        finally { if (scratch is not null) Directory.Delete(scratch, recursive: true); }
    }

    internal const string FirstDir = "first-classes";
    internal const int MostFirstCharacters = 2000;

    /// <summary>
    /// The classes named, as this shard's plan runs them: a project's tests (read from its built assembly) that the plan routes here, of a class with that
    /// simple name. Each project holding one gets "(filter)&amp;(plan's filter)&amp;(its terms)"; the rest of the shard gets the filter with every term excluded,
    /// which matches nothing else here, so together they run each of the shard's tests once.
    /// </summary>
    internal static (Dictionary<string, string> Guards, string Remaining) FirstClasses(ShardPlanFile plan, int shard, IReadOnlyDictionary<string, string> projects,
        string filter, IReadOnlyCollection<string> classes, Func<string, string, IReadOnlyList<string>> scan)
    {
        var routed = projects.Where(p => plan.For(p.Key, shard).Run != ShardRun.None).OrderBy(p => p.Key, StringComparer.Ordinal)
            .ToDictionary(p => p.Key, p => scan(p.Key, p.Value).Where(t => plan.RunningShards(p.Key, t).Contains(shard)).ToArray(), StringComparer.Ordinal);
        var terms = routed.Values.SelectMany(t => t).Select(t => t[..t.LastIndexOf('.')]).Where(type => classes.Contains(type[(type.LastIndexOfAny(['.', '+']) + 1)..]))
            .Select(type => type + ".").Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        var guards = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (assembly, tests) in routed)
        {
            var mine = terms.Where(term => tests.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase))).Select(term => "FullyQualifiedName~" + term).ToArray();
            if (mine.Length > 0)
                guards[assembly] = string.Join('&', new[] { filter, plan.For(assembly, shard).Filter ?? "", string.Join('|', mine) }.Where(f => f.Length > 0).Select(f => $"({f})"));
        }
        var exclusion = string.Join('&', terms.Select(term => "FullyQualifiedName!~" + term));
        // The plan keeps each filter under its budget; this keeps the main step's "(filter&exclusion)&(plan)" far from Windows' 32 K too.
        Require(exclusion.Length <= MostFirstCharacters, $"The first classes' exclusion is {exclusion.Length} characters, over the {MostFirstCharacters} budget.");
        return (guards, terms.Length == 0 ? filter : filter.Length > 0 ? $"({filter})&{exclusion}" : exclusion);
    }

    static ProcessStartInfo Coverage(string target, string filter, string results, int cap)
    {
        List<string> test = ["test", target, "-c", "Release", "--no-build", "--nologo", "--blame-crash", "--blame-hang",
            "--blame-hang-timeout", "5m", "--blame-hang-dump-type", "none", "--results-directory", results, "--logger", "trx"];
        if (filter.Length > 0) test.AddRange(["--filter", filter]);
        var start = Dotnet(["tool", "run", "dotnet-coverage", "collect", "--nologo", "-s", "build/coverage.settings.xml",
            "-f", "cobertura", "-o", Path.Combine(results, "coverage.cobertura.xml"), "dotnet " + string.Join(" ", test.Select(ProductTestRetry.Quote))]);
        // The test host inherits it, so xunit's default thread count follows the runner's share.
        if (cap != 0) start.Environment["DOTNET_PROCESSOR_COUNT"] = cap.ToString(CultureInfo.InvariantCulture);
        return start;
    }
    static ProcessStartInfo Dotnet(IEnumerable<string> args)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return start;
    }
    static void Require(bool valid, string message) { if (!valid) throw new InvalidDataException(message); }
    static bool EvidenceError(Exception e) => e is InvalidDataException or IOException or XmlException or JsonException or FormatException or
        OverflowException or UnauthorizedAccessException or Win32Exception or KeyNotFoundException or InvalidOperationException or ArgumentException or NotSupportedException;
}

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
          product-test-shards --target SOLUTION --shard N --of M [--plan FILE] [--filter FILTER] [--results DIR]
              Execute selected product projects with bounded workers, TRX validation and merged coverage.
        """;
    [QualityCommand("product-test-shards", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        output = TextWriter.Synchronized(output);
        return Run(args, output, Environment.GetEnvironmentVariable, start => ProductTestRetry.Execute(start, output), OperatingSystem.IsWindows());
    }

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<string, string?> env,
        Func<ProcessStartInfo, (int Exit, string Output)> execute, bool windows, Func<int>? physicalCores = null, Func<bool>? windowsArm64 = null,
        Func<(int Cpus, int Runners)>? linuxShare = null)
    {
        if (args.Count == 1 && args[0] is ("--help" or "-h")) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--target" or "--shard" or "--of" or "--plan" or "--filter" or "--results") ||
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
            var results = Path.GetFullPath(options.GetValueOrDefault("--results") ?? "TestResults");
            Require(!Path.Exists(results), "A shard requires a fresh results directory.");
            var cap = windows ? ProductTestRetry.Cap(env, physicalCores ?? ProductTestRetry.PhysicalCores, output)
                : ProductTestRetry.LinuxCap(env, linuxShare ?? ProductTestRetry.LinuxShare, output);
            var workers = cap == 0 ? 4 : windows || env("AB_TEST_THREADS") is { Length: > 0 } ? cap : 1;
            var filter = options.GetValueOrDefault("--filter") ?? "";
            scratch = Path.Combine(Path.GetTempPath(), "ab-product-shard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            var jobs = new List<(string Target, string Filter, string Assembly, string Results)>();
            foreach (var (assembly, project) in projects.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var choice = plan.For(assembly, shard);
                if (choice.Run == ShardRun.None) { output.WriteLine($"{assembly} has no tests in shard {shard}/{plan.Shards}."); continue; }
                var combined = choice.Run == ShardRun.All ? filter : filter.Length > 0 ? $"({filter})&({choice.Filter})" : choice.Filter!;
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
                            // Linux retries only on main, where the plan lists the known flakes; elsewhere it runs once.
                            var code = windows || env(KnownFlakes.Variable) is { Length: > 0 } ? ProductTestRetry.Run(["--target", job.Target, "--filter", job.Filter, "--results", job.Results],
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
                var start = Dotnet(["tool", "run", "dotnet-coverage", "merge", .. coverage.Order(StringComparer.Ordinal), "-f", "cobertura", "-o", merged]);
                Require(execute(start).Exit == 0 && File.Exists(merged), "Merging shard coverage failed or produced no report.");
            }
            Require(failed == 0, $"{failed} product test project(s) failed in shard {shard}/{plan.Shards}.");
            return 0;
        }
        catch (Exception e) when (EvidenceError(e)) { output.WriteLine($"product-test-shards: {e.Message}"); return 1; }
        finally { if (scratch is not null) Directory.Delete(scratch, recursive: true); }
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

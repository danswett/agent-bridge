using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AgentBridge.Quality;

internal static class ProductTestRetry
{
    const string Usage = """
          product-test-retry --target SOLUTION [--filter FILTER] [--results DIR]
              Collect coverage, then retry only failed methods once; retain original TRX and flake ledger.
        """;
    [QualityCommand("product-test-retry", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, Environment.GetEnvironmentVariable, start => Execute(start, output));

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<string, string?> env,
        Func<ProcessStartInfo, (int Exit, string Output)> execute, Func<int>? physicalCores = null,
        Func<bool>? windowsArm64 = null, Func<int, bool>? reserveKnownFlakes = null)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--target" or "--filter" or "--results") || i + 1 >= args.Count ||
                args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException("Expected unique --target, --filter and --results options with values.");
        var target = options.GetValueOrDefault("--target") ?? throw new ArgumentException("--target is required.");
        var results = options.GetValueOrDefault("--results") ?? "TestResults";
        try
        {
            var cap = Cap(env, physicalCores ?? PhysicalCores, output);
            var projects = Selection(target, out _);
            Require(!Path.Exists(results), "Retry requires a fresh results directory.");
            var hangTimeout = (windowsArm64?.Invoke() ??
                (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)) ? "12m" : "5m";
            List<string> Test(string path, string directory) =>
                ["test", path, "-c", "Release", "--no-build", "--nologo", .. cap == 0 ? Array.Empty<string>() : [$"-m:{cap}"],
                 "--blame-crash", "--blame-hang", "--blame-hang-timeout", hangTimeout, "--blame-hang-dump-type", "none",
                 "--results-directory", directory, "--logger", "trx"];
            (int Exit, string Output) Dotnet(IEnumerable<string> arguments)
            {
                var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
                if (cap != 0) start.Environment["DOTNET_PROCESSOR_COUNT"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return execute(start);
            }
            var initial = Test(target, results);
            if (options.TryGetValue("--filter", out var filter) && filter.Length > 0) initial.AddRange(["--filter", filter]);
            var first = Dotnet(["tool", "run", "dotnet-coverage", "collect", "--nologo", "-s", "build/coverage.settings.xml",
                "-f", "cobertura", "-o", Path.Combine(results, "coverage.cobertura.xml"), "dotnet " + string.Join(" ", initial.Select(Quote))]);
            if (first.Exit == 0) return 0;
            Require(!Watchdog(results, first.Output, output), "Watchdog killed a test host. Not retried.");
            Require(first.Exit == 1, $"Test/coverage command failed with exit {first.Exit}; not a retryable test exit.");
            Require(!Regex.IsMatch(first.Output, @"(?im)^\s*(Error:|.*:[ \t]+error[ \t]+(?:[a-z0-9]+[ \t]*)?:|Test Run Aborted)"),
                "Test/coverage command reported a non-test error; refusing recovery.");
            var rows = ProductTrx.Read(results).ToArray();
            Require(projects.Keys.All(name => rows.Any(row => Same(row.Assembly, name))) &&
                rows.All(row => projects.ContainsKey(row.Assembly)), "Missing complete TRX for an expected project, or unexpected assembly.");
            var failed = rows.Where(row => Same(row.Outcome, "Failed")).ToArray();
            Require(failed.Length > 0, "Command failed without failed test cases; refusing recovery.");
            // xUnit truncates long theory arguments ("···"), so data rows of one method can share a name (#10591). The retry runs the
            // whole method anyway; it must then show as many rows with that name as the first run did, and every one must pass.
            static bool Identical(ProductTrxCase a, ProductTrxCase b) => Same(a.Assembly, b.Assembly) &&
                a.FullyQualifiedName == b.FullyQualifiedName && a.Name == b.Name;
            Require(!failed.Any(row => row.FullyQualifiedName.Split('.').Reverse().Skip(1).First() is
                "TypedDeliveryContractTests" or "TypedDeliveryContractGuardTests"), "A never-retried contract test failed; the job stays red.");
            var summary = env("GITHUB_STEP_SUMMARY");
            Require(!string.IsNullOrEmpty(summary), "GITHUB_STEP_SUMMARY is required to record retries.");
            // Main's Linux shards retry only known flakes: at most five, every one named in an open flaky issue.
            var known = env(KnownFlakes.Variable) is { Length: > 0 } list ? KnownFlakes.Decode(list) : null;
            var issues = new Dictionary<ProductTrxCase, int>();
            if (known is not null)
            {
                Require(failed.Length <= KnownFlakes.MaxRetried, $"{failed.Length} tests failed, more than {KnownFlakes.MaxRetried}; not retried as known flakes.");
                foreach (var row in failed)
                    issues[row] = KnownFlakes.Find(row.FullyQualifiedName, known) ??
                        throw new InvalidDataException($"{row.FullyQualifiedName} has no open flaky issue; not retried.");
                // A shard's projects share the five: one that would take the shard past them stays red, and so does the shard.
                Require(reserveKnownFlakes?.Invoke(failed.Length) ?? true,
                    $"More than {KnownFlakes.MaxRetried} known flaky tests failed in this shard; not retried.");
            }
            void Ledger(string line) => File.AppendAllText(summary!, line + Environment.NewLine);
            Ledger(known is null ? "### Windows product: failed tests retried once" : "### Known flakes: failed tests retried once");
            Ledger("Flake ledger: https://github.com/danswett/agent-bridge/issues/3191");
            var retryExit = 0;
            foreach (var group in failed.GroupBy(row => row.Assembly, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var row in group) Ledger("- <code>" + WebUtility.HtmlEncode($"{row.Assembly}: {row.Name}") + "</code>" +
                    (issues.TryGetValue(row, out var issue) ? $" (issue #{issue})" : ""));
                var methods = group.Select(row => row.FullyQualifiedName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var directory = Path.Combine(results, "retry-" + group.Key);
                var retry = Dotnet([.. Test(projects[group.Key], directory), "--filter",
                    string.Join("|", methods.Select(method => "FullyQualifiedName=" + Regex.Replace(method, @"([\\()&|=!~])", @"\$1")))]);
                if (retry.Exit != 0) { Watchdog(directory, retry.Output, output); retryExit = 1; continue; }
                var retried = ProductTrx.Read(directory).ToArray();
                if (retried.Any(row => !Same(row.Assembly, group.Key) || !methods.Contains(row.FullyQualifiedName, StringComparer.Ordinal) ||
                    !Same(row.Outcome, "Passed")) || group.Any(test => retried.Count(row => Identical(row, test)) !=
                        rows.Count(row => Identical(row, test)))) retryExit = 1;
            }
            Ledger(retryExit == 0 ? "**Retry passed; original failed TRX retained.**" : "**Retry failed; job remains failed.**");
            if (known is not null)
                output.WriteLine($"::notice title=Known-flake retry::{failed.Length} known flaky test(s) " +
                    (retryExit == 0 ? "passed on retry: " : "failed again: ") +
                    string.Join("; ", failed.Select(row => $"{row.FullyQualifiedName} (issue #{issues[row]})")).Replace("%", "%25"));
            if (retryExit != 0) output.WriteLine("Retry failed; job remains failed.");
            return retryExit;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or XmlException or JsonException or FormatException or OverflowException or
            UnauthorizedAccessException or Win32Exception or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            output.WriteLine($"product-test-retry: {e.Message}");
            return 1;
        }
    }
    static void Require(bool valid, string message) { if (!valid) throw new InvalidDataException(message); }
    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    internal static string Quote(string value) => "\"" + Regex.Replace(value, @"(\\*)(""|$)", match =>
        match.Groups[1].Value + match.Groups[1].Value + (match.Groups[2].Value.Length > 0 ? "\\\"" : "")) + "\"";
    internal static Dictionary<string, string> Selection(string target, out string solution)
    {
        solution = Path.GetFullPath(target);
        string[] paths;
        if (Same(Path.GetExtension(target), ".slnf"))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(target));
            var selected = json.RootElement.GetProperty("solution");
            paths = selected.GetProperty("projects").EnumerateArray().Select(p => p.GetString()!).ToArray();
            solution = Path.GetFullPath(selected.GetProperty("path").GetString()!, Path.GetDirectoryName(solution)!);
        }
        else paths = XDocument.Load(solution).Descendants("Project").Select(p => (string)p.Attribute("Path")!).ToArray();
        var projects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var project = Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(solution)!);
            var xml = XDocument.Load(project);
            if (!xml.Descendants("PackageReference").Any(p => (string?)p.Attribute("Include") == "Microsoft.NET.Test.Sdk")) continue;
            var name = xml.Descendants("AssemblyName").FirstOrDefault()?.Value ?? Path.GetFileNameWithoutExtension(project);
            Require(projects.TryAdd(name, project), "Ambiguous expected test assembly.");
        }
        Require(projects.Count > 0, "No expected test projects; refusing an unbounded retry.");
        return projects;
    }
    static bool Watchdog(string directory, string console, TextWriter output)
    {
        var runs = new List<XDocument>();
        if (Directory.Exists(directory))
            foreach (var file in Directory.EnumerateFiles(directory, "*.trx", SearchOption.AllDirectories))
                try { runs.Add(XDocument.Load(file)); }
                catch (XmlException) { output.WriteLine($"Not read: malformed TRX {Path.GetFileName(file)}."); }
        var kills = TestReport.Watchdog(runs, directory, console).ToArray();
        foreach (var kill in kills) output.WriteLine("::error title=Inactivity watchdog::" + kill.Replace("%", "%25"));
        return kills.Length > 0;
    }
    internal static int Cap(Func<string, string?> env, Func<int> physicalCores, TextWriter output)
    {
        if (env("RUNNER_ENVIRONMENT") != "self-hosted") return 0;
        if (env("AB_TEST_THREADS") is { Length: > 0 } threads)
        {
            Require(Regex.IsMatch(threads, @"\A[1-9][0-9]{0,2}\z"), "AB_TEST_THREADS must be a whole number from 1 to 999.");
            return int.Parse(threads, System.Globalization.CultureInfo.InvariantCulture);
        }
        var cores = 0; var runners = 0;
        try
        {
            cores = physicalCores();
            var own = env("RUNNER_TEMP") is { Length: > 0 } temp ? Directory.GetParent(temp)?.Parent : null;
            if (own is not null && File.Exists(Path.Combine(own.FullName, ".ab-ci-ready")) && own.Parent is not null)
                runners = own.Parent.EnumerateDirectories().Count(d => Regex.IsMatch(d.Name, @"\A[0-9]+\z") &&
                    File.Exists(Path.Combine(d.FullName, ".ab-ci-ready")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        { output.WriteLine($"Self-hosted share unavailable: {e.Message}; using cap 3."); }
        var cap = cores > 0 && runners > 0 ? Math.Clamp(cores / runners, 3, 4) : 3;
        output.WriteLine($"Self-hosted share: {cores} physical cores, {runners} runners on this machine, cap {cap}.");
        return cap;
    }
    // A Linux runner's shard runs one project at a time; this is each test host's processor count (#7594). Physical cores and the
    // Windows runner folders can't be read there, and three projects at full width per runner timed out real-time test backstops on one VM.
    internal static int LinuxCap(Func<string, string?> env, Func<(int Cpus, int Runners)> share, TextWriter output)
    {
        if (env("RUNNER_ENVIRONMENT") != "self-hosted") return 0;
        if (env("AB_TEST_THREADS") is { Length: > 0 }) return Cap(env, () => 0, output);
        var (cpus, runners) = share();
        var cap = Math.Clamp(cpus / Math.Max(runners, 1), 1, 4);
        output.WriteLine($"Self-hosted Linux share: {cpus} CPUs for this runner, {runners} runners on this host, {cap} per test host, one project at a time.");
        return cap;
    }
    // The CPUs .NET sees (cgroup quota and affinity applied) and the runner listeners running on this host.
    internal static (int Cpus, int Runners) LinuxShare()
    {
        var runners = 0;
        try
        {
            foreach (var process in Directory.EnumerateDirectories("/proc"))
                try
                {
                    if (Path.GetFileName(process).All(char.IsAsciiDigit) && File.ReadAllText(Path.Combine(process, "comm")).TrimEnd('\n') == "Runner.Listener")
                        runners++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return (Environment.ProcessorCount, runners);
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint length);
    internal static int PhysicalCores()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        uint length = 0;
        GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref length);
        if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = Marshal.AllocHGlobal(checked((int)length));
        try
        {
            if (!GetLogicalProcessorInformationEx(0, buffer, ref length)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var count = 0;
            for (var offset = 0; offset < length; count++)
            {
                var size = Marshal.ReadInt32(buffer, offset + 4);
                Require(size >= 8 && size <= length - offset, "Invalid physical processor information.");
                offset += size;
            }
            return count;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    internal static (int Exit, string Output) Execute(ProcessStartInfo start, TextWriter output)
    {
        start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        using var process = new Process { StartInfo = start };
        var captured = new StringBuilder();
        void Line(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            lock (captured) { captured.AppendLine(e.Data); output.WriteLine(e.Data); }
        }
        process.OutputDataReceived += Line; process.ErrorDataReceived += Line;
        var started = false;
        try
        {
            process.Start(); started = true;
            process.BeginOutputReadLine(); process.BeginErrorReadLine(); process.WaitForExit();
            return (process.ExitCode, captured.ToString());
        }
        finally
        {
            if (started && !process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(); }
        }
    }
}

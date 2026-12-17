using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
namespace AgentBridge.Quality;
internal static class UpdateGap
{
    const string Usage = "  measure-update-gap --publish DIR --work DIR [--runtime win-x64|win-arm64] [--runs 5] [--real-hooks] [--vpk PATH]";

    [QualityCommand("measure-update-gap", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name == "--real-hooks")
                options["real-hooks"] = "";
            else if (name is "--publish" or "--work" or "--runtime" or "--runs" or "--vpk")
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"{name} needs a value.");
                options[name[2..]] = args[++i];
            }
            else
                throw new ArgumentException($"Unexpected argument '{name}'.");
        }
        try { return Run(options, output); }
        catch (Win32Exception error) { throw new InvalidOperationException(error.Message, error); }
    }

    internal sealed record Sample(int Run, string Installed, double? StartS, double? WindowS, int UpdateExit);
    internal static double? Median(IEnumerable<double?> values)
    {
        var sorted = values.OfType<double>().Order().ToArray();
        return sorted.Length == 0 ? null : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }
    internal static bool Passed(IEnumerable<Sample> rows) => rows.All(r => r.Installed == "1.0.1" && r.UpdateExit == 0 && r.StartS is not null);
    internal static string Summary(string runtime, int runs, bool realHooks, IEnumerable<Sample> rows) =>
        FormattableString.Invariant($"update gap ({runtime}, {runs} runs, hooks {(realHooks ? "real" : "kept from the host")}): median {Median(rows.Select(r => r.StartS))} s to the new process starting, {Median(rows.Select(r => r.WindowS))} s to its window");
    internal static string[] ApplyArguments(string package, int pid, string root, string log) =>
        ["--silent", "apply", "--package", package, "--waitPid", pid.ToString(CultureInfo.InvariantCulture),
         "--rootDir", root, "--packageDir", Path.Combine(root, "packages"), "--log", log, "--", "--demo"];
    internal static int Run(Dictionary<string, string> options, TextWriter output)
    {
        string Need(string key) => options.GetValueOrDefault(key) ?? throw new ArgumentException($"measure-update-gap needs --{key}.");
        var publish = Path.GetFullPath(Need("publish"));
        var work = Path.GetFullPath(Need("work"));
        var runtime = options.GetValueOrDefault("runtime") ?? "win-x64";
        var runs = int.Parse(options.GetValueOrDefault("runs") ?? "5", CultureInfo.InvariantCulture);
        var realHooks = options.ContainsKey("real-hooks");
        if (runtime is not ("win-x64" or "win-arm64")) throw new ArgumentException("runtime must be win-x64 or win-arm64.");
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("measure-update-gap requires Windows.");
        if (!Directory.Exists(publish)) throw new DirectoryNotFoundException(publish);
        Directory.CreateDirectory(work);
        Process Start(string file, IEnumerable<string> args)
        {
            var info = new ProcessStartInfo(file) { UseShellExecute = false };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            if (!realHooks) info.Environment["AGENT_BRIDGE_SESSION"] = "measure-update-gap";
            return Process.Start(info) ?? throw new InvalidOperationException($"could not start {file}");
        }
        const string packId = "SlipgatesUpdateGapTest";
        foreach (var version in new[] { "1.0.0", "1.0.1" })
        {
            var dir = Path.Combine(work, $"v{version}");
            if (Directory.Exists(dir)) continue;
            List<string> args = ["pack", "-u", packId, "-v", version, "-p", publish, "-e", "AgentBridge.exe", "-o", dir, "--packTitle", packId, "--delta", "None"];
            if (runtime != "win-x64") args.AddRange(["--runtime", runtime]);
            using var pack = Start(options.GetValueOrDefault("vpk") ?? "vpk", args);
            pack.WaitForExit();
            if (pack.ExitCode != 0) throw new InvalidOperationException($"vpk pack {version} failed");
        }
        var portable = Directory.EnumerateFiles(Path.Combine(work, "v1.0.0"), "*Portable.zip").FirstOrDefault();
        var package = Directory.EnumerateFiles(Path.Combine(work, "v1.0.1"), $"{packId}-1.0.1*full.nupkg").FirstOrDefault();
        if (portable is null || package is null) throw new InvalidOperationException("vpk did not pack the portable 1.0.0 and the full 1.0.1 package");
        var root = Path.Combine(work, "root");
        var handoff = Path.Combine(work, "handoff");
        List<Sample> results = [];
        for (var i = 1; i <= runs; i++)
        {
            StopRun(root, []);
            if (Directory.Exists(root)) Directory.Delete(root, true);
            ZipFile.ExtractToDirectory(portable, root);
            Directory.CreateDirectory(handoff);
            var copy = Path.Combine(handoff, Path.GetFileName(package));
            File.Copy(package, copy, true);
            Process? old = null, update = null, next = null;
            var failed = true;
            try
            {
                old = Start(Path.Combine(root, "current", "AgentBridge.exe"), ["--demo"]);
                var wait = Stopwatch.StartNew();
                while (wait.Elapsed.TotalSeconds < 120)
                {
                    using var window = FindWindow(root);
                    if (window is not null) break;
                    Thread.Sleep(100);
                }
                using (var window = FindWindow(root))
                    if (window is null) throw new InvalidOperationException($"run {i}: the old version's window did not open");
                update = Start(Path.Combine(root, "Update.exe"), ApplyArguments(copy, old.Id, root, Path.Combine(work, $"update-{i}.log")));
                old.Kill();
                old.WaitForExit();
                var gone = DateTime.Now;
                while (next is null && (DateTime.Now - gone).TotalSeconds < 120)
                {
                    next = FindWindow(root);
                    if (next?.Id == old.Id) { next.Dispose(); next = null; }
                    if (next is null) Thread.Sleep(20);
                }
                var shown = DateTime.Now;
                if (!update.WaitForExit(120000)) throw new InvalidOperationException($"run {i}: Update.exe did not finish in 120 s");
                var version = Regex.Match(File.ReadAllText(Path.Combine(root, "current", "sq.version")), "<version>([^<]+)</version>").Groups[1].Value;
                results.Add(new(i, version, next is null ? null : Math.Round((next.StartTime - gone).TotalSeconds, 2),
                    next is null ? null : Math.Round((shown - gone).TotalSeconds, 2), update.ExitCode));
                failed = false;
            }
            finally
            {
                try { StopRun(root, [old, update, next]); }
                catch (InvalidOperationException e)
                {
                    output.WriteLine($"run {i}: cleanup failed: {e.Message}");
                    if (!failed) throw;
                }
                finally { old?.Dispose(); update?.Dispose(); next?.Dispose(); }
            }
            Thread.Sleep(2000);
        }
        WriteTable(results, output);
        var summary = Summary(runtime, runs, realHooks, results);
        output.WriteLine(summary);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } path) File.AppendAllText(path, summary + Environment.NewLine);
        if (Passed(results)) return 0;
        Console.Error.WriteLine("a run did not install 1.0.1 and open its window");
        return 1;
    }
    internal static void WriteTable(IEnumerable<Sample> samples, TextWriter output)
    {
        var rows = samples.Select(r => new[] { $"{r.Run}", r.Installed, r.StartS?.ToString(CultureInfo.CurrentCulture) ?? "", r.WindowS?.ToString(CultureInfo.CurrentCulture) ?? "", $"{r.UpdateExit}" }).ToList();
        if (rows.Count == 0) { output.WriteLine(); return; }
        string[] headers = ["Run", "Installed", "StartS", "WindowS", "UpdateExit"];
        var widths = headers.Select((h, c) => Math.Max(h.Length, rows.Select(r => r[c].Length).DefaultIfEmpty().Max())).ToArray();
        string Line(string[] cells) => string.Join(" ", cells.Select((v, c) => c == 1 ? v.PadRight(widths[c]) : v.PadLeft(widths[c]))).TrimEnd();
        output.WriteLine();
        output.WriteLine(Line(headers));
        output.WriteLine(Line(headers.Select(h => new string('-', h.Length)).ToArray()));
        foreach (var row in rows) output.WriteLine(Line(row));
        output.WriteLine(Environment.NewLine);
    }
    delegate bool EnumProc(IntPtr window, IntPtr param);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr param);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    static Process? FindWindow(string root)
    {
        HashSet<int> owners = [];
        EnumWindows((window, _) => { GetWindowThreadProcessId(window, out var pid); if (IsWindowVisible(window)) owners.Add((int)pid); return true; }, IntPtr.Zero);
        foreach (var id in owners)
        {
            Process? p = null;
            try
            {
                p = Process.GetProcessById(id);
                if (string.Equals(p.MainModule?.FileName, Path.Combine(root, "current", "AgentBridge.exe"), StringComparison.OrdinalIgnoreCase)) return p;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { }
            p?.Dispose();
        }
        return null;
    }
    static void Kill(Process? p)
    {
        try { if (p is not null && !p.HasExited) p.Kill(true); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { } // Rechecked below; a survivor fails cleanup.
    }
    static void StopRun(string root, Process?[] started)
    {
        foreach (var p in started) Kill(p);
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            List<string> left = [];
            foreach (var p in Process.GetProcesses())
            {
                using var process = p;
                try
                {
                    if (p.MainModule?.FileName?.StartsWith(root, StringComparison.OrdinalIgnoreCase) != true) continue;
                    left.Add($"{p.ProcessName} ({p.Id})");
                    if (deadline.Elapsed.TotalSeconds < 15) Kill(p);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
            }
            if (left.Count == 0) return;
            if (deadline.Elapsed.TotalSeconds >= 15) throw new InvalidOperationException($"could not end {string.Join(", ", left)} running from {root}");
            Thread.Sleep(200);
        }
    }
}

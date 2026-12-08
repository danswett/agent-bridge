using System.ComponentModel;
using System.Diagnostics;

namespace AgentBridge.Quality;

internal static class TrivyDb
{
    const string Mirror = "mirror.gcr.io/aquasec/trivy-db:2";
    const string Ghcr = "ghcr.io/aquasecurity/trivy-db:2";
    internal const string Usage = "  trivy-db [--cache-dir DIR] [--fallback-dir DIR] [--trivy EXE] [--output FILE]\n" +
        "      Download the vulnerability database, falling back to a saved database under 48 hours old.";

    [QualityCommand("trivy-db", Usage, 10)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(Program.ParseOptions(args), output);

    internal static int Run(Dictionary<string, string> options, TextWriter output, Func<IReadOnlyList<string>, int>? run = null)
    {
        var executable = options.GetValueOrDefault("trivy") ?? "trivy";
        var fresh = Download(options.GetValueOrDefault("cache-dir") ?? Environment.GetEnvironmentVariable("TRIVY_CACHE_DIR") ?? "",
            options.GetValueOrDefault("fallback-dir"), run ?? (args =>
            {
                var start = new ProcessStartInfo(executable) { UseShellExecute = false };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Trivy did not start.");
                process.WaitForExit();
                return process.ExitCode;
            }), output);
        if (fresh && options.TryGetValue("output", out var file))
            File.AppendAllText(file, "db-fresh=true\n");
        return 0;
    }

    internal static bool Download(string cache, string? fallback, Func<IReadOnlyList<string>, int> run, TextWriter output)
    {
        if (string.IsNullOrEmpty(cache)) throw new ArgumentException("trivy-db needs --cache-dir or TRIVY_CACHE_DIR.");
        // Trivy's built-in failover does not try ghcr.io after a bare layer 404.
        // Each separate download attempt may fail for any reason; a scan never runs here.
        foreach (var repo in new[] { Mirror, Ghcr })
        {
            int exit;
            try { exit = run(["image", "--download-db-only", "--no-progress", "--cache-dir", cache, "--db-repository", repo]); }
            catch (Win32Exception error)
            {
                output.WriteLine($"Warning: Trivy could not start ({error.NativeErrorCode}).");
                continue;
            }
            if (exit == 0 && File.Exists(Path.Combine(cache, "db", "trivy.db")))
            {
                output.WriteLine($"Vulnerability database from {repo}");
                return true;
            }
            output.WriteLine($"Warning: No vulnerability database from {repo} (exit {exit})");
        }
        var failure = $"No vulnerability database from any of {Mirror}, {Ghcr}, so no scan can run";
        var saved = fallback is null ? null : Path.Combine(fallback, "db");
        if (saved is not null && File.Exists(Path.Combine(saved, "trivy.db")) &&
            File.Exists(Path.Combine(saved, "metadata.json")) &&
            DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(saved, "metadata.json")) < TimeSpan.FromHours(48))
        {
            output.WriteLine($"Warning: {failure}; using main's cached vulnerability database");
            Copy(saved, Path.Combine(cache, "db"));
            return false;
        }
        throw new InvalidOperationException(failure);
    }

    static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var directory in Directory.EnumerateDirectories(source))
            Copy(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }
}

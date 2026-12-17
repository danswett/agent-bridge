using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

[Trait("Category", "Process")]
public class BenchMicroWorkflowTests
{
    static YamlMappingNode Step()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
            ".github", "workflows", "perf.yml"))));
        var job = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"])["perf"];
        return ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("name", out var name) && name.ToString().StartsWith("bench-micro,", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Windows", "X64", "win-x64")]
    [InlineData("Windows", "ARM64", "win-arm64")]
    [InlineData("Linux", "X64", "linux-x64")]
    [InlineData("Linux", "ARM64", "linux-arm64")]
    public void Native_benchmark_arguments_and_sorted_reports_survive_the_shell_cutover(string os, string arch, string rid)
    {
        var result = Run(os, arch);
        Assert.True(result.Code == 0, result.Output);
        Assert.Equal(["run", "-c", "Release", "--project", "tests/AgentBridge.Benchmarks", "--",
            "--filter", "*", "--artifacts", result.Perf + "/bench-micro", "--summary", result.Perf + $"/bench-micro-{rid}.json"],
            result.Arguments);
        Assert.Equal($"existing\n## bench-micro, {rid}\n\n# A\n\n# B\n\n", result.Summary);
    }

    [Fact]
    public void A_failed_native_benchmark_keeps_its_exit_code_and_does_not_append_stale_reports()
    {
        var result = Run("Windows", "X64", exit: 23);
        Assert.Equal(23, result.Code);
        Assert.NotEmpty(result.Arguments);
        Assert.Equal("existing\n", result.Summary);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void Empty_results_are_allowed_but_a_missing_results_directory_is_an_explicit_failure(bool missing, int code)
    {
        var result = Run("Linux", "X64", empty: true, missing: missing);
        Assert.Equal(code, result.Code);
        Assert.DoesNotContain("*-report-github.md", result.Summary, StringComparison.Ordinal);
        if (missing) Assert.Contains("Benchmark results directory is missing.", result.Output, StringComparison.Ordinal);
        else Assert.Equal("existing\n## bench-micro, linux-x64\n\n", result.Summary);
    }

    sealed record Result(int Code, string Output, string[] Arguments, string Summary, string Perf);

    static Result Run(string os, string arch, int exit = 0, bool empty = false, bool missing = false)
    {
        var step = Step();
        Assert.Equal("bash", step["shell"].ToString());
        Assert.False(step.Children.ContainsKey("continue-on-error"));
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"bench micro-{Guid.NewGuid():N}")).FullName;
        try
        {
            var perf = Path.Combine(directory, "perf");
            var results = Path.Combine(perf, "bench-micro", "results");
            if (!missing) Directory.CreateDirectory(results);
            if (!empty)
            {
                File.WriteAllText(Path.Combine(results, "B-report-github.md"), "# B\n");
                File.WriteAllText(Path.Combine(results, "A-report-github.md"), "# A\n");
                File.WriteAllText(Path.Combine(results, "ignored.txt"), "not a report");
            }
            var summary = Path.Combine(directory, "summary");
            var arguments = Path.Combine(directory, "arguments");
            File.WriteAllText(summary, "existing\n");
            var bash = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")
                : "/bin/bash";
            var script = """
                dotnet() { printf '%s\n' "$@" > "$ARGS_LOG"; return "$DOTNET_EXIT"; }
                """ + "\n" + step["run"];
            var scriptPath = Path.Combine(directory, "step.sh");
            File.WriteAllText(scriptPath, script);
            var start = new ProcessStartInfo(bash, ["--noprofile", "--norc", "-e", "-o", "pipefail", scriptPath.Replace('\\', '/')])
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var (key, value) in new[] { ("RUNNER_OS", os), ("RUNNER_ARCH", arch),
                ("RUNNER_TEMP", ShellPath(directory, os)), ("GITHUB_STEP_SUMMARY", ShellPath(summary, os)),
                ("ARGS_LOG", arguments.Replace('\\', '/')), ("DOTNET_EXIT", exit.ToString(System.Globalization.CultureInfo.InvariantCulture)) })
                start.Environment[key] = value;
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            return new(process.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult(),
                File.Exists(arguments) ? File.ReadAllLines(arguments) : [], File.ReadAllText(summary), perf.Replace('\\', '/'));
        }
        finally { Directory.Delete(directory, true); }
    }

    static string ShellPath(string path, string os) => os == "Windows" ? path.Replace('/', '\\') : path.Replace('\\', '/');
}

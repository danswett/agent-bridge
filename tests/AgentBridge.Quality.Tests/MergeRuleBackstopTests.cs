using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class MergeRuleBackstopTests
{
    [Fact]
    public void Cron_checks_the_queue_before_joining_the_writer_and_other_events_bypass_it()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "merge-rule.yml"))));
        var document = (YamlMappingNode)yaml.Documents[0].RootNode;
        var jobs = (YamlMappingNode)document["jobs"];
        var evaluate = (YamlMappingNode)jobs["evaluate"];
        Assert.True(evaluate.Children.ContainsKey(new YamlScalarNode("needs")),
            "Cron must check queued evaluations before entering the shared writer queue.");
        Assert.Equal("backstop", evaluate["needs"].ToString());
        var backstop = (YamlMappingNode)jobs["backstop"];
        Assert.Equal("github.event_name == 'schedule'", backstop["if"].ToString());
        Assert.Contains("always()", evaluate["if"].ToString());
        Assert.Contains("github.event_name != 'schedule' || needs.backstop.outputs.proceed != 'false'", evaluate["if"].ToString());
        Assert.False(MergeRuleTests.IfExpression.Evaluate(((YamlMappingNode)document["concurrency"])["cancel-in-progress"].ToString().Replace("${{", "").Replace("}}", ""),
            new Dictionary<string, string?> { ["github.event_name"] = "schedule" }));
        Assert.Equal("false", ((YamlMappingNode)evaluate["concurrency"])["cancel-in-progress"].ToString());
    }

    [Fact]
    public void The_backstop_builds_main_before_exposing_its_read_only_token_to_the_native_command()
    {
        var steps = BackstopSteps();
        var checkout = steps.Single(s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/checkout@", StringComparison.Ordinal));
        Assert.Equal("main", ((YamlMappingNode)checkout["with"])["ref"].ToString());
        Assert.Equal("false", ((YamlMappingNode)checkout["with"])["persist-credentials"].ToString());
        var setup = steps.FindIndex(s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/setup-dotnet@", StringComparison.Ordinal));
        var build = steps.FindIndex(s => s.Children.TryGetValue("run", out var run) &&
            run.ToString().StartsWith("dotnet build tools/AgentBridge.Quality ", StringComparison.Ordinal));
        var queue = steps.FindIndex(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "queue");
        Assert.True(setup >= 0 && build > setup && queue > build);
        Assert.All(steps.Take(queue), step => Assert.False(step.Children.ContainsKey("env")));
        Assert.Equal("${{ github.token }}", ((YamlMappingNode)steps[queue]["env"])["GH_TOKEN"].ToString());
        Assert.DoesNotContain("merge-rule-backstop.ps1", steps[queue]["run"].ToString());
    }

    [Theory]
    [InlineData("::warning::Uncertain queue; cron proceeds.\nproceed=true\n", 0, 0, "proceed=true\n")]
    [InlineData("Fresh queued evaluations; cron yields.\nproceed=false\n", 0, 0, "proceed=false\n")]
    [InlineData("native command failed\n", 23, 23, "")]
    [InlineData("missing verdict\n", 0, 1, "")]
    [InlineData("proceed=invalid\n", 0, 1, "")]
    [Trait("Category", "Process")]
    public async Task The_native_step_exports_only_a_valid_verdict_and_preserves_failures(
        string reply, int nativeExit, int expectedExit, string expectedOutput)
    {
        var step = BackstopSteps().Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "queue");
        Assert.Equal("bash", step["shell"].ToString());
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"backstop step-{Guid.NewGuid():N}")).FullName;
        try
        {
            var script = Path.Combine(directory, "step.sh");
            var outputFile = Path.Combine(directory, "output");
            var arguments = Path.Combine(directory, "arguments");
            File.WriteAllText(outputFile, "existing\n");
            File.WriteAllText(script, """
                dotnet() { printf '%s\n' "$@" > "$ARGS_LOG"; printf '%s' "$NATIVE_REPLY"; return "$NATIVE_EXIT"; }
                """ + "\n" + step["run"]);
            var bash = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")
                : "/bin/bash";
            var start = new ProcessStartInfo(bash, ["--noprofile", "--norc", "-e", "-o", "pipefail", script.Replace('\\', '/')])
            {
                WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var (key, value) in new[] { ("GITHUB_OUTPUT", outputFile.Replace('\\', '/')),
                ("GITHUB_REPOSITORY", "example/repo"), ("GITHUB_RUN_ID", "99"), ("ARGS_LOG", arguments.Replace('\\', '/')),
                ("NATIVE_REPLY", reply), ("NATIVE_EXIT", nativeExit.ToString(System.Globalization.CultureInfo.InvariantCulture)) })
                start.Environment[key] = value;
            using var process = Process.Start(start) ?? throw new InvalidOperationException("bash did not start.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var log = await stdout + await stderr;
            Assert.True(process.ExitCode == expectedExit, log);
            Assert.Equal("existing\n" + expectedOutput, File.ReadAllText(outputFile));
            Assert.Equal(["tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll",
                "merge-rule-backstop", "--repository", "example/repo", "--run-id", "99"], File.ReadAllLines(arguments));
            if (expectedExit == 0) Assert.Contains(reply.TrimEnd(), log);
        }
        finally { Directory.Delete(directory, true); }
    }

    static List<YamlMappingNode> BackstopSteps()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
            ".github", "workflows", "merge-rule.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"];
        return ((YamlSequenceNode)((YamlMappingNode)jobs["backstop"])["steps"]).Children.Cast<YamlMappingNode>().ToList();
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task Cron_yields_only_to_fresh_queued_scoped_evaluations_and_unreadable_state_runs()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var start = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-File", Path.Combine(root, "quality", "test-merge-rule-backstop.ps1") })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, (await output) + (await error));
    }
}

using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Protocol;
using Xunit;
using Xunit.Abstractions;

public sealed class HostCliProcessTests(ITestOutputHelper output)
{
    const string Id = "88888888-8888-4888-8888-888888888888";

    [Trait("Category", "Process")]
    [Fact]
    public async Task Cli_sessions_command_prints_fixture_sessions_and_leaves_roots_unchanged()
    {
        using var fixture = new Fixture();
        using var agent = StartFixtureAgent(fixture);
        try
        {
            // Discovery reads only the pid's name, start time, parent and command line, all set once Process.Start
            // returns; the child then blocks on our open stdin. No wall-clock wait for its output (#6323).
            Assert.False(agent.HasExited, "The fixture agent exited before discovery could see it.");
            Fixture.Append(fixture.CopilotSession(Id, agent.Id, "Fixture CLI session", DateTimeOffset.UtcNow),
                Copilot.User("Fixture request", 1), Copilot.Assistant("Fixture response", 2), Copilot.TurnEnd(3));
            var observation = new SystemProcessInspector().Observe(AgentKind.Copilot);
            var seen = observation.Processes.SingleOrDefault(p => p.Id == agent.Id);
            var lockWrite = File.GetLastWriteTimeUtc(Path.Combine(fixture.CopilotHome, "session-state", Id, $"inuse.{agent.Id}.lock"));
            var generationMatches = seen?.StartedAt is not { } started || lockWrite >= started.UtcDateTime - TimeSpan.FromSeconds(1);
            output.WriteLine($"Parent inspector: fixturePid={agent.Id}; listed={observation.Listed}; known={observation.Known}; matched={seen is not null}; unidentified={observation.Unidentified.Any(p => p.Id == agent.Id)}");
            output.WriteLine($"lockUtc={lockWrite:O}; processStartUtc={agent.StartTime.ToUniversalTime():O}; observedStartUtc={seen?.StartedAt:O}; generationMatches={generationMatches}");
            var result = await RunCli(fixture, "sessions", "--compact");
            Assert.Equal(0, result.ExitCode);
            Assert.Empty(result.Error);
            using var json = JsonDocument.Parse(result.Output);
            var session = Assert.Single(json.RootElement.GetProperty("sessions").EnumerateArray());
            Assert.Equal(Id, session.GetProperty("id").GetString());
            Assert.Equal("Fixture CLI session", session.GetProperty("title").GetString());
        }
        finally
        {
            if (!agent.HasExited) { agent.Kill(); }
            await agent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // #8812 review: the fence's one-process lookup agrees with the scan for its own process, and is false for another start, another
    // agent's image, or a process that has gone.
    [Trait("Category", "Process")]
    [Fact]
    public async Task The_inspector_finds_one_process_by_its_pid_start_and_agent()
    {
        using var fixture = new Fixture();
        using var agent = StartFixtureAgent(fixture);
        var (inspector, started) = (new SystemProcessInspector(), default(DateTimeOffset));
        try
        {
            Assert.Equal("ready", await agent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            started = Assert.Single(inspector.GetAgentProcesses(AgentKind.Copilot), p => p.Id == agent.Id).StartedAt!.Value;
            Assert.True(inspector.IsRunning(AgentKind.Copilot, agent.Id, started));
            Assert.False(inspector.IsRunning(AgentKind.Copilot, agent.Id, started.AddSeconds(1)));
            Assert.False(inspector.IsRunning(AgentKind.Claude, agent.Id, started));
        }
        finally
        {
            if (!agent.HasExited) { agent.Kill(); }
            await agent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(inspector.IsRunning(AgentKind.Copilot, agent.Id, started));
    }

    [Trait("Category", "Process")]
    [Fact]
    public async Task Cli_get_without_a_known_session_exits_nonzero_with_the_reason_on_stderr()
    {
        using var fixture = new Fixture();
        var result = await RunCli(fixture, "get", Id);
        Assert.Equal(1, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.True(json.RootElement.GetProperty("missing").GetBoolean());
        Assert.Contains("not found", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Trait("Category", "Process")]
    [Theory]
    [InlineData("launch")]
    [InlineData("end")]
    public async Task Cli_fleet_verbs_dispatch_to_their_own_command_and_launch_still_reaches_the_launch_cli(string verb)
    {
        using var fixture = new Fixture();
        var result = await RunCli(fixture, ["fleet", verb], addRoot: false);
        Assert.Equal(2, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal(verb, json.RootElement.GetProperty("action").GetString());
        Assert.Contains($"fleet {verb}:", result.Error, StringComparison.Ordinal);
    }

    [Trait("Category", "Process")]
    [Fact]
    public async Task Cli_process_tests_start_the_product_host_executable_not_the_rehearsal_parser()
    {
        using var fixture = new Fixture();
        Assert.Equal("agent-bridge-host.dll", Path.GetFileName(typeof(HostSettings).Assembly.Location));
        var result = await RunCli(fixture, "sessions");
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Empty(json.RootElement.GetProperty("sessions").EnumerateArray());
        Assert.True(json.RootElement.GetProperty("revision").GetInt64() >= 0);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("relative")]
    [InlineData("nonexistent")]
    [InlineData("--copilot-home")]
    [InlineData("--claude-home")]
    [InlineData("--codex-home")]
    [InlineData("--profile")]
    [InlineData("command")]
    public void Cli_read_root_refuses_ambiguous_roots_before_reading_sessions(string refusal)
    {
        // In-process: these refusals are decided before any read, so they need no CLI process start (#6320-#6322).
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "home"));
        string[] arguments = refusal switch
        {
            "missing" => ["sessions", "--read-root"],
            "relative" => ["sessions", "--read-root", "relative-home"],
            "nonexistent" => ["sessions", "--read-root", Path.Combine(fixture.Root, "absent")],
            "--copilot-home" or "--claude-home" or "--codex-home" or "--profile" =>
                ["sessions", "--read-root", Path.Combine(fixture.Root, "home"), refusal, "conflict"],
            _ => ["usage", "--read-root", Path.Combine(fixture.Root, "home")],
        };
        var before = fixture.Listing();
        var refused = Assert.Throws<ArgumentException>(() => ReadCommandRoots.Resolve(arguments,
            () => throw new InvalidOperationException("A refused read must not consult current-user roots.")));
        Assert.Contains("--read-root", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, fixture.Listing());
    }

    [Trait("Category", "Process")]
    [Fact]
    public async Task Cli_read_root_refusal_exits_2_with_the_reason_on_stderr_and_nothing_on_stdout()
    {
        using var fixture = new Fixture();
        var result = await RunCli(fixture, ["sessions", "--read-root", "relative-home"], addRoot: false);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("--read-root", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_read_root_uses_no_default_roots_and_without_it_preserves_existing_defaults()
    {
        using var fixture = new Fixture();
        var defaults = fixture.Options();
        Assert.Same(defaults, ReadCommandRoots.Resolve(["sessions"], () => defaults));
        var home = Directory.CreateDirectory(Path.Combine(fixture.Root, "home")).FullName;
        var isolated = ReadCommandRoots.Resolve(["sessions", "--read-root", home],
            () => throw new InvalidOperationException("Isolated reads must not consult current-user roots."));
        Assert.Equal(fixture.CopilotHome, isolated.CopilotHome);
        Assert.Equal(fixture.ClaudeHome, isolated.ClaudeHome);
        Assert.Equal(fixture.CodexHome, isolated.CodexHome);
        Assert.Equal([fixture.ClaudeRegistrations], isolated.ClaudeRegistrationRoots);
        Assert.Equal([fixture.CodexRegistrations], isolated.CodexRegistrationRoots);
        Assert.Equal([Path.Combine(home, ".agent-bridge")], isolated.UsageProbeRoots);
    }

    internal static Process StartFixtureAgent(Fixture fixture)
    {
        // A renamed native shell blocked on our stdin keeps discovery's matching pid alive.
        var executable = Path.Combine(fixture.Root, OperatingSystem.IsWindows() ? "copilot.exe" : "copilot");
        File.Copy(OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
            : Path.Combine(Path.DirectorySeparatorChar.ToString(), "bin", "sh"), executable);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in OperatingSystem.IsWindows() ? new[] { "/d", "/q", "/c", "echo ready&set /p fixture=" }
            : ["-c", "printf 'ready\\n'; read fixture"])
        { start.ArgumentList.Add(argument); }
        return Process.Start(start)!;
    }

    static Task<Result> RunCli(Fixture fixture, string command, params string[] arguments) =>
        RunCli(fixture, [command, .. arguments]);

    static async Task<Result> RunCli(Fixture fixture, string[] arguments, bool addRoot = true)
    {
        var home = Path.Combine(fixture.Root, "home");
        foreach (var directory in new[] { fixture.CopilotHome, fixture.ClaudeHome, fixture.CodexHome,
            fixture.ClaudeRegistrations, fixture.CodexRegistrations, Path.Combine(home, ".agent-bridge"), Path.Combine(fixture.Root, "tmp") })
        { Directory.CreateDirectory(directory); }
        var before = fixture.Listing();
        var assembly = typeof(HostSettings).Assembly.Location;
        var testAssembly = typeof(HostCliProcessTests).Assembly.Location;
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = fixture.Root,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        // Execute the product entry point with the already-built test dependency closure.
        foreach (var argument in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), assembly }.Concat(arguments))
        { start.ArgumentList.Add(argument); }
        if (addRoot)
        {
            start.ArgumentList.Add("--read-root");
            start.ArgumentList.Add(home);
        }
        start.Environment["TMP"] = start.Environment["TEMP"] = Path.Combine(fixture.Root, "tmp");
        AgentBridge.Host.Tests.HostProcessIsolation.Isolate(start, Path.Combine(fixture.Root, "profiles")); // beside the fixture's home, not in it (#4520)
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(before, fixture.Listing());
        return new(child.ExitCode, await output, await error);
    }

    sealed record Result(int ExitCode, string Output, string Error);
}

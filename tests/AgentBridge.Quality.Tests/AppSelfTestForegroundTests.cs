using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class AppSelfTestForegroundTests
{
    static readonly AppSelfTestForegroundCommand.Window Terminal = new(10, 42,
        "CASCADIA_HOSTING_WINDOW_CLASS", "WindowsTerminal", @"C:\Windows\system32\wsl.exe");
    static readonly AppSelfTestForegroundCommand.Window Other = new(20, 43, "OtherClass", "OtherProcess", "Other window");

    sealed class Desktop : AppSelfTestForegroundCommand.IDesktop
    {
        public AppSelfTestForegroundCommand.Window Owner = Terminal, NextOwner = Other;
        public bool Accepted = true, Replaced;
        public int Waits, Requests, Reads;
        public int MinimizedAfter = 2, ReleasedAfter = 2;
        public AppSelfTestForegroundCommand.Window Foreground() =>
            (++Reads > 1 && Replaced) || (Requests > 0 && Waits >= ReleasedAfter) ? NextOwner : Owner;
        public bool Minimize(AppSelfTestForegroundCommand.Window window)
        {
            Assert.Equal(Terminal, window);
            Requests++;
            return Accepted;
        }
        public bool IsMinimized(AppSelfTestForegroundCommand.Window window) => Waits >= MinimizedAfter;
    }

    static (int Code, string Log) Prepare(Desktop desktop, bool hostedArm64 = true)
    {
        using var output = new StringWriter();
        var code = AppSelfTestForegroundCommand.Prepare(hostedArm64, desktop,
            () => TimeSpan.FromSeconds(desktop.Waits), () => desktop.Waits++, output);
        return (code, output.ToString());
    }

    [Fact]
    public void The_preflight_waits_for_the_terminal_to_minimize_and_release_foreground_without_reissuing_the_request()
    {
        var desktop = new Desktop { ReleasedAfter = 3 };
        var (code, log) = Prepare(desktop);
        Assert.Equal(0, code);
        Assert.Equal(3, desktop.Waits);
        Assert.Equal(1, desktop.Requests);
        Assert.Contains("WindowsTerminal", log);
        Assert.Contains("OtherProcess", log);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    public void Both_minimization_and_foreground_release_are_required_before_the_deadline(int minimizedAfter, int releasedAfter)
    {
        var desktop = new Desktop { MinimizedAfter = minimizedAfter, ReleasedAfter = releasedAfter };
        var (code, log) = Prepare(desktop);
        Assert.Equal(1, code);
        Assert.Equal(5, desktop.Waits);
        Assert.Equal(1, desktop.Requests);
        Assert.Contains("did not minimize and release foreground", log);
    }

    [Fact]
    public void A_refused_minimize_is_an_explicit_failure_without_waiting_or_retrying()
    {
        var desktop = new Desktop { Accepted = false };
        var (code, log) = Prepare(desktop);
        Assert.Equal(1, code);
        Assert.Equal(1, desktop.Requests);
        Assert.Equal(0, desktop.Waits);
        Assert.Contains("minimize request refused", log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_changed_foreground_owner_is_not_minimized_using_the_old_snapshot(bool reusedHandle)
    {
        var desktop = new Desktop { Replaced = true, NextOwner = reusedHandle ? Terminal with { ProcessId = 99 } : Other };
        var (code, log) = Prepare(desktop);
        Assert.Equal(1, code);
        Assert.Equal(0, desktop.Requests);
        Assert.Contains("changed before minimization", log);
    }

    [Fact]
    public void A_second_terminal_owning_foreground_is_not_a_successful_preflight()
    {
        var desktop = new Desktop { NextOwner = Terminal with { Handle = 30, ProcessId = 99 } };
        Assert.Equal(1, Prepare(desktop).Code);
        Assert.Equal(1, desktop.Requests);
        Assert.Equal(5, desktop.Waits);
    }

    [Theory]
    [InlineData("OtherClass", "WindowsTerminal")]
    [InlineData("CASCADIA_HOSTING_WINDOW_CLASS", "OtherProcess")]
    public void Unrelated_foreground_windows_are_logged_but_never_manipulated(string className, string processName)
    {
        var desktop = new Desktop { Owner = Terminal with { ClassName = className, ProcessName = processName } };
        var (code, log) = Prepare(desktop);
        Assert.Equal(0, code);
        Assert.Equal(0, desktop.Requests);
        Assert.Equal(0, desktop.Waits);
        Assert.Contains(processName, log);
    }

    [Fact]
    public void Outside_hosted_arm64_the_preflight_refuses_before_reading_or_changing_the_desktop()
    {
        var desktop = new Desktop();
        var (code, _) = Prepare(desktop, hostedArm64: false);
        Assert.Equal(2, code);
        Assert.Equal(0, desktop.Reads);
        Assert.Equal(0, desktop.Requests);
    }

    [Fact]
    public void The_installed_app_is_launched_only_after_the_arm64_preflight_succeeds()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"];
        var steps = (YamlSequenceNode)((YamlMappingNode)jobs["app-installer"])["steps"];
        var script = steps.Children.Cast<YamlMappingNode>().Select(step =>
            step.Children.TryGetValue("run", out var run) ? run.ToString() : "").Single(run => run.Contains("./build/app-self-test.ps1", StringComparison.Ordinal));
        Assert.Contains("""
            if ($env:RUNNER_ARCH -eq 'ARM64') {
              dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll app-self-test-foreground
              if ($LASTEXITCODE) { exit $LASTEXITCODE }
            }
            ./build/app-self-test.ps1
            """.Replace("\r\n", "\n", StringComparison.Ordinal), script.Replace("\r\n", "\n", StringComparison.Ordinal));
    }
}

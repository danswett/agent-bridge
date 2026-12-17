using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed class PathHealthTests
{
    [Theory]
    [InlineData(30000, 0, false)]
    [InlineData(30001, 0, true)]
    [InlineData(0, 30000, false)]
    [InlineData(0, 30001, true)]
    public void Either_inherited_or_registry_built_PATH_can_report_overflow(int process, int registry, bool overflow)
    {
        var health = PathHealth.Inspect(new string('p', process), "m", new string('u', Math.Max(0, registry - 2)), @"C:\Users\CANARY");
        Assert.Equal(overflow, health.Overflow);
        Assert.Equal(overflow, health.Warning is not null);
        if (overflow) { Assert.Contains("PATH overflow", health.Warning); }
    }

    [Fact]
    public void Foreign_tools_are_named_without_disclosing_paths_and_the_canonical_tools_are_allowed()
    {
        const string home = @"C:\Users\CANARY";
        var canonical = $""" "{home}\.dotnet\tools\" ;%USERPROFILE%\.dotnet\tools """;
        Assert.Null(PathHealth.Inspect(canonical, "", "", home).Warning);
        var health = PathHealth.Inspect(canonical + @";C:/private/CANARY/.dotnet/tools/;C:\other\bin", "", "", home);
        Assert.True(health.Overflow);
        Assert.Contains("foreign .dotnet\\tools entries 1", health.Warning);
        Assert.Contains("restart the host", health.Warning);
        Assert.DoesNotContain("CANARY", health.Summary);
        Assert.DoesNotContain("private", health.Warning);
        Assert.True(PathHealth.Inspect("", "", @"C:\private\CANARY\.dotnet\tools", home).Overflow);
    }

    [Fact]
    public void An_unreadable_registry_is_explicit_not_a_healthy_PATH_result()
    {
        var health = PathHealth.Read(target => target == EnvironmentVariableTarget.Process ? "safe" : throw new UnauthorizedAccessException("CANARY"), @"C:\Users\CANARY", true);
        Assert.Equal(DiagnosticsPathState.Unavailable, health.State);
        Assert.Contains("PATH check unavailable", health.Warning);
        Assert.DoesNotContain("CANARY", health.Summary);
    }

    [Fact]
    public async Task Host_status_and_health_diagnostics_surface_the_injected_warning_without_PATH_contents()
    {
        var health = PathHealth.Inspect(new string('x', 33000) + "CANARY", "", "", @"C:\Users\CANARY");
        var folder = Directory.CreateTempSubdirectory("ab-path-").FullName;
        try
        {
            var control = new HostControl(new HostControlOptions
            {
                Profile = "test", Folder = folder, Version = "0.1.0", Machine = new("test", "Test", "windows", "0.1.0"),
                Running = new(true), SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { },
                Stop = () => { }, Restart = () => { }, PathWarning = () => health.Warning,
            });
            Assert.Equal(health.Warning, control.Status().PathWarning);
            var diagnostics = new RemoteDiagnostics(_ => true, null, "0.1.0", true, () => null,
                () => (DiagnosticsReadOnly.None, null), pathState: health.State);
            var snapshot = await diagnostics.SnapshotAsync(1, DateTimeOffset.UtcNow);
            Assert.Equal(DiagnosticsPathState.Overflow, snapshot.Host.PathState);
            Assert.DoesNotContain("CANARY", JsonSerializer.Serialize(snapshot, ProtocolJson.Options));
        }
        finally { Directory.Delete(folder, true); }
    }
}

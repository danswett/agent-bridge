using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Protocol;
using Xunit;

public sealed class CopilotStartupTests
{
    const string Id = "11111111-1111-4111-8111-111111111111";
    const string Shim = @"""C:\Program Files\Microsoft VS Code\bin\copilot-shim\copilot.exe"" --session-id " + Id;
    const string Cli = @"""C:\Users\u\AppData\Local\GitHubCopilotCLI\copilot.exe"" --session-id " + Id;

    sealed class Listing : IProcessInspector
    {
        public List<SystemProcessInspector.ListedProcess> Processes = [];
        public bool Listed = true;
        public IReadOnlyList<AgentProcess> GetAgentProcesses(AgentKind agent) => Observe(agent).Processes;
        public AgentProcessObservation Observe(AgentKind agent) => agent != AgentKind.Copilot ? new([], true)
            : SystemProcessInspector.Classify(agent, "copilot", Processes, Listed, true, _ => false).Observation;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_launched_root_then_its_proved_shim_child_register_without_a_hold(bool shim)
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        var listing = new Listing { Processes = [new("copilot", 100, at, shim ? Shim : Cli)] };
        await using var source = new SessionSource(f.Options(), listing, f.Time);
        source.PendingCopilotLaunches = () => [new(Id, 100, at, at.AddMinutes(10))];
        await source.RefreshAsync();
        Assert.Null(source.Held);
        Assert.Empty(source.Snapshot());
        var pid = shim ? 101 : 100;
        if (shim) { listing.Processes.Add(new("copilot", pid, at.AddMilliseconds(10), Cli, 100)); }
        await source.RefreshAsync();
        Assert.Null(source.Held);
        Fixture.Append(f.CopilotSession(Id, pid, lockWrite: at.AddSeconds(1)), Copilot.User("hello", 1));
        await source.RefreshAsync();
        Assert.Equal(Id, Assert.Single(source.Snapshot()).Id);
        Assert.Null(source.Held);
        source.PendingCopilotLaunches = () => [];
        await source.RefreshAsync();
        Assert.Null(source.Held);
    }

    [Theory]
    [InlineData("no record")]
    [InlineData("expired")]
    [InlineData("reused root")]
    [InlineData("unknown root start")]
    [InlineData("unknown child start")]
    [InlineData("reused parent")]
    [InlineData("unknown parent")]
    [InlineData("different arguments")]
    [InlineData("another descendant")]
    [InlineData("real CLI parent")]
    [InlineData("two children")]
    public async Task A_child_without_a_current_proved_launch_identity_still_holds(string missing)
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        var listing = new Listing { Processes = [new("copilot", 100, at, Shim), new("copilot", 101, at.AddMilliseconds(10), Cli, 100)] };
        var launches = new List<PendingCopilotLaunch> { new(Id, 100, at, at.AddMinutes(10)) };
        switch (missing)
        {
            case "no record": launches.Clear(); break;
            case "expired": f.Time.Advance(TimeSpan.FromMinutes(10)); break;
            case "reused root": listing.Processes[0] = listing.Processes[0] with { StartedAt = at.AddMilliseconds(1) }; break;
            case "unknown root start": listing.Processes[0] = listing.Processes[0] with { StartedAt = null }; break;
            case "unknown child start": listing.Processes[1] = listing.Processes[1] with { StartedAt = null }; break;
            case "reused parent": listing.Processes[0] = listing.Processes[0] with { StartedAt = at.AddSeconds(1) }; break;
            case "unknown parent": listing.Processes[1] = listing.Processes[1] with { Parent = null }; break;
            case "different arguments": listing.Processes[1] = listing.Processes[1] with { CommandLine = Cli + " --resume" }; break;
            case "another descendant": listing.Processes[1] = listing.Processes[1] with { Parent = 999 }; break;
            case "real CLI parent": listing.Processes[0] = listing.Processes[0] with { CommandLine = Cli }; break;
            case "two children": listing.Processes.Add(new("copilot", 102, at.AddSeconds(1), Cli, 100)); break;
            default: throw new ArgumentException(missing);
        }
        await using var source = new SessionSource(f.Options(), listing, f.Time);
        source.PendingCopilotLaunches = () => launches;
        await source.RefreshAsync();
        Assert.NotNull(source.Held);
        Assert.Empty(source.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_known_startup_never_hides_an_unrelated_process_or_a_failed_listing(bool unreadable)
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        var listing = new Listing { Listed = !unreadable, Processes = [new("copilot", 100, at, Cli)] };
        if (!unreadable) { listing.Processes.Add(new("copilot", 200, at, Cli)); }
        await using var source = new SessionSource(f.Options(), listing, f.Time);
        source.PendingCopilotLaunches = () => [new(Id, 100, at, at.AddMinutes(10))];
        await source.RefreshAsync();
        Assert.Equal(unreadable ? "the copilot processes could not be listed" : "an unrecognised copilot process (pid 200)", source.Held?.Reason);
    }
}

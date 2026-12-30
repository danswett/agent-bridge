using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Protocol;
using Xunit;

// #9142 (one VM, pid 55840): a Claude the host launched held discovery as unrecognised from the second it started until its session
// registered, minutes later. While the launch is followed (pid and start, before Until, its session not yet listed) its process and
// that process's direct Claude children hold nothing; an expired or unknown launch holds nothing and claims nothing.
public class ClaudeLaunchStartupTests
{
    const string Id = "5ec3b9c5-0000-4000-8000-000000000001";
    const int Launched = 55840, Helper = 14100, Stranger = 600;
    const string Cli = @"C:\Users\u\.local\bin\claude.exe --session-id " + Id;

    sealed class Listing : IProcessInspector
    {
        public Dictionary<int, SystemProcessInspector.ListedProcess> Running { get; } = [];
        public void Run(int pid, string? commandLine, DateTimeOffset? started, int? parent = null) => Running[pid] = new("claude", pid, started, commandLine, parent);
        public IReadOnlyList<AgentProcess> GetAgentProcesses(AgentKind agent) => Observe(agent).Processes;
        public AgentProcessObservation Observe(AgentKind agent) => agent != AgentKind.Claude ? new([], true)
            : SystemProcessInspector.Classify(agent, "claude", Running.Values, listed: true, windows: true, _ => false).Observation;
    }

    static (Listing Processes, SessionSource Source) Launch(Fixture f, DateTimeOffset at)
    {
        Directory.CreateDirectory(Path.Combine(f.ClaudeHome, "sessions"));
        var processes = new Listing();
        processes.Run(Launched, Cli, at);
        return (processes, new SessionSource(f.Options(), processes, f.Time));
    }

    [Fact]
    public async Task A_launched_claude_and_its_direct_helper_hold_nothing_on_the_first_pass_and_its_session_lists_once_registered()
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        var (processes, source) = Launch(f, at);
        await using var _ = source;
        processes.Run(Helper, "rg --ant-search-server", at.AddSeconds(1), Launched);
        source.PendingClaudeLaunches = () => [new(Id, Launched, at, at.AddMinutes(10))];

        await source.RefreshAsync();
        Assert.Null(source.Held);
        Assert.Empty(source.Snapshot());

        Fixture.Append(f.ClaudeTranscript(Id), Claude.User("hi", 1));
        f.ClaudeSessionFile(Launched, Id, at);
        await source.RefreshAsync();
        Assert.Null(source.Held);
        Assert.Equal(Id, Assert.Single(source.Snapshot()).Id);
    }

    [Theory]
    [InlineData("no record")]
    [InlineData("expired")]
    [InlineData("reused pid")]
    [InlineData("unknown start")]
    [InlineData("its session is listed")]
    public async Task A_launched_claude_without_a_current_proved_launch_still_holds(string missing)
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        var (processes, source) = Launch(f, at);
        await using var _ = source;
        processes.Run(Helper, "rg --ant-search-server", at.AddSeconds(1), Launched);
        var launches = new List<PendingClaudeLaunch> { new(Id, Launched, at, at.AddMinutes(10)) };
        switch (missing)
        {
            case "no record": launches.Clear(); break;
            case "expired": f.Time.Advance(TimeSpan.FromMinutes(10)); break;
            case "reused pid": processes.Run(Launched, Cli, at.AddMilliseconds(1)); break;
            case "unknown start": processes.Run(Launched, Cli, null); break;
            case "its session is listed":
                const string Other = "22222222-2222-4222-8222-222222222222";
                Fixture.Append(f.ClaudeTranscript(Id), Claude.User("hi", 1));
                f.ClaudeSessionFile(Stranger, Id, at);
                processes.Run(Stranger, @"C:\Users\u\.local\bin\claude.exe --resume " + Other, at);
                break;
            default: throw new ArgumentException(missing);
        }
        source.PendingClaudeLaunches = () => launches;

        await source.RefreshAsync();

        Assert.NotNull(source.Held);
        Assert.Contains($"an unrecognised claude process (pid {Launched})", source.Held.Reason);
    }

    [Fact]
    public async Task A_launch_naming_no_running_process_holds_nothing_and_excuses_no_stranger()
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        var (processes, source) = Launch(f, at);
        await using var _ = source;
        processes.Running.Remove(Launched);
        source.PendingClaudeLaunches = () => [new(Id, Launched, at, at.AddMinutes(10))];
        await source.RefreshAsync();
        Assert.Null(source.Held);

        processes.Run(Stranger, Cli, at.AddSeconds(1));
        await source.RefreshAsync();
        Assert.Equal($"an unrecognised claude process (pid {Stranger})", source.Held?.Reason);
    }
}

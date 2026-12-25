using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Core.Usage;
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
        public Action? OnObserve;
        public IReadOnlyList<AgentProcess> GetAgentProcesses(AgentKind agent) => Observe(agent).Processes;
        public AgentProcessObservation Observe(AgentKind agent)
        {
            if (agent != AgentKind.Copilot) { return new([], true); }
            OnObserve?.Invoke();
            return SystemProcessInspector.Classify(agent, "copilot", Processes, Listed, true, _ => false).Observation;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_startup_published_during_the_process_scan_is_seen_in_that_pass(bool preparing)
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        var listing = new Listing();
        var launches = new List<PendingCopilotLaunch>();
        listing.OnObserve = () =>
        {
            listing.Processes.Add(new("copilot", 100, at, Cli));
            launches.Add(new(Id, preparing ? 0 : 100, at, at.AddMinutes(10)));
        };
        if (preparing) { Fixture.Append(f.CopilotSession(Id, 100, lockWrite: at), Copilot.User("old resume", 1)); }
        await using var source = new SessionSource(f.Options(), listing, f.Time);
        source.PendingCopilotLaunches = () => launches.ToArray();
        await source.RefreshAsync();
        Assert.Null(source.Held);
        Assert.Empty(source.Snapshot());
    }

    // #8665: a resumed keeper's `copilot --acp` names no session and ACP session/load takes no lock, so only its keeper says whose it is.
    [Fact]
    public async Task A_keepers_acp_runtime_without_a_lock_is_the_process_of_the_session_its_keeper_named()
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        const string Acp = @"""C:\Users\u\AppData\Local\GitHubCopilotCLI\copilot.exe"" --acp";
        const string Console = @"""C:\Users\u\AppData\Local\GitHubCopilotCLI\copilot.exe""";
        var listing = new Listing { Processes = [new("copilot", 100, at, Acp), new("copilot", 200, at, Console)] };
        Fixture.Append(f.CopilotSession(Id, lockPid: null), Copilot.User("before the update", 1));
        await using var source = new SessionSource(f.Options(), listing, f.Time);
        var asked = new List<int>();
        source.HeadlessSessions = runtimes => { asked.AddRange(runtimes.Select(p => p.Id)); return runtimes.ToDictionary(p => p.Id, _ => Id); };
        await source.RefreshAsync();
        Assert.Equal([100], asked);
        Assert.Equal(Id, Assert.Single(source.Snapshot()).Id);
        Assert.Equal(100, source.ProcessOf(Id)?.Id);
    }

    // #9758 N10c: a headless (keeper) Copilot session paces the usage monitor exactly as a typed one does: it arrives once,
    // opens the busy pace, and asks the collector to release its hold.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_headless_copilot_session_paces_usage_as_a_typed_one_does(bool headless)
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        const string Acp = @"""C:\Users\u\AppData\Local\GitHubCopilotCLI\copilot.exe"" --acp";
        var listing = new Listing { Processes = [new("copilot", 100, at, headless ? Acp : Cli)] };
        Fixture.Append(f.CopilotSession(Id, headless ? null : 100), Copilot.User("hello", 1));
        await using var source = new SessionSource(f.Options(), listing, f.Time);
        if (headless)
        {
            source.HeadlessSessions = runtimes => runtimes.ToDictionary(p => p.Id, _ => Id);
            source.Headless = id => id == Id;
        }
        await source.RefreshAsync();
        var copilot = new PaceRecorder();
        await using var monitor = new UsageMonitor([copilot], source, new UsageOptions { CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome }, f.Time);

        await monitor.PassAsync();
        await monitor.PassAsync();

        Assert.Equal(AgentKind.Copilot, Assert.Single(source.Snapshot()).Agent);
        Assert.Equal([(true, true), (true, true)], copilot.Paced);
        Assert.Equal((1, 1), (copilot.Arrived, copilot.Opened));
    }

    sealed class PaceRecorder : IUsageCollector
    {
        public List<(bool Open, bool Busy)> Paced { get; } = [];
        public int Arrived { get; private set; }
        public int Opened { get; private set; }
        public AgentKind Agent => AgentKind.Copilot;
        public Task<AgentUsage?> CollectAsync(CancellationToken cancellationToken = default) => Task.FromResult<AgentUsage?>(null);
        public void Pace(bool sessionOpen, bool busy) => Paced.Add((sessionOpen, busy));
        public void SessionArrived() => Arrived++;
        public bool SessionOpened(DateTimeOffset now) { Opened++; return false; }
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
    [InlineData("child before parent")]
    [InlineData("reused parent")]
    [InlineData("unknown parent")]
    [InlineData("different arguments")]
    [InlineData("another descendant")]
    [InlineData("real CLI parent")]
    [InlineData("two children")]
    [InlineData("shim child")]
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
            case "child before parent": listing.Processes[1] = listing.Processes[1] with { StartedAt = at.AddMilliseconds(-1) }; break;
            case "reused parent": listing.Processes[0] = listing.Processes[0] with { StartedAt = at.AddSeconds(1) }; break;
            case "unknown parent": listing.Processes[1] = listing.Processes[1] with { Parent = null }; break;
            case "different arguments": listing.Processes[1] = listing.Processes[1] with { CommandLine = Cli + " --resume" }; break;
            case "another descendant": listing.Processes[1] = listing.Processes[1] with { Parent = 999 }; break;
            case "real CLI parent": listing.Processes[0] = listing.Processes[0] with { CommandLine = Cli }; break;
            case "two children": listing.Processes.Add(new("copilot", 102, at.AddSeconds(1), Cli, 100)); break;
            case "shim child": listing.Processes[1] = listing.Processes[1] with { CommandLine = Shim }; break;
            default: throw new ArgumentException(missing);
        }
        await using var source = new SessionSource(f.Options(), listing, f.Time);
        source.PendingCopilotLaunches = () => launches;
        await source.RefreshAsync();
        Assert.NotNull(source.Held);
        Assert.Contains("pid 101", source.Held.Reason);
        if (missing is "unknown root start" or "reused parent") { Assert.Contains("pid 100", source.Held.Reason); }
        if (missing == "two children") { Assert.Contains("pid 102", source.Held.Reason); }
        Assert.Empty(source.Snapshot());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task A_lock_accounted_unreadable_sibling_does_not_prove_a_single_startup_child(string? commandLine)
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        const string siblingId = "22222222-2222-4222-8222-222222222222";
        Fixture.Append(f.CopilotSession(siblingId, 102, lockWrite: at.AddSeconds(1)), Copilot.User("hi", 1));
        var listing = new Listing { Processes = [
            new("copilot", 100, at, Shim),
            new("copilot", 101, at.AddMilliseconds(10), Cli, 100),
            new("copilot", 102, at.AddMilliseconds(20), commandLine, 100),
        ] };
        await using var source = new SessionSource(f.Options(), listing, f.Time);
        source.PendingCopilotLaunches = () => [new(Id, 100, at, at.AddMinutes(10))];
        await source.RefreshAsync();
        Assert.Equal(siblingId, Assert.Single(source.Snapshot()).Id);
        Assert.Equal(102, source.ProcessOf(siblingId)?.Id);
        Assert.Equal("an unrecognised copilot process (pid 101)", source.Held?.Reason);
    }

    // A registered session does not excuse another process its startup record names. #7432: unless that process is the session's own CLI
    // relaunched (its one Copilot child names the same --session-id): that wrapper is the session's, and nothing is held for it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_registration_does_not_excuse_another_process_in_the_startup_record(bool relaunched)
    {
        using var f = new Fixture();
        var at = f.Time.GetUtcNow();
        Fixture.Append(f.CopilotSession(Id, 101, lockWrite: at.AddSeconds(1)), Copilot.User("hi", 1));
        var parent = relaunched ? Cli : @"""C:\Users\u\AppData\Local\GitHubCopilotCLI\copilot.exe"" --banner";
        var listing = new Listing { Processes = [new("copilot", 100, at, parent), new("copilot", 101, at, Cli, 100)] };
        await using var source = new SessionSource(f.Options(), listing, f.Time);
        source.PendingCopilotLaunches = () => [new(Id, 100, at, at.AddMinutes(10))];
        await source.RefreshAsync();
        Assert.Equal(relaunched ? null : "an unrecognised copilot process (pid 100)", source.Held?.Reason);
        Assert.Equal(101, source.ProcessOf(Id)?.Id);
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

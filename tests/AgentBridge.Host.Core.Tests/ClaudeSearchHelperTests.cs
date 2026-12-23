using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Protocol;
using Xunit;

// Claude Code 2.1.330 searches by starting its own executable again as ripgrep. Listed by image name,
// each search was one more Claude nothing accounts for: discovery held and node-id sends were refused
// (#3933's hold). This rule exempts only that exact shape under a listed Claude parent.
public class ClaudeSearchHelperTests
{
    const string A = "11111111-1111-4111-8111-111111111111";
    const int Session = 500, Stranger = 600, Search = 900;
    const string Rg = @"rg --no-config --hidden --no-follow --glob !.git --max-columns 500 -l --null needle C:\work\repo";
    const string Claude1 = @"C:\Users\u\.local\bin\claude.exe";
    static readonly DateTimeOffset ParentStart = Fixture.T0.AddSeconds(-1);
    static readonly DateTimeOffset SearchStart = Fixture.T0.AddSeconds(5);

    // A fake process list read through the host's own classifier: a test says what runs, the host's rule decides.
    sealed class Listing(AgentKind listed) : IProcessInspector
    {
        public Dictionary<int, SystemProcessInspector.ListedProcess> Running { get; } = [];
        public void Run(int pid, string? commandLine, DateTimeOffset? started, int? parent = null, string? image = null) =>
            Running[pid] = new(image ?? listed.ToString().ToLowerInvariant(), pid, started, commandLine, parent);
        public IReadOnlyList<AgentProcess> GetAgentProcesses(AgentKind agent) => Observe(agent).Processes;
        public AgentProcessObservation Observe(AgentKind agent) => agent != listed ? new([], true)
            : SystemProcessInspector.Classify(agent, agent.ToString().ToLowerInvariant(), Running.Values, listed: true, windows: true, _ => false).Observation;
    }

    // One listed Claude session, and the source reading it.
    static (Listing Processes, SessionSource Source) WithSession(Fixture f)
    {
        Fixture.Append(f.ClaudeTranscript(A), Claude.User("hi", 1));
        f.ClaudeSessionFile(Session, A);
        var processes = new Listing(AgentKind.Claude);
        processes.Run(Session, Claude1, ParentStart);
        return (processes, new SessionSource(f.Options(), processes, f.Time));
    }

    static string Unrecognised(params int[] pids) => string.Join(", ", pids.Select(p => $"an unrecognised claude process (pid {p})"));

    [Theory]
    [InlineData(5)]
    [InlineData(-1)] // started the very moment its parent did: no later is enough
    public async Task A_search_a_listed_claude_runs_holds_nothing(int startedAfter)
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Search, Rg, Fixture.T0.AddSeconds(startedAfter), Session);

        await source.RefreshAsync();

        Assert.Null(source.Held);
        Assert.Equal(A, Assert.Single(source.Snapshot()).Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("rg")]
    [InlineData("rg --hidden --no-config needle")]
    [InlineData("rg --pre x --no-config needle")]
    [InlineData("rg --no-config=true needle")]
    [InlineData("rg --NO-CONFIG needle")]
    [InlineData("RG --no-config needle")]
    [InlineData("rg.exe --no-config needle")]
    [InlineData(@"C:\tools\rg --no-config needle")]
    [InlineData("claude --no-config needle")]
    [InlineData("claude rg --no-config needle")]
    public async Task A_command_line_short_of_the_search_shape_holds_under_a_claude_that_is_no_session(string? commandLine)
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Stranger, Claude1, ParentStart);
        processes.Run(Search, commandLine, SearchStart, Stranger);

        await source.RefreshAsync();

        Assert.Equal(Unrecognised(Stranger, Search), source.Held?.Reason);
    }

    // #9142: Claude Code 2.x also runs `rg --ant-search-server` as its own image under the session's process, each child held for the
    // grace. The Chief's ruling: a direct child of a listed Claude session's own process is that session's helper, whatever it runs.
    [Theory]
    [InlineData("rg --ant-search-server")]
    [InlineData("rg --hidden --no-config needle")]
    [InlineData(Claude1 + " --resume 22222222-2222-4222-8222-222222222222")]
    public async Task A_direct_child_of_a_session_process_holds_nothing(string commandLine)
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Search, commandLine, SearchStart, Session);

        await source.RefreshAsync();

        Assert.Null(source.Held);
        Assert.Equal(A, Assert.Single(source.Snapshot()).Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task A_child_of_a_session_process_whose_command_line_cannot_be_read_holds(string? commandLine)
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Search, commandLine, SearchStart, Session);

        await source.RefreshAsync();

        Assert.Equal(Unrecognised(Search), source.Held?.Reason);
    }

    [Fact]
    public async Task A_grandchild_of_a_session_process_holds_unless_of_the_search_shape()
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Search, "rg --ant-search-server", SearchStart, Session);
        processes.Run(901, "rg --ant-search-server", SearchStart, Search);
        processes.Run(902, Rg, SearchStart, Search);

        await source.RefreshAsync();

        Assert.Equal(Unrecognised(901), source.Held?.Reason);
    }

    [Theory]
    [InlineData("the parent has exited")]
    [InlineData("the parent id cannot be read")]
    [InlineData("the parent is not a claude process")]
    [InlineData("the parent started later, so it only has the pid")]
    [InlineData("the parent's start cannot be read")]
    [InlineData("its own start cannot be read")]
    [InlineData("the parent's command line cannot be read")]
    public async Task A_search_without_a_proven_claude_parent_holds(string when)
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Search, Rg, SearchStart, Session);
        switch (when)
        {
            case "the parent has exited": processes.Running.Remove(Session); break;
            case "the parent id cannot be read": processes.Run(Search, Rg, SearchStart); break;
            case "the parent is not a claude process":
                processes.Run(700, "node server.js", ParentStart, image: "node");
                processes.Run(Search, Rg, SearchStart, 700);
                break;
            case "the parent started later, so it only has the pid": processes.Run(Search, Rg, ParentStart.AddSeconds(-9), Session); break;
            case "the parent's start cannot be read": processes.Run(Session, Claude1, null); break;
            case "its own start cannot be read": processes.Run(Search, Rg, null, Session); break;
            case "the parent's command line cannot be read": processes.Run(Session, null, ParentStart); break;
            default: throw new ArgumentException(when);
        }

        await source.RefreshAsync();

        Assert.Equal(Unrecognised(Search), source.Held?.Reason);
    }

    [Fact]
    public async Task A_search_whose_parent_is_itself_of_the_search_shape_holds_whether_or_not_that_one_does()
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Search, Rg, SearchStart, Session);
        processes.Run(901, Rg, SearchStart, Search);
        await source.RefreshAsync();
        Assert.Equal(Unrecognised(901), source.Held?.Reason);

        // One hold whose reasons change keeps the time it began (the roster's discoveryHeld since).
        var since = source.HeldSince;
        Assert.NotNull(since);
        f.Time.Advance(TimeSpan.FromMinutes(1));
        processes.Run(Search, Rg, SearchStart, 4444); // orphaned
        await source.RefreshAsync();
        Assert.Equal(Unrecognised(Search, 901), source.Held?.Reason);
        Assert.Equal(since, source.HeldSince);
    }

    [Fact]
    public async Task Another_image_listed_as_claude_holds_whatever_its_command_line_says()
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Search, "rg --no-config C:/npm/node_modules/@anthropic-ai/claude-code/cli.js", SearchStart, Session, image: "node");

        await source.RefreshAsync();

        Assert.Equal(Unrecognised(Search), source.Held?.Reason);
    }

    [Fact]
    public async Task The_same_shape_under_another_agent_holds()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(f.CodexRegistrations);
        var processes = new Listing(AgentKind.Codex);
        processes.Run(Session, "codex.exe app-server", ParentStart);
        processes.Run(Search, Rg, SearchStart, Session);
        await using var source = new SessionSource(f.Options(), processes, f.Time);

        await source.RefreshAsync();

        Assert.Equal($"an unrecognised codex process (pid {Search})", source.Held?.Reason);
    }

    [Fact]
    public async Task A_pid_a_search_leaves_to_another_process_is_judged_afresh()
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Search, Rg, SearchStart, Session);
        await source.RefreshAsync();
        Assert.Null(source.Held);

        processes.Run(Search, Claude1 + " --resume 22222222-2222-4222-8222-222222222222", SearchStart.AddMinutes(1), 4444);
        await source.RefreshAsync();

        Assert.Equal(Unrecognised(Search), source.Held?.Reason);
    }

    [Fact]
    public async Task A_search_that_outlives_its_parent_holds_for_the_usual_grace_from_then()
    {
        using var f = new Fixture();
        var (processes, source) = WithSession(f);
        await using var _ = source;
        processes.Run(Search, Rg, SearchStart, Session);
        await source.RefreshAsync();
        f.Time.Advance(TimeSpan.FromMinutes(5));
        await source.RefreshAsync();
        Assert.Null(source.Held);

        processes.Running.Remove(Session);
        await source.RefreshAsync();
        f.Time.Advance(TimeSpan.FromSeconds(119));
        await source.RefreshAsync();
        Assert.Equal(Unrecognised(Search), source.Held?.Reason);

        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        Assert.Null(source.Held);
    }
}

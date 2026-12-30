using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// #9062 B2d: fleet.assign claims or releases a committed assignment for the caller's own activation, or for a person any session's.
public sealed class FleetAssignTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abassign-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    readonly AgentCredentials store;
    readonly FleetActivations activations;
    readonly FleetAssignments assignments;
    readonly string own;

    public FleetAssignTests()
    {
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
        activations = new FleetActivations(root, TimeProvider.System);
        assignments = new FleetAssignments(root, TimeProvider.System);
        own = activations.Get("sess-1", new SessionProcess(100, Started));
        activations.Get("sess-2", new SessionProcess(200, Started));
        activations.Get("sess-4", new SessionProcess(400, Started));
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    Chan Hello(string scope, string session = "sess-1", int pid = 100)
    {
        var chan = new Chan();
        var token = store.Mint(session, "launch-" + session, pid, Started, scope);
        store.Accept(chan, store.Check(token, new ProcessAncestry([new PeerProcess(pid, Started, "agent.exe")], true)).Accepted!);
        return chan;
    }

    // The process each session runs now, as the host's session source reports it.
    readonly Dictionary<string, SessionProcess> running = new()
    { ["sess-1"] = new(100, Started), ["sess-2"] = new(200, Started), ["sess-4"] = new(400, Started) };

    FleetAssign Op(FleetAssignments? into = null) => new(store, activations, into ?? assignments, audit: new AgentAuditLog(root),
        processOf: id => running.GetValueOrDefault(id));

    static JsonElement Body(object o) => JsonSerializer.SerializeToElement(o, ProtocolJson.Options);

    static readonly object Work = new { project = "agent-bridge", repository = "danswett/agent-bridge", workItems = new[] { 9062 }, prs = new[] { 9663 } };

    [Fact]
    public void A_session_claims_then_releases_the_assignment_of_its_own_activation()
    {
        var chan = Hello(AgentProtocol.ScopeReadReply);

        Op().Handle(chan, Body(new { action = "claim", assignment = Work }));
        var claimed = assignments.Read(own)!;
        Op().Handle(chan, Body(new { action = "release" }));

        Assert.Equal(("agent-bridge", "danswett/agent-bridge", own), (claimed.Assignment!.Project, claimed.Assignment.Repository, claimed.By));
        Assert.Equal([9062], claimed.Assignment.WorkItems);
        Assert.Equal([9663], claimed.Assignment.Prs);
        Assert.Equal((null, own), (assignments.Read(own)!.Assignment, assignments.Read(own)!.By));
    }

    [Fact]
    public void A_person_names_the_session_and_writes_its_activation_as_the_person()
    {
        var other = activations.Get("sess-2", new SessionProcess(200, Started));

        Op().Handle(new Chan(), Body(new { action = "claim", session = "sess-2", assignment = Work }), person: true);

        Assert.Equal(FleetAssignments.Person, assignments.Read(other)!.By);
        var refused = Assert.Throws<InvalidOperationException>(() => Op().Handle(new Chan(), Body(new { action = "release" }), person: true));
        Assert.Contains("a person names the session", refused.Message);
        Assert.Contains("has no activation on this host", Assert.Throws<InvalidOperationException>(
            () => Op().Handle(new Chan(), Body(new { action = "release", session = "sess-9" }), person: true)).Message);
    }

    // Quality P2 (#9672): a restarted Linux host re-estimates a live process's start within SessionProcess.StartSlack, as
    // FleetActivations.Get allows (#8927); the same process keeps its activation, and a start outside the slack is another one.
    [Theory]
    [InlineData(400, true)]
    [InlineData(1500, false)]
    public void A_re_estimated_start_within_the_slack_is_the_same_activation(int offsetMs, bool same)
    {
        var saved = activations.Get("sess-2", new SessionProcess(200, Started));
        running["sess-2"] = new(200, Started.AddMilliseconds(offsetMs));

        var claim = () => Op().Handle(new Chan(), Body(new { action = "claim", session = "sess-2", assignment = Work }), person: true);

        if (same) { claim(); Assert.Equal(FleetAssignments.Person, assignments.Read(saved)!.By); }
        else { Assert.Contains("has no activation on this host", Assert.Throws<InvalidOperationException>(claim).Message); }
    }
    [Fact]
    public void Another_session_a_restarted_process_or_a_bad_request_writes_nothing()
    {
        var reply = Hello(AgentProtocol.ScopeReadReply);
        var cases = new (Chan Chan, object Data, string Says)[]
        {
            (new Chan(), new { action = "release" }, "is for a session's own agent connection or the person"),
            (Hello(AgentProtocol.ScopeRead, "sess-2", 200), new { action = "release" }, "needs at least 'read+reply'"),
            (reply, new { action = "release", session = "sess-2" }, "a session changes only its own assignment"),
            // A process the session's activation was not minted for (a restart): the host never mints one here.
            (Hello(AgentProtocol.ScopeReadReply, "sess-4", 401), new { action = "release" }, "has no activation on this host"),
            (Hello(AgentProtocol.ScopeReadReply, "sess-3", 300), new { action = "release" }, "has no activation on this host"),
            (reply, new { action = "claim" }, "needs action claim with an assignment"),
            (reply, new { action = "release", assignment = Work }, "needs action claim with an assignment"),
            (reply, new { action = "claim", assignment = new { project = "p", repository = "not a repo" } }, "an assignment holds ids only"),
            (reply, new { action = "take", assignment = Work }, "needs action claim with an assignment"),
        };
        foreach (var (chan, data, says) in cases)
        {
            var refused = Assert.Throws<InvalidOperationException>(() => Op().Handle(chan, Body(data)));
            Assert.StartsWith("refused: fleet.assign", refused.Message);
            Assert.Contains(says, refused.Message);
        }
        Assert.Null(assignments.Read(own));
        Directory.CreateDirectory(Path.Combine(root, "bad"));
        File.WriteAllText(Path.Combine(root, "bad", FleetAssignments.FileName), "{");
        var unusable = Assert.Throws<InvalidOperationException>(() => Op(new FleetAssignments(Path.Combine(root, "bad"), TimeProvider.System)).Handle(reply, Body(new { action = "release" })));
        Assert.Equal("refused: fleet.assign: the assignment store is unusable; nothing was written", unusable.Message);
    }

    // #9672 review: a person writes only the saved activation of the process the session runs now. A process with an unknown start
    // (published under a run-only activation) or one not yet saved leaves the saved predecessor alone, refused.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_person_never_writes_the_saved_predecessor_of_a_session_s_current_process(bool startKnown)
    {
        var predecessor = activations.Get("sess-2", new SessionProcess(200, Started));
        running["sess-2"] = new(201, startKnown ? Started.AddMinutes(1) : null);
        if (!startKnown) { activations.Get("sess-2", running["sess-2"]); }

        var refused = Assert.Throws<InvalidOperationException>(
            () => Op().Handle(new Chan(), Body(new { action = "claim", session = "sess-2", assignment = Work }), person: true));
        Assert.Contains("has no activation on this host", refused.Message);
        running.Remove("sess-2");
        Assert.Throws<InvalidOperationException>(() => Op().Handle(new Chan(), Body(new { action = "release", session = "sess-2" }), person: true));
        Assert.Null(assignments.Read(predecessor));
    }

    // #9672 review: a store that loaded but cannot save (locked, disk full) refuses as unusable, never a generic error.
    [Fact]
    public void A_store_write_that_fails_is_the_unusable_refusal()
    {
        var folder = Path.Combine(root, "locked");
        Directory.CreateDirectory(folder);
        var into = new FleetAssignments(folder, TimeProvider.System);
        Directory.CreateDirectory(Path.Combine(folder, FleetAssignments.FileName));

        var refused = Assert.Throws<InvalidOperationException>(
            () => Op(into).Handle(new Chan(), Body(new { action = "claim", session = "sess-2", assignment = Work }), person: true));
        Assert.Equal("refused: fleet.assign: the assignment store is unusable; nothing was written", refused.Message);
        Assert.Null(into.Read(activations.Current("sess-2", running["sess-2"])!));
    }

    // #9672 review: a duplicate member (last-wins) or an unknown assignment member (silently dropped) is refused; nothing changes.
    [Theory]
    [InlineData("""{"action":"claim","action":"release"}""")]
    [InlineData("""{"action":"release","session":"sess-2","session":"sess-1"}""")]
    [InlineData("""{"action":"claim","assignment":{"project":"p","repository":"o/r","workItem":[9062]}}""")]
    [InlineData("""{"action":"claim","assignment":{"project":"p","project":"q","repository":"o/r"}}""")]
    public void An_ambiguous_or_malformed_request_is_refused_and_leaves_the_assignment(string json)
    {
        var chan = Hello(AgentProtocol.ScopeReadReply);
        Op().Handle(chan, Body(new { action = "claim", assignment = Work }));

        var refused = Assert.Throws<InvalidOperationException>(() => Op().Handle(chan, JsonDocument.Parse(json).RootElement));
        Assert.StartsWith("refused: fleet.assign", refused.Message);
        Assert.Equal([9062], assignments.Read(own)!.Assignment!.WorkItems);
    }

    [Fact]
    public async Task The_command_says_hello_with_the_session_token_or_as_the_person_naming_a_session()
    {
        var calls = new List<(string Op, string Data)>();
        Task<JsonElement> Request(string op, object? data)
        {
            calls.Add((op, JsonSerializer.Serialize(data, ProtocolJson.Options)));
            return Task.FromResult(Body(new { }));
        }
        var output = new StringWriter();
        var error = new StringWriter();
        string[] claim = ["fleet", "assign", "claim", "--project", "agent-bridge", "--repo", "danswett/agent-bridge", "--item", "9062", "--pr", "9663"];

        Assert.Equal(5, await FleetAssignCommands.ExecuteAsync(FleetAssignCommands.Parse(claim)!, output, error, null, Request));
        Assert.Contains("no session credential in AGENT_BRIDGE_TOKEN", error.ToString());
        calls.Clear();
        Assert.Equal(0, await FleetAssignCommands.ExecuteAsync(FleetAssignCommands.Parse(claim)!, output, error, "tok", Request));
        Assert.Equal([Ops.Hello, AgentProtocol.Hello, FleetAssign.Op], calls.Select(c => c.Op));
        Assert.Equal("""{"action":"claim","assignment":{"project":"agent-bridge","repository":"danswett/agent-bridge","workItems":[9062],"prs":[9663]}}""", calls[2].Data);
        calls.Clear();
        Assert.Equal(0, await FleetAssignCommands.ExecuteAsync(FleetAssignCommands.Parse(["fleet", "assign", "release", "--session", "sess-2"])!, output, error, "tok", Request));
        Assert.Equal([Ops.Hello, FleetAssign.Op], calls.Select(c => c.Op));
        Assert.Equal("""{"action":"release","session":"sess-2"}""", calls[1].Data);
        Assert.Null(FleetAssignCommands.Parse(["fleet", "assign", "release", "--project", "p"]));
        Assert.Null(FleetAssignCommands.Parse(["fleet", "assign", "claim", "--repo", "danswett/agent-bridge"]));
    }
}

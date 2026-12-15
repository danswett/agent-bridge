using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed partial class FleetFindTests
{
    [WindowsTheory("Fleet reads use Windows credential attribution")]
    [InlineData(Node)]
    [InlineData("1234567890abcdef")]
    [InlineData(Uuid)]
    public async Task Exact_id_lookup_keeps_awaiting_answer_sessions_live_without_weakening_stale_or_ending_fences(string id)
    {
        var row = new FleetSession(Node, "Builder", "awaitingAnswer", Started, SessionId: Uuid);
        var result = await Find(Op(DiscoveryMachine("a", row) with { Verified = true }), new { sessionId = id });
        Assert.Equal("awaitingAnswer", result.GetProperty("session").GetProperty("state").GetString());
        Assert.False(FleetSessionMatch.Matches(row with { State = "ending" }, id));
        Assert.False(FleetSessionMatch.Matches(row with { Evidence = SessionEvidence.Read(Body(new { stale = true })) }, id));
    }

    static FleetMachine DiscoveryMachine(string machine, params FleetSession[] sessions) =>
        new(machine, true, sessions, HasRegistryRecord: true);

    [Fact]
    public async Task Display_role_discovery_without_a_session_id_reads_the_full_scoped_roster()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var row = new FleetSession(Node, "Builder", "errored", Started, DisplayRole: "builder");
        var roster = new DiscoveryRoster(new("account-a", [DiscoveryMachine("a", row)]));
        var op = new FleetList(store, roster, audit: new AgentAuditLog(root));
        var result = await Find(op, new { displayRole = "builder" });

        Assert.Equal("candidates", result.GetProperty("result").GetString());
        Assert.Equal(Node, Assert.Single(result.GetProperty("candidates").EnumerateArray()).GetProperty("node").GetString());
        Assert.Equal(1, roster.Reads);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Display_role_discovery_returns_ordered_candidates_despite_an_incomplete_neighbor(bool content)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var first = new FleetSession(Node, "First", "idle", Started, DisplayRole: "builder");
        var second = first with { Node = "agent_bridge_fedcba0987654321", Name = "Second", State = "working" };
        var machine = DiscoveryMachine("a", second, first,
            first with { Node = "other", DisplayRole = "reviewer" },
            first with { Node = "unknown", DisplayRole = null, SessionRole = "one-shot" });
        var incomplete = DiscoveryMachine("b") with { Truncated = true };
        var offline = DiscoveryMachine("c", first with { Node = "offline" }) with { Online = false };
        var result = await Find(Op(offline, incomplete, machine),
            new { displayRole = "builder", include = content ? "content" : null });

        Assert.Equal("candidates", result.GetProperty("result").GetString());
        Assert.Equal("account-a", result.GetProperty("fleetScope").GetString());
        Assert.False(result.TryGetProperty("session", out _));
        var candidates = result.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal(new[] { Node, second.Node }, candidates.Select(c => c.GetProperty("node").GetString()));
        Assert.All(candidates, c =>
        {
            Assert.Equal("builder", c.GetProperty("displayRole").GetString());
            Assert.Equal(content, c.TryGetProperty("name", out _));
            Assert.Equal(content ? 4 : 3, c.EnumerateObject().Count());
        });
        if (content) { Assert.Equal("First", candidates[0].GetProperty("name").GetString()); }
        var machines = result.GetProperty("machines").EnumerateArray().ToArray();
        Assert.Equal(new[] { "a", "b", "c" }, machines.Select(m => m.GetProperty("machine").GetString()));
        Assert.Equal(new[] { true, false, false }, machines.Select(m => m.GetProperty("complete").GetBoolean()));
        Assert.Single(audited);
    }

    [Theory]
    [InlineData("idle", 1)]
    [InlineData("working", 1)]
    [InlineData("waiting", 0)]
    [InlineData("ending", 1)]
    [InlineData("awaitingAnswer", 1)]
    [InlineData("errored", 1)]
    public async Task Display_role_discovery_applies_the_exact_optional_state(string state, int expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var row = new FleetSession(Node, "Builder", "idle", Started, DisplayRole: "builder");
        var result = await Find(Op(DiscoveryMachine("a", row,
            row with { Node = "working", State = "working" }, row with { Node = "ending", State = "ending" },
            row with { Node = "question", State = "awaitingAnswer" }, row with { Node = "error", State = "errored" })),
            new { displayRole = "builder", state });
        var candidates = result.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal(expected, candidates.Length);
        Assert.All(candidates, c => Assert.Equal(state, c.GetProperty("state").GetString()));
        Assert.False(result.TryGetProperty("session", out _));
    }

    // Decision 4 (#6397): the awaitingAnswer filter is an alias for waiting on a form; a plain waiting row is not one.
    [WindowsTheory("Fleet reads use Windows credential attribution")]
    [InlineData("awaitingAnswer", new[] { "form" })]
    [InlineData("waiting", new[] { "form", "plain" })]
    public async Task Display_role_discovery_maps_the_awaiting_answer_filter_to_a_form_wait(string state, string[] expected)
    {
        var form = new FleetSession("form", "Builder", "waiting", Started, DisplayRole: "builder") { Wait = new(RosterWait.Form, Started) };
        var result = await Find(Op(DiscoveryMachine("a", form, form with { Node = "plain", Wait = null })), new { displayRole = "builder", state });
        var candidates = result.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal(expected, candidates.Select(c => c.GetProperty("node").GetString()));
        Assert.All(candidates, c => Assert.Equal("waiting", c.GetProperty("state").GetString()));
        Assert.Equal("form", candidates[0].GetProperty("wait").GetProperty("kind").GetString());
    }

    // Roster cut 14 (#5728): an approval wait is a waiting candidate with its wait, and never the awaitingAnswer alias.
    [WindowsTheory("Fleet reads use Windows credential attribution")]
    [InlineData("awaitingAnswer", new[] { "form" })]
    [InlineData("waiting", new[] { "approval", "form" })]
    public async Task Display_role_discovery_keeps_an_approval_wait_out_of_the_awaiting_answer_filter(string state, string[] expected)
    {
        var form = new FleetSession("form", "Builder", "waiting", Started, DisplayRole: "builder") { Wait = new(RosterWait.Form, Started) };
        var approval = form with { Node = "approval", Wait = new(RosterWait.Approval, Started.AddSeconds(1)) };
        var result = await Find(Op(DiscoveryMachine("a", form, approval)), new { displayRole = "builder", state });
        var candidates = result.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal(expected, candidates.Select(c => c.GetProperty("node").GetString()));
        Assert.All(candidates, c => Assert.Equal(c.GetProperty("node").GetString(), c.GetProperty("wait").GetProperty("kind").GetString()));
    }

    [WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task Display_role_discovery_without_a_state_filter_keeps_awaiting_answer_candidates()
    {
        var row = new FleetSession(Node, "Builder", "awaitingAnswer", Started, DisplayRole: "builder");
        var result = await Find(Op(DiscoveryMachine("a", row)), new { displayRole = "builder" });
        Assert.Equal("awaitingAnswer", Assert.Single(result.GetProperty("candidates").EnumerateArray()).GetProperty("state").GetString());
        Assert.False(result.TryGetProperty("session", out _));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Display_role_discovery_returns_empty_not_a_holder_for_missing_or_stale_roles(bool emptyRoster)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var row = new FleetSession(Node, "Builder", "idle", Started, DisplayRole: "builder");
        var stale = row with { Evidence = SessionEvidence.Read(Body(new { stale = true })) };
        var op = emptyRoster ? Op() : Op(DiscoveryMachine("a", stale, row with { State = "ended" }, row with { DisplayRole = null }),
            DiscoveryMachine("b", row) with { Online = false });
        foreach (var role in new[] { "builder", "lead", "reviewer", "helper" })
        {
            var result = await Find(op, new { displayRole = role });
            Assert.Equal("candidates", result.GetProperty("result").GetString());
            Assert.Empty(result.GetProperty("candidates").EnumerateArray());
            Assert.False(result.TryGetProperty("session", out _));
        }
    }

    [Theory]
    [InlineData("{\"displayRole\":\"BUILDER\"}")]
    [InlineData("{\"displayRole\":\" builder\"}")]
    [InlineData("{\"displayRole\":\"quality\"}")]
    [InlineData("{\"displayRole\":null}")]
    [InlineData("{\"displayRole\":42}")]
    [InlineData("{\"displayRole\":\"builder\",\"state\":\"Idle\"}")]
    [InlineData("{\"displayRole\":\"builder\",\"state\":\"AwaitingAnswer\"}")]
    [InlineData("{\"displayRole\":\"builder\",\"state\":\"Parked\"}")]
    [InlineData("{\"displayRole\":\"builder\",\"state\":\"errored \"}")]
    [InlineData("{\"displayRole\":\"builder\",\"state\":\"ended\"}")]
    [InlineData("{\"displayRole\":\"builder\",\"state\":null}")]
    [InlineData("{\"displayRole\":\"builder\",\"sessionId\":\"agent_bridge_1234567890abcdef\"}")]
    [InlineData("{\"displayRole\":\"builder\",\"name\":\"Builder\"}")]
    [InlineData("{\"displayRole\":\"builder\",\"machineName\":\"a\"}")]
    [InlineData("{\"displayRole\":\"builder\",\"machine\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}")]
    public async Task Display_role_discovery_rejects_noncanonical_or_routing_selectors_before_reading(string json)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var roster = new DiscoveryRoster(new("account-a", []));
        var op = new FleetList(store, roster, audit: new AgentAuditLog(root)) { AuditFleetList = audited.Add };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            op.FindAsync(Hello(AgentProtocol.ScopeRead), JsonSerializer.Deserialize<JsonElement>(json)));
        Assert.StartsWith("refused:", error.Message);
        Assert.Equal(0, roster.Reads);
        Assert.Empty(audited);
    }

    sealed class DiscoveryRoster(FleetRosterSnapshot snapshot) : IScopedFleetRoster
    {
        public int Reads;
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) { Reads++; return Task.FromResult(snapshot); }
        public Task<FleetRosterSnapshot> ReadForIdAsync(string id, string? machine, CancellationToken ct) => throw new InvalidOperationException("unexpected exact-ID read during discovery");
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Display_role_discovery_preserves_scope_and_completion_fences(bool missingScope)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var roster = new DiscoveryRoster(new(missingScope ? "" : "account-a", [])
        {
            Completion = _ => throw new InvalidOperationException("refused: changed during discovery"),
        });
        var op = new FleetList(store, roster, audit: new AgentAuditLog(root));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Find(op, new { displayRole = "builder", account = "account-b" }));
        Assert.Contains(missingScope ? "authenticated account scope" : "changed during discovery", error.Message);
        Assert.Equal(1, roster.Reads);
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string why)
        {
            if (!OperatingSystem.IsWindows()) { Skip = why; }
        }
    }
}

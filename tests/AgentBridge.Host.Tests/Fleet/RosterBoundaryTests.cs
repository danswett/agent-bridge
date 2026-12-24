using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #6407 R-F09 slice 2: each roster entry point answers from exactly one read of the one roster it is given. The fake serves a
// different view per read method, so a mixed or second read shows up in the answer; every other source throws.
public sealed class RosterBoundaryTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abbound-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    const string Node = "agent_bridge_1234567890abcdef";
    static readonly string[] Views = ["scoped", "display", "forid"];
    readonly AgentCredentials store;
    readonly ViewRoster views = new();

    public RosterBoundaryTests()
    {
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    sealed class ViewRoster : IScopedFleetRoster
    {
        public List<string> Reads { get; } = [];
        static FleetRosterSnapshot View(string view) => new("account-a",
            [new FleetMachine("m-" + view, true, [new FleetSession(Node, "SG Engineering Lead", "working", Started, "s-" + view, DisplayRole: "builder")], Name: "host-" + view, HasRegistryRecord: true)]);
        FleetRosterSnapshot Read(string view) { Reads.Add(view); return View(view); }
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => throw new InvalidOperationException("forbidden: unscoped read");
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => Task.FromResult(Read("scoped"));
        public Task<FleetRosterSnapshot> ReadDisplayAsync(CancellationToken ct) => Task.FromResult(Read("display"));
        public Task<FleetRosterSnapshot> ReadForIdAsync(string id, string? machine, CancellationToken ct) => Task.FromResult(Read("forid"));
        public IReadOnlyList<FleetMachine> Restored(string account) => throw new InvalidOperationException("forbidden: restored rows");
    }

    sealed class Forbidden : IScopedFleetRoster
    {
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => throw new InvalidOperationException("forbidden: second roster");
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => throw new InvalidOperationException("forbidden: second roster");
        public Task<FleetRosterSnapshot> ReadDisplayAsync(CancellationToken ct) => throw new InvalidOperationException("forbidden: second roster");
        public Task<FleetRosterSnapshot> ReadForIdAsync(string id, string? machine, CancellationToken ct) => throw new InvalidOperationException("forbidden: second roster");
        public bool HasRetainedDisplay => throw new InvalidOperationException("forbidden: second roster");
        public IReadOnlyList<FleetMachine> Restored(string account) => throw new InvalidOperationException("forbidden: second roster");
    }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    Chan Hello()
    {
        var chan = new Chan();
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        store.Accept(chan, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        return chan;
    }

    // The routing roster is the view fake; the other roster slot holds one that throws on any use.
    FleetList Op() => new(store, new Forbidden(), new FakeTimeProvider(Started.AddSeconds(90)), new AgentAuditLog(root), views)
    { LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { } };

    static void FromOnly(string view, string answer, string prefix = "m-")
    {
        Assert.Contains(prefix + view, answer);
        foreach (var other in Views.Where(v => v != view)) { Assert.DoesNotContain(prefix + other, answer); }
    }

    [WindowsTheory("Fleet reads use Windows credential attribution")]
    [InlineData("{}")]
    [InlineData("""{"page":{}}""")]
    [InlineData("""{"include":"content"}""")]
    public async Task Fleet_list_answers_from_one_display_read(string body)
    {
        var answer = JsonSerializer.Serialize(await Op().HandleAsync(Hello(), JsonDocument.Parse(body).RootElement), Web);
        FromOnly("display", answer);
        Assert.Equal(["display"], views.Reads);
    }

    [AgentBridge.Transport.Tests.WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task Fleet_find_by_id_answers_from_one_id_read()
    {
        var answer = JsonSerializer.Serialize(await Op().FindAsync(Hello(), JsonSerializer.SerializeToElement(new { sessionId = Node })), Web);
        FromOnly("forid", answer);
        Assert.Equal(["forid"], views.Reads);
    }

    [AgentBridge.Transport.Tests.WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task Fleet_find_by_display_role_answers_from_one_scoped_read()
    {
        var answer = JsonSerializer.Serialize(await Op().FindAsync(Hello(), JsonSerializer.SerializeToElement(new { displayRole = "builder" })), Web);
        FromOnly("scoped", answer);
        Assert.Equal(["scoped"], views.Reads);
    }

    [Fact]
    public async Task The_roster_snapshot_publishes_one_scoped_read()
    {
        await using (var job = new RosterSnapshotJob(root, views, () => true, _ => { }, new FakeTimeProvider(Started), boardOff: () => false))
        { await job.CycleAsync(); }
        FromOnly("scoped", File.ReadAllText(Path.Combine(root, "roster-snapshot.json")), "host-");
        Assert.Equal(["scoped"], views.Reads);
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string why)
        {
            if (!OperatingSystem.IsWindows()) { Skip = why; }
        }
    }
}

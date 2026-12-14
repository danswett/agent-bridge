using System.Collections.Concurrent;
using AgentBridge.Host.Core;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// S13 (#5675, as Engineering ruled): only a session this host saw with its exact process, removed by a stable pass, reads as ended,
// and only while no incarnation of it is live; offline, unknown, held discovery or a restart before a stable pass never do.
public sealed class RelayMessageTargetResolverTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-ended-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-12-14T22:00:00Z"));
    readonly Source source = new();
    static readonly SessionProcess Incarnation = new(42, DateTimeOffset.Parse("2026-12-14T21:00:00Z"));

    public RelayMessageTargetResolverTests() => Directory.CreateDirectory(folder);
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }

    RelayMessageTargetResolver Resolver() => RelayMessageTargetResolver.Observe(new(folder, _ => { }, clock), source);

    [Fact]
    public void A_known_session_removed_by_a_stable_pass_is_ended_until_an_incarnation_is_live()
    {
        var resolver = Resolver();
        source.Up("s", Incarnation);
        source.Down("s");
        Assert.True(resolver.Ended(source, "s"));
        source.Up("s", Incarnation with { Id = 43 });
        Assert.False(resolver.Ended(source, "s"));
        source.Down("s");
        // A restarted host reads the record only after a stable pass of its own.
        source.Generation = null;
        var restarted = Resolver();
        Assert.False(restarted.Ended(source, "s"));
        source.Generation = 7;
        Assert.True(restarted.Ended(source, "s"));
        clock.Advance(RelayMessageTargetResolver.Retention);
        Assert.False(restarted.Ended(source, "s"));
    }

    // A session discovered before the resolver started watching is still known by its exact process.
    [Fact]
    public void A_session_discovered_before_the_resolver_is_known()
    {
        source.Up("s", Incarnation);
        var resolver = Resolver();
        source.Down("s");
        Assert.True(resolver.Ended(source, "s"));
    }

    // A discovery pass that moves while the evidence is read (one that may be holding a resumed incarnation) is not evidence.
    [Fact]
    public void A_pass_that_moves_while_it_is_read_is_not_ended()
    {
        var resolver = Resolver();
        source.Up("s", Incarnation);
        source.Down("s");
        source.Reading = () => source.Generation = 8;
        Assert.False(resolver.Ended(source, "s"));
        source.Reading = null;
        Assert.True(resolver.Ended(source, "s"));
    }

    // A removal published while the pass is still running is kept, and recorded once a stable pass follows, unless the session is back.
    [Theory, InlineData(false), InlineData(true)]
    public void A_removal_seen_mid_pass_is_recorded_after_a_stable_pass(bool back)
    {
        var resolver = Resolver();
        source.Up("s", Incarnation);
        source.Generation = null;
        source.Down("s");
        Assert.False(resolver.Recorded("s"));
        if (back) { source.Up("s", Incarnation with { Id = 43 }); }
        source.Generation = 7;
        // No later change is guaranteed: reading the evidence settles it against a stable pass.
        Assert.Equal(!back, resolver.Ended(source, "s"));
        Assert.Equal(!back, resolver.Recorded("s"));
    }

    [Theory]
    [InlineData("held")]
    [InlineData("no-stable-pass")]
    [InlineData("never-seen")]
    [InlineData("no-start-time")]
    public void Nothing_else_reads_as_ended(string why)
    {
        var resolver = Resolver();
        if (why != "never-seen") { source.Up("s", why == "no-start-time" ? Incarnation with { StartedAt = null } : Incarnation); }
        if (why == "held") { source.Held = new DiscoveryHeld("test", []); }
        if (why == "no-stable-pass") { source.Generation = null; }
        source.Down("s");
        // Held or unfinished discovery is read as it is: no evidence until a stable pass confirms the session gone.
        if (why is "never-seen" or "no-start-time") { source.Held = null; source.Generation = 7; }
        Assert.False(resolver.Ended(source, "s"));
        Assert.False(resolver.Recorded("s"));
    }

    sealed class Source : ISessionSource
    {
        public ConcurrentDictionary<string, Session> Sessions { get; } = new();
        public ConcurrentDictionary<string, SessionProcess> Processes { get; } = new();
        public DiscoveryHeld? Held { get; set; }
        public long? Generation { get; set; } = 7;
        public long? StopSafetyGeneration => Generation;
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed;
        public void Up(string id, SessionProcess process)
        {
            Sessions[id] = new Session { Id = id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new() };
            Processes[id] = process;
            Changed?.Invoke(this, new(SessionChangeKind.Upserted, id, Sessions[id], 0));
        }
        public void Down(string id)
        {
            Sessions.TryRemove(id, out _);
            Processes.TryRemove(id, out _);
            Changed?.Invoke(this, new(SessionChangeKind.Removed, id, null, 0));
        }
        public IReadOnlyList<Session> Snapshot() => Sessions.Values.ToArray();
        public SessionList List(string? cursor = null) => new(Snapshot(), 0);
        public Session? Get(string id) => Sessions.GetValueOrDefault(id);
        public Action? Reading;
        public SessionProcess? ProcessOf(string id) { Reading?.Invoke(); return Processes.GetValueOrDefault(id); }
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

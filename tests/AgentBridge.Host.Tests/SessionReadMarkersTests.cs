using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionReadMarkersTests : IDisposable
{
    readonly Fixture fixture = new();
    readonly Source source = new();
    string PathToMarkers => Path.Combine(fixture.Root, "read-markers.json");
    SessionReadMarkers Store() => new(PathToMarkers, source, () => "1", _ => { });
    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, ProtocolJson.Options);
    public void Dispose() => fixture.Dispose();

    [Fact]
    public void Markers_survive_restart_advance_only_and_are_pruned_with_the_session()
    {
        using (var markers = Store())
        {
            Assert.Equal(2, markers.Mark("s", 2, () => true));
            Assert.Equal(2, markers.Mark("s", 1, () => true));
            Assert.Equal(2, markers.Mark("s", 2, () => true));
            Assert.Throws<ArgumentException>(() => markers.Mark("s", 4, () => true));
            Assert.Throws<ArgumentException>(() => markers.Mark("missing", 1, () => true));
            Assert.Throws<ArgumentException>(() => markers.Mark("s", -1, () => true));
            Assert.Throws<InvalidOperationException>(() => markers.Mark("s", 3, () => false));
        }
        using (var restarted = Store())
        {
            Assert.Equal(2, restarted.Get("s"));
            source.Remove();
            Assert.Null(restarted.Get("s"));
        }
        source.Current = Source.Session();
        using var last = Store();
        Assert.Null(last.Get("s"));
    }

    [Fact]
    public void Failed_persistence_does_not_acknowledge_or_publish_a_marker()
    {
        using var markers = Store();
        Directory.CreateDirectory(PathToMarkers);
        var failure = Record.Exception(() => markers.Mark("s", 2, () => true));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Null(markers.Get("s"));
    }

    [Fact]
    public void Lost_admission_before_commit_never_advances_memory_or_disk()
    {
        using var markers = Store();
        var checks = 0;
        Assert.Throws<InvalidOperationException>(() => markers.Mark("s", 2, () => ++checks == 1));
        Assert.Null(markers.Get("s"));
        Assert.False(File.Exists(PathToMarkers));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Corrupt_or_other_account_state_never_suppresses(bool corrupt)
    {
        File.WriteAllText(PathToMarkers, corrupt ? "{" : JsonSerializer.Serialize(new { Version = 1, Account = "2", Markers = new { s = 2 } }));
        var logs = new List<string>();
        using var markers = new SessionReadMarkers(PathToMarkers, source, () => "1", logs.Add);
        Assert.Null(markers.Get("s"));
        Assert.Equal(corrupt, logs.Count > 0);
    }

    [Fact]
    public void Changing_accounts_never_reuses_a_marker_from_the_previous_account()
    {
        var account = "1";
        using var markers = new SessionReadMarkers(PathToMarkers, source, () => account, _ => { });
        markers.Mark("s", 2, () => true);
        account = "2";
        Assert.Null(markers.Get("s"));
        markers.Mark("s", 1, () => true);
        account = "1";
        Assert.Null(markers.Get("s"));
    }

    [Fact]
    public void A_full_marker_store_refuses_another_session_without_eviction()
    {
        source.AllSessions = true;
        var saved = Enumerable.Range(0, SessionReadMarkers.MaxMarkers).ToDictionary(i => $"s{i}", _ => 1);
        File.WriteAllText(PathToMarkers, JsonSerializer.Serialize(new { Version = 1, Account = "1", Markers = saved }));
        using var markers = Store();
        Assert.Throws<InvalidOperationException>(() => markers.Mark("s", 2, () => true));
        Assert.Equal(1, markers.Get("s0"));
        Assert.Null(markers.Get("s"));
    }

    [Theory]
    [InlineData(TrustedPeerStore.Person, true, true, false, true)]
    [InlineData(TrustedPeerStore.Service, true, true, false, false)]
    [InlineData(TrustedPeerStore.Host, true, true, false, false)]
    [InlineData(TrustedPeerStore.Person, false, true, false, false)]
    [InlineData(TrustedPeerStore.Person, true, false, false, false)]
    [InlineData(TrustedPeerStore.Person, true, true, true, false)]
    public async Task Only_a_current_same_account_paired_person_can_write(
        string role, bool enabled, bool pinned, bool otherAccount, bool allowed)
    {
        await using var relay = await TestRelay.StartAsync();
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "fixture"), "Host", "host");
        await using var peer = await relay.ConnectAsync(relay.TokenFor(1, "fixture"), "Peer", "app");
        using var markers = Store();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
        var pins = new TrustedPeerStore(fixture.Root, host.Key.Public, () => otherAccount ? "2" : "1", clock);
        pins.Reset();
        if (pinned) { pins.Put(peer.Key.Public, role, clock.GetUtcNow().AddHours(1)); }
        using var authorization = new RemoteAuthorization(enabled, pins, clock);
        var service = new SessionService(source, new("host", "Fixture", "windows", "0")) { ReadMarkers = markers };
        host.Hub.Handler = authorization.Handler(service);
        host.Hub.JsonOptions = ProtocolJson.Options;
        var channel = await peer.Hub.OpenAsync(host.Id, TimeSpan.FromSeconds(10));
        var response = await channel.RequestAsync("session.markRead", new { session = "s", turn = 2 });
        Assert.Equal(allowed, response.GetProperty("ok").GetBoolean());
        Assert.Equal(allowed ? 2 : null, markers.Get("s"));
        var hello = await channel.RequestAsync(Ops.Hello);
        if (hello.GetProperty("ok").GetBoolean())
        {
            var capabilities = hello.GetProperty("result").GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()!).ToArray();
            Assert.Equal(allowed, capabilities.Contains("sessions.markRead"));
            if (role == TrustedPeerStore.Service) { Assert.Equal(["sessions.read"], capabilities); }
        }
        if (!allowed) { return; }
        pins.Revoke(peer.Key.Public);
        Assert.False((await channel.RequestAsync("session.markRead", new { session = "s", turn = 3 })).GetProperty("ok").GetBoolean());
        Assert.Equal(2, markers.Get("s"));
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.App)]
    [InlineData(CallerKind.HostCli)]
    [InlineData(CallerKind.Other)]
    public async Task No_pipe_caller_including_an_agent_descendant_can_write(CallerKind kind)
    {
        using var markers = Store();
        var service = new SessionService(source, new("host", "Fixture", "windows", "0")) { ReadMarkers = markers };
        var handler = LocalApi.Handler(service, null!, new CallerOf(kind));
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler(new Channel(), "session.markRead", Json(new { session = "s", turn = 2 })));
        Assert.Null(markers.Get("s"));
    }

    internal sealed class Source : ISessionSource
    {
        public Session? Current = Session();
        public bool AllSessions;
        internal static Session Session() => new() { Id = "s", Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new() { TurnCount = 3, Response = "Done" } };
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed;
        public IReadOnlyList<Session> Snapshot() => Current is { } s ? [s] : [];
        public SessionList List(string? cursor = null) => new(Snapshot(), 0);
        public Session? Get(string id) => AllSessions ? Session() with { Id = id } : Current?.Id == id ? Current : null;
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Remove() { Current = null; Changed?.Invoke(this, new(SessionChangeKind.Removed, "s", null, 0)); }
    }
    sealed class CallerOf(CallerKind kind) : ICallerGuard
    {
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => new(kind, "fixture");
    }
    sealed class Channel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "Fixture";
        public string PeerKind => "app";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}

using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class FleetNamesTests
{
    Task<object?> Title(Channel client, string title) =>
        LocalApi.Handler(service, Control(), callers)(client, "session.title", JsonSerializer.SerializeToElement(new { id = Id, title }));

    [Fact]
    [Trait("Category", "Network")]
    public async Task Display_title_changes_reach_every_client_late_joiners_and_a_restarted_host_without_changing_fleet_names()
    {
        await CallAsync(new { id = Id, name = "Public fleet label" });
        await using var relay = await TestRelay.StartAsync();
        var host = await relay.ConnectAsync(relay.TokenFor(1, "fixture"), "Host", "host");
        host.Hub.JsonOptions = ProtocolJson.Options;
        var pins = new TrustedPeerStore(Path.Combine(fixture.Root, "trust"), host.Key.Public, () => host.Relay.AccountId);
        pins.Reset();
        using var authorization = new RemoteAuthorization(true, pins);
        authorization.Attach(host.Hub);
        host.Hub.Handler = authorization.Handler(service);
        var remotes = new List<SecureChannel>();
        for (var i = 0; i < 2; i++)
        {
            var peer = await relay.ConnectAsync(relay.TokenFor(1, "fixture"), "Phone", "app");
            pins.Put(peer.Key.Public, TrustedPeerStore.Person, DateTimeOffset.UtcNow.AddHours(1));
            var remote = await peer.Hub.OpenAsync(host.Id, TimeSpan.FromSeconds(10));
            remotes.Add(remote);
            Assert.True((await remote.RequestAsync(Ops.SessionsSubscribe, new { })).GetProperty("ok").GetBoolean());
        }
        async Task ReadAll(string? title)
        {
            await channel.ReadSession(title);
            // As ReadSession: an upsert from before the change may come first, so each client is read until the change reaches it.
            foreach (var remote in remotes)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var last = "(no upsert)";
                try
                {
                    ChannelEvent ev;
                    do { ev = await remote.Events.ReadAsync(timeout.Token); }
                    while (ev.Name != Events.SessionUpsert || (last = Received.Read<Session>(ev.Data).DisplayTitle) != title);
                }
                catch (OperationCanceledException) { Assert.Fail($"no upsert titled {title ?? "(none)"} reached a client in 10 s; the last was {last ?? "(none)"}"); }
            }
        }
        var subscription = Assert.IsType<ChannelReply>(await service.HandleAsync(channel, Ops.SessionsSubscribe, JsonSerializer.SerializeToElement(new { })));
        var feed = subscription.Then(channel);
        try
        {
            await ReadAll(null);
            var before = source.Revision;
            foreach (var (title, sender) in new[] { ("Shared title", 0), ("Other device", 1), (" ", 2), ("Persisted", 0) })
            {
                var previous = source.Get(Id)!.UpdatedAt;
                var result = sender == 0 ? JsonSerializer.SerializeToElement(await Title(channel, title), ProtocolJson.Options)
                    : (await remotes[sender - 1].RequestAsync(DisplayTitles.Op, new { id = Id, title })).GetProperty("result");
                var expected = title.Trim().Length == 0 ? null : title;
                Assert.Equal(expected, result.GetProperty("displayTitle").GetString());
                await ReadAll(expected);
                Assert.True(source.Get(Id)!.UpdatedAt > previous);
            }
            Assert.True(source.Revision > before);
            Assert.Equal("Public fleet label", await PublishedNameAsync());
            Assert.Equal("Public fleet label", Saved()[Id]);
            Assert.Equal("Served session", source.Get(Id)!.Title);
            var listed = Assert.IsType<SessionList>(await service.HandleAsync(new Channel(), Ops.SessionsList, JsonSerializer.SerializeToElement(new { })));
            Assert.Equal("Persisted", Assert.Single(listed.Sessions).DisplayTitle);
            await source.DisposeAsync();
            source = new SessionSource(fixture.Options(), fixture.Processes, TimeProvider.System);
            service = MakeService();
            await source.RefreshAsync();
            Assert.Equal("Persisted", source.Get(Id)!.DisplayTitle);
            Assert.True(source.Get(Id)!.UpdatedAt > Fixture.T0);
        }
        finally
        {
            channel.Closing.TrySetResult();
            await feed.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Display_titles_change_even_when_the_host_clock_has_not_advanced()
    {
        await source.DisposeAsync();
        source = new SessionSource(fixture.Options(), fixture.Processes, fixture.Time);
        service = MakeService();
        await source.RefreshAsync();
        await Title(channel, "First");
        await Title(channel, "Second");
        Assert.Equal("Second", source.Get(Id)!.DisplayTitle);
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    public async Task Display_titles_recheck_person_authority_on_every_call(CallerKind kind)
    {
        await Title(channel, "Original");
        callers.Current = kind == CallerKind.Agent ? new FreshAgentCaller() : new FixedCallerGuard(new Caller(kind, "MCP child"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Title(channel, "Replacement"));
        Assert.Equal("Original", source.Get(Id)!.DisplayTitle);
    }

    [Theory]
    [InlineData("bad\nname")]
    [InlineData("bad\u200bname")]
    [InlineData("\nbad")]
    [InlineData("")]
    public async Task Display_title_validation_and_clear_survive_reloading(string title)
    {
        await Title(channel, "Original");
        if (title.Length == 0) { await Title(channel, title); }
        else
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => Title(channel, title));
            Assert.Equal("Use 1 to 120 plain-text characters without controls or invisible characters, or leave the name blank to clear it.", error.Message);
        }
        service = MakeService();
        await source.RefreshAsync();
        Assert.Equal(title.Length == 0 ? null : "Original", source.Get(Id)!.DisplayTitle);
        await Assert.ThrowsAsync<ArgumentException>(() => Title(channel, new string('x', 121)));
    }

    // #6382 Phase 1: with agents.restrictions off a live agent session credential may set a title without the person pin.
    // Restrictions on (HostSettings.RestrictionsOff also reports an unreadable policy as on), no switch wired,
    // a revoked or expired credential, and a script credential are all still refused.
    [Theory]
    [InlineData("off", true)]
    [InlineData("on", false)]
    [InlineData("unwired", false)]
    [InlineData("revoked", false)]
    [InlineData("expired", false)]
    [InlineData("script", false)]
    public async Task Display_titles_from_an_agent_credential_follow_agents_restrictions(string state, bool allowed)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var credentials = new AgentCredentials(Directory.CreateDirectory(Path.Combine(fixture.Root, "credentials")).FullName,
            "machine1", time, rootAlive: (_, _) => true);
        var agent = new Channel();
        if (state == "script") { credentials.Accept(agent, credentials.MintScript("title-script").Credential); }
        else
        {
            var started = time.GetUtcNow();
            var token = credentials.Mint("sess-1", "launch-1", 100, started, AgentProtocol.ScopeReadReply, lifetime: TimeSpan.FromHours(1));
            credentials.Accept(agent, credentials.Check(token, new ProcessAncestry([new PeerProcess(100, started, "agent.exe")], true)).Accepted!);
        }
        if (state == "revoked") { credentials.Revoke("sess-1", "revoked by a person"); }
        if (state == "expired") { time.Advance(TimeSpan.FromHours(2)); }
        service = MakeService(state == "unwired" ? null : () => state != "on");
        callers.Current = new FreshAgentCaller();
        Task<object?> Set() => LocalApi.Handler(service, Control(), callers, credentials: credentials)(agent, DisplayTitles.Op,
            JsonSerializer.SerializeToElement(new { id = Id, title = "Agent title" }));
        if (allowed) { await Set(); }
        else { await Assert.ThrowsAsync<InvalidOperationException>(Set); }
        Assert.Equal(allowed ? "Agent title" : null, source.Get(Id)!.DisplayTitle);
    }

    [Theory]
    [InlineData(CallerKind.App)]
    [InlineData(CallerKind.HostCli)]
    public async Task Display_titles_accept_local_people_and_preserve_unreadable_state(CallerKind kind)
    {
        callers.Current = new FixedCallerGuard(new Caller(kind, "person"));
        await Title(channel, "\u00e9\u4e2d");
        File.WriteAllText(Path.Combine(fixture.Root, "session-titles.json"), "{broken");
        Assert.Throws<JsonException>(() => MakeService());
        Assert.Equal("\u00e9\u4e2d", source.Get(Id)!.DisplayTitle);
    }

    [Theory]
    [InlineData("""{"id":"missing","title":"Title"}""", "This session is no longer listed. Refresh the session list and choose a current session to rename.")]
    [InlineData("""{"title":"Title"}""", "Choose a session and enter a name, then try renaming it again.")]
    [InlineData("""{"id":"$id","title":7}""", "Choose a session and enter a name, then try renaming it again.")]
    public async Task Display_title_requests_refuse_unknown_sessions_and_malformed_inputs(string json, string reason)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => service.HandleAsync(channel, DisplayTitles.Op,
            JsonSerializer.Deserialize<JsonElement>(json.Replace("$id", Id, StringComparison.Ordinal))));
        Assert.Equal(reason, error.Message);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "session-titles.json")));
    }
}

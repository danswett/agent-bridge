using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class FleetListTests
{
    readonly List<TimeSpan> lookupDelays = [];
    readonly List<string> lookupLines = [];
    FleetList Lookup(IScopedFleetRoster source, Action? delayed = null) =>
        new(store, source, audit: new AgentAuditLog(root))
        {
            LookupRetryDelay = (delay, ct) => { ct.ThrowIfCancellationRequested(); lookupDelays.Add(delay); delayed?.Invoke(); return Task.CompletedTask; },
            LogLookup = lookupLines.Add,
        };

    sealed class LookupRoster(Func<Task<FleetRosterSnapshot>> read) : IScopedFleetRoster
    {
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => read();
        public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await read()).Machines;
    }

    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task An_unsupported_registry_refuses_lookup_without_backoff_and_keeps_the_deployment_fix()
    {
        var reader = new RelayFleetRoster();
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { RegistrySnapshot = null, RegistryStreamError = "unsupported" });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Lookup(reader)
            .FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}"}""")));
        Assert.Contains("unsupported: relay does not advertise registryStreamV1", failure.Message);
        Assert.Contains("deploy a compatible relay", failure.Message);
        Assert.Empty(lookupDelays);
    }

    [Theory, InlineData(false, false), InlineData(true, false), InlineData(false, true), InlineData(true, true)]
    public async Task Ended_or_unknown_ids_in_a_fresh_complete_registry_are_notFound_in_send_and_find(bool ended, bool send)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = [new(Device, true, ended ? [new(Node, "private-session-text", "dead", Started)] : [],
            Verified: true, HasRegistryRecord: true)];
        var op = Lookup(roster);
        var caller = Hello(AgentProtocol.ScopeRead);
        using var output = new StringWriter();
        using var error = new StringWriter();
        async Task<JsonElement> Request(string method, object? data) => method == FleetList.FindOp
            ? JsonSerializer.SerializeToElement(await op.FindAsync(caller, JsonSerializer.SerializeToElement(new { sessionId = Node })), Web) : Body("{}");
        var exit = send
            ? await SendCommands.RunAsync(["send", "--session-id", Node, "--text", "private-message"],
                "unused", output, error, "fixture-token", Request)
            : await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", Node, "--json"],
                output, error, "fixture-token", Request);
        Assert.Equal(send ? 1 : 5, exit);
        Assert.Contains("notFound", output + error.ToString());
        Assert.DoesNotContain("lookupUnavailable", output + error.ToString());
        Assert.Empty(lookupDelays);
        Assert.Equal(["fleet.find outcome=notFound"], lookupLines);
        Assert.True(Assert.Single(roster.SeenFresh));
    }

    [Theory, InlineData(0, "notFound"), InlineData(61, "lookupUnavailable")]
    public async Task An_index_miss_keeps_the_registry_evidence_needed_to_distinguish_absence_from_staleness(int seconds, string expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var connection = new LocalFleetRegistryTests.Connection();
        var clock = new FakeTimeProvider(connection.RegistrySnapshot!.Frames[0].GetProperty("record").GetProperty("at").GetDateTimeOffset());
        var reader = new RelayFleetRoster(time: clock);
        reader.AttachRegistry(connection);
        clock.Advance(TimeSpan.FromSeconds(seconds));
        var source = new LookupRoster(async () =>
        {
            var snapshot = await reader.ReadForIdAsync(Node, null, default);
            return snapshot with { Machines = snapshot.Machines.Select(m => m with { MessagingTrust = LiteFleetRoster.Trust }).ToList() };
        });
        var op = Lookup(source);
        var caller = Hello(AgentProtocol.ScopeRead);
        if (seconds == 0)
        {
            var reply = JsonSerializer.SerializeToElement(await op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}"}""")), Web);
            Assert.Equal(expected, reply.GetProperty("result").GetString());
        }
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}"}""")));
            Assert.Equal("refused: " + expected, failure.Message);
        }
        Assert.Equal(["fleet.find outcome=" + (seconds == 0 ? "notFound" : "unavailable")], lookupLines);
    }

    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_fresh_complete_online_registry_with_an_offline_bystander_cannot_prove_an_unknown_id_absent()
    {
        var connection = new LocalFleetRegistryTests.Connection();
        var clock = new FakeTimeProvider(connection.RegistrySnapshot!.Frames[0].GetProperty("record").GetProperty("at").GetDateTimeOffset());
        var reader = new RelayFleetRoster(time: clock);
        reader.AttachRegistry(connection);
        var reads = 0;
        var source = new LookupRoster(async () =>
        {
            reads++;
            var snapshot = await reader.ReadForIdAsync(Node, null, default);
            return snapshot with { Machines = snapshot.Machines.Select(m => m with { MessagingTrust = LiteFleetRoster.Trust }).ToList() };
        });
        var op = Lookup(source);
        var caller = Hello(AgentProtocol.ScopeRead);
        var request = Body($$"""{"sessionId":"{{Node}}"}""");
        var absent = JsonSerializer.SerializeToElement(await op.FindAsync(caller, request), Web);
        Assert.Equal("notFound", absent.GetProperty("result").GetString());
        connection.Presence(new(connection.Snapshot.Presence, [new(OtherDevice, "offline-bystander", "host", Started)]));
        reads = 0;
        lookupLines.Clear();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(caller, request));
        Assert.Equal("refused: lookupUnavailable", failure.Message);
        Assert.Equal(4, reads);
        Assert.Equal(new[] { 1, 2, 4 }.Select(s => TimeSpan.FromSeconds(s)), lookupDelays);
        Assert.Equal(["fleet.find outcome=unavailable"], lookupLines);
    }

    [Theory, InlineData("unverified"), InlineData("no-record"), InlineData("empty"), InlineData("unknown"),
        InlineData("ending"), InlineData("stale-session"), InlineData("stale-ended"), InlineData("stale-dead")]
    public async Task Missing_registry_or_uncertain_session_evidence_is_unavailable_not_authoritative_absence(string missing)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var stale = missing.StartsWith("stale-", StringComparison.Ordinal);
        var session = new FleetSession(Node, "private-session-text", missing == "stale-session" ? "idle" : stale ? missing[6..] : missing, Started);
        if (stale) { session = session with { Evidence = SessionEvidence.Read(Body("""{"stale":true}""")) }; }
        roster.Machines = missing == "empty" ? [] : [new(Device, true,
            missing is "unknown" or "ending" || stale ? [session] : [],
            Verified: missing != "unverified", HasRegistryRecord: missing != "no-record")];
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Lookup(roster)
            .FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}"}""")));
        Assert.Equal("refused: lookupUnavailable", failure.Message);
        Assert.Equal(["fleet.find outcome=unavailable"], lookupLines);
    }

    [Theory]
    [InlineData("refused: local fleet registry update is still being published", 4, "registryIncomplete")]
    [InlineData("refused: off: own-account messaging is off or killed", 1, "unavailable")]
    [InlineData("refused: notSameAccount: changed", 1, "unavailable")]
    public async Task Publication_exhaustion_is_incomplete_but_authority_refusals_never_retry(string refusal, int expectedReads, string outcome)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reads = 0;
        var source = new LookupRoster(() => { reads++; throw new InvalidOperationException(refusal); });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Lookup(source)
            .FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}"}""")));
        Assert.Equal(expectedReads == 4 ? "refused: registryIncomplete" : refusal, failure.Message);
        Assert.Equal(expectedReads, reads);
        Assert.Equal((expectedReads == 4 ? new[] { 1, 2, 4 } : []).Select(s => TimeSpan.FromSeconds(s)), lookupDelays);
        Assert.Equal(["fleet.find outcome=" + outcome], lookupLines);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Revocation_or_cancellation_during_backoff_stops_before_another_read(bool cancel)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var canceled = new CancellationTokenSource();
        var reads = 0;
        var source = new LookupRoster(() => ++reads == 1 ? throw new TimeoutException("blip")
            : Task.FromResult(new FleetRosterSnapshot("account", [new(Device, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true)])));
        var op = Lookup(source, () => { if (cancel) { canceled.Cancel(); } else { store.RevokeSession("sess-1", "test"); } });
        Task<object?> Find() => op.FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}"}"""), canceled.Token);
        if (cancel) { await Assert.ThrowsAnyAsync<OperationCanceledException>(Find); }
        else { Assert.Equal("refused: the credential is no longer live", (await Assert.ThrowsAsync<InvalidOperationException>(Find)).Message); }
        Assert.Equal(1, reads);
        Assert.Single(lookupDelays);
        Assert.Equal(["fleet.find outcome=unavailable"], lookupLines);
    }

    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_truncated_registry_and_a_failed_completion_never_become_notFound()
    {
        roster.Machines = [new(Device, true, [], Truncated: true, Verified: true, HasRegistryRecord: true)];
        var op = Lookup(roster);
        var caller = Hello(AgentProtocol.ScopeRead);
        var body = Body($$"""{"sessionId":"{{Node}}"}""");
        var reply = JsonSerializer.SerializeToElement(await op.FindAsync(caller, body), Web);
        Assert.Equal("incomplete", reply.GetProperty("result").GetString());
        Assert.Equal(["fleet.find outcome=registryIncomplete"], lookupLines);
        roster.Machines = [new(Device, true, [], Verified: true, HasRegistryRecord: true)];
        roster.Completion = _ => throw new InvalidOperationException("refused: notSameAccount: changed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(caller, body));
        Assert.Equal(["fleet.find outcome=registryIncomplete", "fleet.find outcome=unavailable"], lookupLines);
        Assert.Empty(lookupDelays);
    }
}

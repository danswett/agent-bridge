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
    FleetList Lookup(IScopedFleetRoster source, List<TimeSpan> delays, List<string> lines, Action? delayed = null) =>
        new(store, source, audit: new AgentAuditLog(root))
        {
            LookupRetryDelay = (delay, ct) => { ct.ThrowIfCancellationRequested(); delays.Add(delay); delayed?.Invoke(); return Task.CompletedTask; },
            LogLookup = lines.Add,
        };

    sealed class LookupRoster(Func<Task<FleetRosterSnapshot>> read) : IScopedFleetRoster
    {
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => read();
        public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await read()).Machines;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Ended_or_unknown_ids_in_a_fresh_complete_registry_are_notFound_in_send_and_find(bool ended, bool send)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = [new(Device, true, ended ? [new(Node, "private-session-text", "dead", Started)] : [],
            Verified: true, HasRegistryRecord: true)];
        var delays = new List<TimeSpan>();
        var lines = new List<string>();
        var op = Lookup(roster, delays, lines);
        var caller = Hello(AgentProtocol.ScopeRead);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Task<JsonElement> Request(string method, object? data) => method == FleetList.FindOp
            ? Find() : Task.FromResult(Body("{}"));
        async Task<JsonElement> Find() => JsonSerializer.SerializeToElement(await op.FindAsync(caller,
            JsonSerializer.SerializeToElement(new { sessionId = Node })), Web);
        var exit = send
            ? await SendCommands.RunAsync(["send", "--session-id", Node, "--text", "private-message"],
                "unused", output, error, "fixture-token", Request)
            : await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", Node, "--json"],
                output, error, "fixture-token", Request);
        Assert.Equal(send ? 1 : 5, exit);
        Assert.Contains("notFound", output + error.ToString());
        Assert.DoesNotContain("lookupUnavailable", output + error.ToString());
        Assert.Empty(delays);
        Assert.Equal(["fleet.find outcome=notFound"], lines);
        Assert.True(Assert.Single(roster.SeenFresh));
    }

    [Theory]
    [InlineData(0, "notFound")]
    [InlineData(61, "lookupUnavailable")]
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
        var lines = new List<string>();
        var op = Lookup(source, [], lines);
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
        Assert.Equal(["fleet.find outcome=" + (seconds == 0 ? "notFound" : "unavailable")], lines);
    }

    [Theory]
    [InlineData("refused: local fleet registry unavailable: not-ready", true, "found")]
    [InlineData("refused: local fleet registry unavailable: not-ready", false, "lookupUnavailable")]
    [InlineData("timeout", true, "found")]
    [InlineData("io", false, "lookupUnavailable")]
    [InlineData("refused: local fleet registry update is still being published", false, "registryIncomplete")]
    [InlineData("refused: off: own-account messaging is off or killed", false, "off")]
    [InlineData("refused: notSameAccount: changed", false, "notSameAccount")]
    [InlineData("refused: local fleet registry unavailable: unsupported", false, "local fleet registry unavailable: unsupported")]
    public async Task Host_lookup_backoff_recovers_a_blip_or_exhausts_once_without_retrying_authority_refusals(string refusal, bool recover, string expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reads = 0;
        var clock = new FakeTimeProvider(Started);
        var delays = new List<TimeSpan>();
        var lines = new List<string>();
        var transient = expected is "found" or "lookupUnavailable" or "registryIncomplete";
        var source = new LookupRoster(() =>
        {
            Assert.True(RegistryReads.FreshRequested);
            reads++;
            if (!recover || reads <= 3)
            {
                throw refusal switch
                {
                    "timeout" => new TimeoutException("private-detail"),
                    "io" => new IOException("private-detail"),
                    _ => new InvalidOperationException(refusal)
                };
            }
            return Task.FromResult(new FleetRosterSnapshot("account", [new(Device, true,
                [new(Node, "private-session-text", "idle", Started)], Verified: true, HasRegistryRecord: true)]));
        });
        var op = Lookup(source, delays, lines, () => clock.Advance(delays[^1]));
        var caller = Hello(AgentProtocol.ScopeRead);
        if (recover)
        {
            var reply = JsonSerializer.SerializeToElement(await op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}"}""")), Web);
            Assert.Equal(expected, reply.GetProperty("result").GetString());
        }
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}"}""")));
            Assert.StartsWith("refused: " + expected, failure.Message);
        }
        Assert.Equal(transient ? 4 : 1, reads);
        Assert.Equal(transient ? new[] { 1, 2, 4 }.Select(s => TimeSpan.FromSeconds(s)) : [], delays);
        Assert.Equal(Started.AddSeconds(transient ? 7 : 0), clock.GetUtcNow());
        Assert.Equal(["fleet.find outcome=" + (recover ? "found" : expected == "registryIncomplete" ? expected : "unavailable")], lines);
        Assert.False(RegistryReads.FreshRequested);
    }

    [Fact]
    public async Task A_credential_revoked_during_lookup_backoff_is_refused_before_another_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reads = 0;
        var lines = new List<string>();
        var source = new LookupRoster(() => ++reads == 1 ? throw new TimeoutException("blip")
            : Task.FromResult(new FleetRosterSnapshot("account", [new(Device, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true)])));
        var op = Lookup(source, [], lines, () => store.RevokeSession("sess-1", "test"));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}"}""")));
        Assert.Equal("refused: the credential is no longer live", failure.Message);
        Assert.Equal(1, reads);
        Assert.Equal(["fleet.find outcome=unavailable"], lines);
    }

    [Theory]
    [InlineData("unverified")]
    [InlineData("no-record")]
    [InlineData("empty")]
    [InlineData("unknown")]
    [InlineData("ending")]
    [InlineData("stale-session")]
    [InlineData("stale-ended")]
    [InlineData("stale-dead")]
    public async Task Missing_registry_or_uncertain_session_evidence_is_unavailable_not_authoritative_absence(string missing)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var stale = missing.StartsWith("stale-", StringComparison.Ordinal);
        var session = new FleetSession(Node, "private-session-text", missing == "stale-session" ? "idle" : stale ? missing[6..] : missing, Started);
        if (stale) { session = session with { Evidence = SessionEvidence.Read(Body("""{"stale":true}""")) }; }
        roster.Machines = missing == "empty" ? [] : [new(Device, true,
            missing is "unknown" or "ending" || stale ? [session] : [],
            Verified: missing != "unverified", HasRegistryRecord: missing != "no-record")];
        var lines = new List<string>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Lookup(roster, [], lines)
            .FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}"}""")));
        Assert.Equal("refused: lookupUnavailable", failure.Message);
        Assert.Equal(["fleet.find outcome=unavailable"], lines);
    }

    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task Cancellation_during_lookup_backoff_stops_before_another_read()
    {
        using var canceled = new CancellationTokenSource();
        var reads = 0;
        var source = new LookupRoster(() => { reads++; throw new TimeoutException("private-detail"); });
        var delays = new List<TimeSpan>();
        var lines = new List<string>();
        var op = Lookup(source, delays, lines, canceled.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => op.FindAsync(Hello(AgentProtocol.ScopeRead),
            Body($$"""{"sessionId":"{{Node}}"}"""), canceled.Token));
        Assert.Equal(1, reads);
        Assert.Single(delays);
        Assert.Equal(["fleet.find outcome=unavailable"], lines);
    }

    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_truncated_registry_and_a_failed_completion_never_become_notFound()
    {
        roster.Machines = [new(Device, true, [], Truncated: true, Verified: true, HasRegistryRecord: true)];
        var delays = new List<TimeSpan>();
        var lines = new List<string>();
        var op = Lookup(roster, delays, lines);
        var caller = Hello(AgentProtocol.ScopeRead);
        var body = Body($$"""{"sessionId":"{{Node}}"}""");
        var reply = JsonSerializer.SerializeToElement(await op.FindAsync(caller, body), Web);
        Assert.Equal("incomplete", reply.GetProperty("result").GetString());
        Assert.Equal(["fleet.find outcome=registryIncomplete"], lines);
        roster.Machines = [new(Device, true, [], Verified: true, HasRegistryRecord: true)];
        roster.Completion = _ => throw new InvalidOperationException("refused: notSameAccount: changed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(caller, body));
        Assert.Equal(["fleet.find outcome=registryIncomplete", "fleet.find outcome=unavailable"], lines);
        Assert.Empty(delays);
    }
}

using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class FleetListTests
{
    readonly List<TimeSpan> lookupDelays = [];
    readonly List<string> lookupLines = [];
    FleetList Lookup(IScopedFleetRoster source, Action? delayed = null, TimeProvider? time = null) =>
        new(store, source, time, audit: new AgentAuditLog(root))
        {
            LookupRetryDelay = (delay, ct) => { ct.ThrowIfCancellationRequested(); lookupDelays.Add(delay); delayed?.Invoke(); return Task.CompletedTask; },
            LogLookup = lookupLines.Add,
        };

    sealed class LookupRoster(Func<Task<FleetRosterSnapshot>> read) : IScopedFleetRoster
    {
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => read();
        public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await read()).Machines;
        public Func<string, IReadOnlyList<FleetMachine>>? Restore { get; init; }
        public IReadOnlyList<FleetMachine> Restored(string account) => Restore?.Invoke(account) ?? [];
        public Func<FleetRosterSnapshot>? Display { get; init; }
        public bool HasRetainedDisplay => Display is not null;
        public Task<FleetRosterSnapshot> ReadDisplayAsync(CancellationToken ct) => Display is { } d ? Task.FromResult(d()) : read();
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

    [Theory, InlineData(0, "notFound"), InlineData(61, "coverageUnknown")]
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
        Assert.Equal(["fleet.find outcome=" + expected], lookupLines);
    }

    // #6405: absence, unknown coverage, an unreachable row and an outage are different answers for the same exact ID.
    [Theory]
    [InlineData("empty-publisher", "notFound", "coverage")]
    [InlineData("ended-beside-known-only", "notFound", "terminal")]
    [InlineData("known-only", "coverageUnknown", null)]
    [InlineData("stale-row", "targetUnreachable", null)]
    [InlineData("offline-row", "targetUnreachable", null)]
    [InlineData("offline-ended-beside-terminal", "targetUnreachable", null)]
    [InlineData("gap", "lookupUnavailable", null)]
    // Eng ruling Dec 11 20:08 PT: a machine offline for over 24 hours stops blocking coverage and is named as lapsed.
    [InlineData("lapsed-bystander", "notFound", "coverage")]
    [InlineData("recent-bystander", "coverageUnknown", null)]
    [InlineData("lapsed-row", "targetUnreachable", null)]
    [InlineData("lapsed-alone", "coverageUnknown", null)]
    public async Task Each_exact_id_lookup_outcome_names_its_evidence_and_send_keeps_it_without_sending(string evidence, string code, string? basis)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        FleetMachine Host(bool online, params FleetSession[] sessions) => new(Device, online, sessions, Verified: true, HasRegistryRecord: true);
        var knownOnly = new FleetMachine(OtherDevice, false, []);
        FleetMachine Away(double hours, params FleetSession[] sessions) =>
            new(OtherDevice, false, sessions, Verified: true, HasRegistryRecord: true, LastSeen: DateTimeOffset.UtcNow.AddHours(-hours));
        var stale = new FleetSession(Node, "s", "idle", Started) { Evidence = SessionEvidence.Read(Body("""{"stale":true}""")) };
        roster.Machines = evidence switch
        {
            "empty-publisher" => [Host(true)],
            "ended-beside-known-only" => [Host(true, new FleetSession(Node, "s", "ended", Started)), knownOnly],
            "known-only" => [Host(true), knownOnly],
            "stale-row" => [Host(true, stale)],
            "offline-ended-beside-terminal" => [Host(true, new FleetSession(Node, "s", "ended", Started)),
                new FleetMachine(OtherDevice, false, [new FleetSession(Node, "s", "ended", Started)], Verified: true, HasRegistryRecord: true)],
            "lapsed-bystander" => [Host(true), Away(25)],
            "recent-bystander" => [Host(true), Away(23)],
            "lapsed-row" => [Host(true), Away(25, new FleetSession(Node, "s", "idle", Started))],
            "lapsed-alone" => [Away(25)],
            _ => [Host(false, new FleetSession(Node, "s", "idle", Started))],
        };
        IScopedFleetRoster source = evidence == "gap" ? new LookupRoster(() => throw new IOException("private transport gap")) : roster;
        var request = Guid.NewGuid().ToString("D");
        foreach (var send in new[] { false, true })
        {
            var op = Lookup(source);
            var caller = Hello(AgentProtocol.ScopeRead);
            var body = Body($$"""{"sessionId":"{{Node}}"}""");
            if (!send)
            {
                if (basis is null)
                { Assert.Equal("refused: " + code, (await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(caller, body))).Message); }
                else
                {
                    var reply = JsonSerializer.SerializeToElement(await op.FindAsync(caller, body), Web);
                    Assert.Equal(code, reply.GetProperty("result").GetString());
                    Assert.Equal(basis, reply.GetProperty("basis").GetString());
                    if (evidence == "lapsed-bystander")
                    { Assert.Equal([OtherDevice], reply.GetProperty("lapsed").EnumerateArray().Select(m => m.GetString())); }
                    else { Assert.False(reply.TryGetProperty("lapsed", out _)); }
                }
                Assert.Equal(["fleet.find outcome=" + (code == "lookupUnavailable" ? "unavailable" : code)], lookupLines);
                continue;
            }
            var ops = new List<string>();
            using var output = new StringWriter();
            using var error = new StringWriter();
            async Task<JsonElement> Request(string method, object? data)
            {
                ops.Add(method);
                if (method != FleetList.FindOp) { return Body("{}"); }
                try { return JsonSerializer.SerializeToElement(await op.FindAsync(caller, JsonSerializer.SerializeToElement(data, Web)), Web); }
                catch (InvalidOperationException e) { throw new HostErrorException(e.Message); }
            }
            Assert.Equal(1, await SendCommands.RunAsync(["send", "--session-id", Node, "--text", "private-message", "--request-id", request],
                "unused", output, error, "fixture-token", Request));
            var sent = JsonDocument.Parse(output.ToString()).RootElement;
            Assert.Equal("refused", sent.GetProperty("outcome").GetString());
            Assert.Equal(code, sent.GetProperty("code").GetString());
            Assert.Equal(request, sent.GetProperty("request").GetString());
            Assert.DoesNotContain(LiteAgentSend.Op, ops);
            Assert.DoesNotContain("private", output + error.ToString());
        }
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
        var op = Lookup(source, time: clock);
        var caller = Hello(AgentProtocol.ScopeRead);
        var request = Body($$"""{"sessionId":"{{Node}}"}""");
        var absent = JsonSerializer.SerializeToElement(await op.FindAsync(caller, request), Web);
        Assert.Equal("notFound", absent.GetProperty("result").GetString());
        // Seen moments ago on this clock: briefly offline, so it is not lapsed.
        connection.Presence(new(connection.Snapshot.Presence, [new(OtherDevice, "offline-bystander", "host", clock.GetUtcNow())]));
        reads = 0;
        lookupLines.Clear();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(caller, request));
        Assert.Equal("refused: coverageUnknown", failure.Message);
        Assert.Equal(4, reads);
        Assert.Equal(new[] { 1, 2, 4 }.Select(s => TimeSpan.FromSeconds(s)), lookupDelays);
        Assert.Equal(["fleet.find outcome=coverageUnknown"], lookupLines);
    }

    [Theory, InlineData("unverified", "coverageUnknown"), InlineData("no-record", "coverageUnknown"), InlineData("empty", "coverageUnknown"),
        InlineData("unknown", "targetUnreachable"), InlineData("ending", "targetUnreachable"), InlineData("stale-session", "targetUnreachable"),
        InlineData("stale-ended", "targetUnreachable"), InlineData("stale-dead", "targetUnreachable")]
    public async Task Missing_registry_or_uncertain_session_evidence_is_never_authoritative_absence(string missing, string code)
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
        Assert.Equal("refused: " + code, failure.Message);
        Assert.Equal(["fleet.find outcome=" + code], lookupLines);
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

    // A relay blip or a registry stream that is not ready yet can clear within the backoff: each retry reads the current
    // publication, one that answers on the last attempt is used, and only exhaustion becomes lookupUnavailable.
    [Theory]
    [InlineData("refused: local fleet registry unavailable: not-ready", true)]
    [InlineData("refused: local fleet registry unavailable: not-ready", false)]
    [InlineData("timeout", true)]
    [InlineData("io", false)]
    public async Task A_transient_lookup_failure_recovers_on_the_last_retry_or_exhausts_as_lookupUnavailable(string failure, bool recover)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reads = 0;
        var source = new LookupRoster(() =>
        {
            Assert.True(RegistryReads.FreshRequested);
            if (++reads <= 3 || !recover)
            {
                throw failure switch
                {
                    "timeout" => new TimeoutException("private-detail"),
                    "io" => new IOException("private-detail"),
                    _ => new InvalidOperationException(failure),
                };
            }
            return Task.FromResult(new FleetRosterSnapshot("account", [new(Device, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true)]));
        });
        var find = Lookup(source).FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}"}"""));
        if (recover) { Assert.Equal("found", JsonSerializer.SerializeToElement(await find, Web).GetProperty("result").GetString()); }
        else { Assert.Equal("refused: lookupUnavailable", (await Assert.ThrowsAsync<InvalidOperationException>(() => find)).Message); }
        Assert.Equal(4, reads);
        Assert.Equal(new[] { 1, 2, 4 }.Select(s => TimeSpan.FromSeconds(s)), lookupDelays);
        Assert.Equal(["fleet.find outcome=" + (recover ? "found" : "unavailable")], lookupLines);
        Assert.False(RegistryReads.FreshRequested);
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
        Assert.Equal(["fleet.find outcome=" + (cancel ? "cancelled" : "unavailable")], lookupLines);
    }

    // #6877: a client that hangs up mid-backoff (its 15 s reply wait is shorter than the 1+2+4 s backoff plus reads) must not
    // keep the host waiting out the remaining delays or reading the registry for nobody.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_client_that_hangs_up_during_backoff_ends_the_lookup_before_the_next_delay_elapses()
    {
        var clock = new FakeTimeProvider(Started);
        var reads = 0;
        var op = new FleetList(store, new LookupRoster(() => { reads++; throw new IOException("registry down"); }), audit: new AgentAuditLog(root))
        {
            LookupRetryDelay = (delay, ct) => { lookupDelays.Add(delay); return Task.Delay(delay, clock, ct); },
            LogLookup = lookupLines.Add,
        };
        var chan = Hello(AgentProtocol.ScopeRead);
        var find = op.FindAsync(chan, Body($$"""{"sessionId":"{{Node}}"}"""));
        Assert.Equal([TimeSpan.FromSeconds(1)], lookupDelays);
        chan.Gone.SetResult();
        // The fake clock never moves here, so only the hang-up can end the first backoff; the guard is for the red case only.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => find.WaitAsync(TimeSpan.FromSeconds(10)));
        clock.Advance(TimeSpan.FromSeconds(7));
        Assert.Equal(1, reads);
        Assert.Equal([TimeSpan.FromSeconds(1)], lookupDelays);
        Assert.Equal(["fleet.find outcome=cancelled"], lookupLines);
    }

    // #6877 slice 2: an opted-in waitMs waits out an outage within one deadline, woken by a registry notification or a
    // jittered fallback poll on the fake clock; without waitMs the 1/2/4 s backoff is unchanged.
    FleetList Waiting(IScopedFleetRoster source, FakeTimeProvider clock, Func<Task>? changed = null) => new(store, source, clock, new AgentAuditLog(root))
    {
        LookupRetryDelay = (delay, ct) => { lock (lookupDelays) { lookupDelays.Add(delay); } return Task.Delay(delay, clock, ct); },
        LogLookup = lookupLines.Add,
        LookupChanged = changed,
    };

    int Delays() { lock (lookupDelays) { return lookupDelays.Count; } }

    static async Task Until(Func<bool> done) { for (var i = 0; i < 500 && !done(); i++) { await Task.Delay(1); } }

    async Task Step(FakeTimeProvider clock, int seconds, Task find)
    {
        var before = Delays();
        clock.Advance(TimeSpan.FromSeconds(seconds));
        await Until(() => Delays() > before || find.IsCompleted);
    }

    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task An_opted_in_wait_resolves_when_a_registry_notification_ends_a_twenty_second_outage()
    {
        const string Live = "agent_bridge_aaaaaaaaaaaaaaaa";
        var connection = new LocalFleetRegistryTests.Connection();
        var ready = connection.RegistrySnapshot!;
        connection.RegistrySnapshot = null;
        var clock = new FakeTimeProvider(ready.Frames[0].GetProperty("record").GetProperty("at").GetDateTimeOffset());
        var reader = new RelayFleetRoster(time: clock);
        reader.AttachRegistry(connection);
        var reads = 0;
        var find = Waiting(new LookupRoster(async () =>
        {
            Interlocked.Increment(ref reads);
            var snapshot = await reader.ReadForIdAsync(Live, null, default);
            return snapshot with { Machines = snapshot.Machines.Select(m => m with { MessagingTrust = LiteFleetRoster.Trust }).ToList() };
        }), clock, () => reader.Changed).FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Live}}","waitMs":30000}"""));
        await Until(() => Delays() == 1);
        for (var s = 0; s < 4; s++) { await Step(clock, 5, find); }
        Assert.False(find.IsCompleted);
        var polled = Volatile.Read(ref reads);
        connection.RegistrySnapshot = ready;
        connection.Registry();
        var reply = JsonSerializer.SerializeToElement(await find.WaitAsync(TimeSpan.FromSeconds(5)), Web);
        Assert.Equal("found", reply.GetProperty("result").GetString());
        Assert.Equal(polled + 1, reads);
        Assert.Equal(["fleet.find outcome=found"], lookupLines);
    }

    // #6877 client slice: the host's own sessions find opts in, so a 20-second outage is waited out and the session is found,
    // where the 1/2/4 s backoff alone would refuse after 7 s.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task Sessions_find_waits_out_a_twenty_second_outage()
    {
        roster.Machines = [new(Device, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true)];
        var clock = new FakeTimeProvider(Started);
        var source = new LookupRoster(async () => clock.GetUtcNow() < Started.AddSeconds(20)
            ? throw new IOException("relay down") : await roster.ReadScopedAsync(default));
        var op = Waiting(source, clock);
        var caller = Hello(AgentProtocol.ScopeRead);
        async Task<JsonElement> Request(string method, object? data) => method == FleetList.FindOp
            ? JsonSerializer.SerializeToElement(await op.FindAsync(caller, JsonSerializer.SerializeToElement(data, Web)), Web) : Body("{}");
        using var output = new StringWriter();
        using var error = new StringWriter();
        var lookup = SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", Node, "--json"], output, error, "fixture-token", Request);
        await Until(() => Delays() == 1);
        for (var s = 0; s < 6 && !lookup.IsCompleted; s++) { await Step(clock, 5, lookup); }
        await lookup.WaitAsync(TimeSpan.FromSeconds(5));
        // The lookup itself ends found, after waiting past the 7 s the backoff alone allows (the CLI then reads the row as usual).
        Assert.Equal(["fleet.find outcome=found"], lookupLines);
        Assert.True(clock.GetUtcNow() - Started >= TimeSpan.FromSeconds(20));
    }

    // The opted-in fallback poll waits on the lookup's own clock, not real time, so the deadline and the poll agree.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task An_opted_in_wait_polls_on_the_lookup_clock_without_a_delay_override()
    {
        var clock = new FakeTimeProvider(Started);
        var reads = 0;
        var find = new FleetList(store, new LookupRoster(() => { Interlocked.Increment(ref reads); throw new IOException("registry down"); }), clock, new AgentAuditLog(root)) { LogLookup = lookupLines.Add }
            .FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}","waitMs":5000}"""));
        // The fake clock stands still: a real-time poll (up to 3 s) would read again; the lookup's own clock never fires.
        await Task.Delay(TimeSpan.FromSeconds(3.5));
        Assert.Equal(1, Volatile.Read(ref reads));
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal("refused: lookupUnavailable", (await Assert.ThrowsAsync<InvalidOperationException>(() => find.WaitAsync(TimeSpan.FromSeconds(10)))).Message);
    }
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task An_outage_that_outlasts_the_opted_in_wait_is_an_explicit_lookupUnavailable_refusal_never_notFound()
    {
        var clock = new FakeTimeProvider(Started);
        var find = Waiting(new LookupRoster(() => throw new IOException("registry down")), clock)
            .FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}","waitMs":30000}"""));
        await Until(() => Delays() == 1);
        var waited = 0;
        while (!find.IsCompleted && waited < 40) { await Step(clock, 5, find); waited += 5; }
        Assert.Equal(30, waited);
        Assert.Equal("refused: lookupUnavailable", (await Assert.ThrowsAsync<InvalidOperationException>(() => find)).Message);
        Assert.All(lookupDelays, d => Assert.InRange(d, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)));
        Assert.Equal(["fleet.find outcome=unavailable"], lookupLines);
    }

    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task Without_waitMs_an_outage_keeps_the_seven_second_backoff_and_ignores_notifications()
    {
        var clock = new FakeTimeProvider(Started);
        var reads = 0;
        var find = Waiting(new LookupRoster(() => { Interlocked.Increment(ref reads); throw new IOException("registry down"); }), clock, () => Task.CompletedTask)
            .FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}"}"""));
        await Until(() => Delays() == 1);
        await Step(clock, 1, find);
        await Step(clock, 2, find);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.False(find.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("refused: lookupUnavailable", (await Assert.ThrowsAsync<InvalidOperationException>(() => find.WaitAsync(TimeSpan.FromSeconds(5)))).Message);
        Assert.Equal(4, reads);
        Assert.Equal(new[] { 1, 2, 4 }.Select(s => TimeSpan.FromSeconds(s)), lookupDelays);
        Assert.Equal(["fleet.find outcome=unavailable"], lookupLines);
    }

    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_client_that_hangs_up_mid_wait_ends_the_opted_in_wait_at_once()
    {
        var clock = new FakeTimeProvider(Started);
        var reads = 0;
        var changed = new TaskCompletionSource();
        var chan = Hello(AgentProtocol.ScopeRead);
        var find = Waiting(new LookupRoster(() => { Interlocked.Increment(ref reads); throw new IOException("registry down"); }), clock, () => changed.Task)
            .FindAsync(chan, Body($$"""{"sessionId":"{{Node}}","waitMs":30000}"""));
        await Until(() => Delays() == 1);
        chan.Gone.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => find.WaitAsync(TimeSpan.FromSeconds(5)));
        changed.SetResult();
        clock.Advance(TimeSpan.FromSeconds(35));
        Assert.Equal(1, reads);
        Assert.Equal(1, Delays());
        Assert.Equal(["fleet.find outcome=cancelled"], lookupLines);
    }

    [Theory, InlineData("35001"), InlineData("-1"), InlineData("1.5"), InlineData("\"30000\""), InlineData("null")]
    public async Task A_waitMs_outside_zero_to_the_cap_is_refused_before_any_read(string waitMs)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reads = 0;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Lookup(new LookupRoster(() => { reads++; throw new IOException("registry down"); }))
            .FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}","waitMs":{{waitMs}}}""")));
        Assert.Equal("refused: fleet.find waitMs must be an integer from 0 to 35000", failure.Message);
        Assert.Equal(0, reads);
        Assert.Empty(lookupLines);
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

    // #8965: a truncated assembly may complete with the next publication, so an opted-in wait re-reads until its deadline and
    // gets the live row; a wait that ends still truncated answers the row found before as stale, never routable.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task An_opted_in_wait_rereads_a_truncated_registry_until_the_row_arrives()
    {
        FleetMachine[] truncated = [new(Device, true, [], Truncated: true, Verified: true, HasRegistryRecord: true)];
        roster.Machines = truncated;
        var clock = new FakeTimeProvider(Started);
        var op = Waiting(new LookupRoster(() => roster.ReadScopedAsync(default)), clock);
        var caller = Hello(AgentProtocol.ScopeRead);
        var find = op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}","waitMs":30000}"""));
        await Until(() => Delays() == 1);
        Assert.False(find.IsCompleted);
        roster.Machines = [new(Device, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true)];
        await Step(clock, 5, find);
        Assert.Equal("found", JsonSerializer.SerializeToElement(await find.WaitAsync(TimeSpan.FromSeconds(5)), Web).GetProperty("result").GetString());
        roster.Machines = truncated;
        var held = op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}","waitMs":5000}"""));
        for (var s = 0; s < 4 && !held.IsCompleted; s++) { await Step(clock, 5, held); }
        Assert.Equal("stale", JsonSerializer.SerializeToElement(await held.WaitAsync(TimeSpan.FromSeconds(5)), Web).GetProperty("result").GetString());
        Assert.Equal(["fleet.find outcome=found", "fleet.find outcome=stale"], lookupLines);
    }

    // Copilot review (#9119, #8965): a session this account found before, whose machine is online but now truncated, answers its
    // last-known row as stale (never live) without a wait, with waitMs 0 and at the deadline; an unknown ID or another account keeps incomplete.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_known_session_on_a_truncated_online_machine_answers_stale_without_a_wait_and_at_the_deadline()
    {
        var scope = "account-a";
        var clock = new FakeTimeProvider(Started);
        var op = Waiting(new LookupRoster(async () => (await roster.ReadScopedAsync(default)) with { FleetScope = scope }), clock);
        var caller = Hello(AgentProtocol.ScopeRead);
        async Task<JsonElement> Find(string id, string wait = "")
        {
            var find = op.FindAsync(caller, Body("{\"sessionId\":\"" + id + "\"" + wait + "}"));
            for (var s = 0; s < 4 && !find.IsCompleted; s++) { await Step(clock, 5, find); }
            return JsonSerializer.SerializeToElement(await find.WaitAsync(TimeSpan.FromSeconds(5)), Web);
        }
        roster.Machines = [new(Device, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true)];
        Assert.Equal("found", (await Find(Node)).GetProperty("result").GetString());
        roster.Machines = [new(Device, true, [], Truncated: true, Verified: true, HasRegistryRecord: true)];
        foreach (var wait in new[] { "", ",\"waitMs\":0", ",\"waitMs\":5000" })
        {
            var held = await Find(Node, wait);
            Assert.Equal("stale", held.GetProperty("result").GetString());
            Assert.Equal("account-a", held.GetProperty("fleetScope").GetString());
            Assert.Equal(Node, held.GetProperty("session").GetProperty("node").GetString());
            Assert.Equal(Device, held.GetProperty("session").GetProperty("machine").GetString());
            Assert.False(held.GetProperty("session").GetProperty("online").GetBoolean());
        }
        Assert.Equal("incomplete", (await Find("agent_bridge_fedcba0987654321")).GetProperty("result").GetString());
        scope = "account-b";
        Assert.Equal("incomplete", (await Find(Node)).GetProperty("result").GetString());
    }

    // Copilot review (#9119): the known rows match IDs as fleet.find does, change only once a read completed, and a machine-filtered
    // notFound forgets only that machine's row.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task Known_rows_match_any_spelling_change_only_on_completed_reads_and_forget_only_the_filtered_machine()
    {
        var reject = false;
        var clock = new FakeTimeProvider(Started);
        var op = Waiting(new LookupRoster(async () =>
        {
            var read = await roster.ReadScopedAsync(default);
            return reject ? read with { Completion = _ => throw new InvalidOperationException("refused: the account changed") } : read;
        }), clock);
        var caller = Hello(AgentProtocol.ScopeRead);
        async Task<string?> Find(string id, string? machine = null)
        {
            var find = op.FindAsync(caller, Body("{\"sessionId\":\"" + id + "\"" + (machine is null ? "" : ",\"machine\":\"" + machine + "\"") + "}"));
            for (var s = 0; s < 4 && !find.IsCompleted; s++) { await Step(clock, 5, find); }
            return JsonSerializer.SerializeToElement(await find.WaitAsync(TimeSpan.FromSeconds(5)), Web).GetProperty("result").GetString();
        }
        FleetMachine[] truncated = [new(Device, true, [], Truncated: true, Verified: true, HasRegistryRecord: true)];
        roster.Machines = [new(Device, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true),
            new(OtherDevice, true, [], Verified: true, HasRegistryRecord: true)];
        Assert.Equal("found", await Find(Node));
        Assert.Equal("notFound", await Find(Node, OtherDevice));
        roster.Machines = truncated;
        Assert.Equal("stale", await Find(Node));
        roster.Machines = [new(Device, true, [], Verified: true, HasRegistryRecord: true)];
        reject = true;
        await Assert.ThrowsAnyAsync<Exception>(() => Find(Node));
        reject = false;
        roster.Machines = truncated;
        Assert.Equal("stale", await Find(Node));
        Assert.Equal("stale", await Find(Node["agent_bridge_".Length..]));
    }

    // Copilot review (#9119): after a restart, a session the checkpoint restored for this account answers stale on its truncated
    // online machine before any lookup found it; another account's checkpoint or an unknown ID keeps incomplete.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_restarted_hosts_checkpoint_rows_answer_stale_on_a_truncated_machine_before_any_found()
    {
        var scope = "account-a";
        var clock = new FakeTimeProvider(Started);
        var op = Waiting(new LookupRoster(async () => (await roster.ReadScopedAsync(default)) with { FleetScope = scope })
        { Restore = account => account == "account-a" ? [new(Device, false, [new(Node, "s", "idle", Started)])] : [] }, clock);
        var caller = Hello(AgentProtocol.ScopeRead);
        async Task<JsonElement> Find(string id)
        {
            var find = op.FindAsync(caller, Body("{\"sessionId\":\"" + id + "\"}"));
            for (var s = 0; s < 4 && !find.IsCompleted; s++) { await Step(clock, 5, find); }
            return JsonSerializer.SerializeToElement(await find.WaitAsync(TimeSpan.FromSeconds(5)), Web);
        }
        roster.Machines = [new(Device, true, [], Truncated: true, Verified: true, HasRegistryRecord: true)];
        var held = await Find(Node);
        Assert.Equal("stale", held.GetProperty("result").GetString());
        Assert.Equal(Device, held.GetProperty("session").GetProperty("machine").GetString());
        Assert.False(held.GetProperty("session").GetProperty("online").GetBoolean());
        Assert.Equal("incomplete", (await Find("agent_bridge_fedcba0987654321")).GetProperty("result").GetString());
        scope = "account-b";
        Assert.Equal("incomplete", (await Find(Node)).GetProperty("result").GetString());
    }

    // Copilot review (#9119): a completed notFound proves the checkpoint's row gone too, so the session never comes back as stale
    // when its machine next publishes a truncated list; a machine-filtered notFound on another machine leaves it.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_completed_not_found_suppresses_the_checkpoints_row_on_a_later_truncated_list()
    {
        var clock = new FakeTimeProvider(Started);
        var op = Waiting(new LookupRoster(async () => (await roster.ReadScopedAsync(default)) with { FleetScope = "account-a" })
        { Restore = _ => [new(Device, false, [new(Node, "s", "idle", Started)])] }, clock);
        var caller = Hello(AgentProtocol.ScopeRead);
        async Task<string?> Find(string id, string? machine = null)
        {
            var find = op.FindAsync(caller, Body("{\"sessionId\":\"" + id + "\"" + (machine is null ? "" : ",\"machine\":\"" + machine + "\"") + "}"));
            for (var s = 0; s < 4 && !find.IsCompleted; s++) { await Step(clock, 5, find); }
            return JsonSerializer.SerializeToElement(await find.WaitAsync(TimeSpan.FromSeconds(5)), Web).GetProperty("result").GetString();
        }
        FleetMachine[] truncated = [new(Device, true, [], Truncated: true, Verified: true, HasRegistryRecord: true)];
        roster.Machines = [new(Device, true, [], Verified: true, HasRegistryRecord: true), new(OtherDevice, true, [], Verified: true, HasRegistryRecord: true)];
        Assert.Equal("notFound", await Find(Node, OtherDevice));
        roster.Machines = truncated;
        Assert.Equal("stale", await Find(Node));
        roster.Machines = [new(Device, true, [], Verified: true, HasRegistryRecord: true)];
        Assert.Equal("notFound", await Find(Node["agent_bridge_".Length..]));
        roster.Machines = truncated;
        Assert.Equal("incomplete", await Find(Node));
    }

    // Copilot review (#9119): a machine-filtered notFound stays proved for its machine when the session is later found on another
    // machine, so the checkpoint's row on the first machine never comes back as stale.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_filtered_not_found_outlives_the_session_being_found_on_another_machine()
    {
        var clock = new FakeTimeProvider(Started);
        var op = Waiting(new LookupRoster(async () => (await roster.ReadScopedAsync(default)) with { FleetScope = "account-a" })
        { Restore = _ => [new(Device, false, [new(Node, "s", "idle", Started)])] }, clock);
        var caller = Hello(AgentProtocol.ScopeRead);
        async Task<string?> Find(string? machine = null)
        {
            var find = op.FindAsync(caller, Body("{\"sessionId\":\"" + Node + "\"" + (machine is null ? "" : ",\"machine\":\"" + machine + "\"") + "}"));
            for (var s = 0; s < 4 && !find.IsCompleted; s++) { await Step(clock, 5, find); }
            return JsonSerializer.SerializeToElement(await find.WaitAsync(TimeSpan.FromSeconds(5)), Web).GetProperty("result").GetString();
        }
        roster.Machines = [new(Device, true, [], Verified: true, HasRegistryRecord: true),
            new(OtherDevice, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true)];
        Assert.Equal("notFound", await Find(Device));
        Assert.Equal("found", await Find());
        roster.Machines = [new(Device, true, [], Verified: true, HasRegistryRecord: true), new(OtherDevice, true, [], Verified: true, HasRegistryRecord: true)];
        Assert.Equal("notFound", await Find(OtherDevice));
        roster.Machines = [new(Device, true, [], Truncated: true, Verified: true, HasRegistryRecord: true)];
        Assert.Equal("incomplete", await Find());
    }

    // Copilot review (#9119): a wait that ends still truncated answers its stale row from the read it last completed; the snapshot
    // is never completed a second time for it.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task A_stale_answer_at_the_deadline_completes_each_read_once()
    {
        var (reads, completions) = (0, 0);
        var clock = new FakeTimeProvider(Started);
        var op = Waiting(new LookupRoster(async () =>
        {
            var read = await roster.ReadScopedAsync(default);
            Interlocked.Increment(ref reads);
            // The deadline passes while the truncated read completes, so the wait ends on the read just completed.
            return read with { Completion = build => { Interlocked.Increment(ref completions); if (read.Machines[0].Truncated) { clock.Advance(TimeSpan.FromSeconds(6)); } return build(); } };
        }), clock);
        var caller = Hello(AgentProtocol.ScopeRead);
        roster.Machines = [new(Device, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true)];
        Assert.Equal("found", JsonSerializer.SerializeToElement(await op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}"}""")), Web).GetProperty("result").GetString());
        roster.Machines = [new(Device, true, [], Truncated: true, Verified: true, HasRegistryRecord: true)];
        var held = await op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}","waitMs":5000}""")).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("stale", JsonSerializer.SerializeToElement(held, Web).GetProperty("result").GetString());
        Assert.Equal((2, 2), (reads, completions));
    }

    // Copilot review (#9119): the retained-history fallback answers only for the account the lookup pinned; history another account
    // retained meanwhile keeps the original refusal, never that account's row.
    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task The_retained_fallback_never_answers_from_another_account_than_the_lookup_pinned()
    {
        var retainedFor = "account-a";
        var op = Lookup(new LookupRoster(() =>
        {
            RegistryReads.LookupAccount!.Value ??= "account-a";
            throw new InvalidOperationException("refused: " + FleetLookupOutcome.CoverageUnknown);
        })
        { Display = () => new(retainedFor, [new(Device, false, [new(Node, "s", "idle", Started)]) { ConnectionUnavailable = true }]) });
        var caller = Hello(AgentProtocol.ScopeRead);
        async Task<JsonElement> Find() => JsonSerializer.SerializeToElement(await op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}"}""")), Web);
        Assert.Equal("stale", (await Find()).GetProperty("result").GetString());
        retainedFor = "account-b";
        Assert.DoesNotContain("stale", (await Assert.ThrowsAnyAsync<Exception>(Find)).Message);

        // Copilot review (#9119): a read that fails before any account is pinned proves no account, so no retained history answers.
        var unpinned = Lookup(new LookupRoster(() => throw new InvalidOperationException("refused: " + FleetLookupOutcome.CoverageUnknown))
        { Display = () => new("account-a", [new(Device, false, [new(Node, "s", "idle", Started)]) { ConnectionUnavailable = true }]) });
        Assert.DoesNotContain("stale", (await Assert.ThrowsAnyAsync<Exception>(() => unpinned.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}"}""")))).Message);
    }
}

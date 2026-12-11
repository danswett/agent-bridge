using System.Text.Json;
using AgentBridge.Host.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class RosterReadMissTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    static JsonElement Frame(bool truncated = false, string machine = "M", string node = "agent_bridge_aaaaaaaaaaaaaaaa", DateTimeOffset? at = null,
        long seq = 1, string epoch = "0123456789abcdef") => JsonSerializer.SerializeToElement(new
    {
        machine, online = true,
        record = new { epoch, seq, at = at ?? Now, truncated,
            sessions = new[] { new { node, state = "idle", since = Now } } },
    });

    [Theory]
    [InlineData("disconnected")]
    [InlineData("unavailable")]
    [InlineData("account_changed")]
    [InlineData("publication_pending")]
    [InlineData("canceled")]
    public async Task A_refused_read_logs_one_fixed_cause_and_charges_one_miss(string cause)
    {
        var logs = new List<string>();
        var account = "account";
        var connection = new LocalFleetRegistryTests.Connection
        { RegistrySnapshot = new("0123456789abcdef", 1, [Frame()]) };
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now), currentAccount: () => account, log: logs.Add);
        if (cause != "disconnected") { reader.AttachRegistry(connection); }
        if (cause == "unavailable") { connection.RegistrySnapshot = null; connection.Registry(); }
        if (cause == "account_changed") { account = "private account\nnever log"; }
        if (cause == "publication_pending") { connection.RegistrySnapshot = new("0123456789abcdef", 2, [Frame()]); }
        using var fresh = RegistryReads.Scope(true);
        using var stop = new CancellationTokenSource();
        if (cause == "canceled") { stop.Cancel(); }

        if (cause == "canceled") { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadScopedAsync(stop.Token)); }
        else { await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadScopedAsync(stop.Token)); }

        Assert.Equal($"roster read miss read=1 cause={cause}", Assert.Single(logs));
        var counts = reader.ReadMetrics.Snapshot;
        Assert.Equal(1, counts.Reads);
        Assert.Equal(1, counts.Misses);
        Assert.Equal(0m, counts.Availability);
        Assert.False(counts.WithinBudget);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_and_whole_roster_reads_share_the_counter_and_do_not_log_success(bool exact)
    {
        var logs = new List<string>();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now), log: logs.Add);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        { RegistrySnapshot = new("0123456789abcdef", 1, [Frame()]) });
        var snapshot = exact ? await reader.ReadForIdAsync("agent_bridge_aaaaaaaaaaaaaaaa", null, default)
            : await reader.ReadScopedAsync(default);
        Assert.Single(snapshot.Machines);
        Assert.True((bool)snapshot.CompleteRead(() => true));
        Assert.Throws<InvalidOperationException>(() => snapshot.CompleteRead(() => throw new InvalidOperationException("consumer failure")));
        Assert.Equal(0, reader.ReadMetrics.Snapshot.Misses);
        reader.AttachRegistry(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
        Assert.Equal("roster read miss read=2 cause=disconnected", Assert.Single(logs));
        Assert.Equal(2, reader.ReadMetrics.Snapshot.Reads);
        Assert.Equal(1, reader.ReadMetrics.Snapshot.Misses);
        Assert.Equal(50m, reader.ReadMetrics.Snapshot.Availability);
    }

    [Theory]
    [InlineData(false, "stale")]
    [InlineData(true, "truncated")]
    public async Task Incomplete_or_expired_publications_consume_budget_without_changing_the_result(bool truncated, string cause)
    {
        var logs = new List<string>();
        var time = new FakeTimeProvider(Now);
        var reader = new RelayFleetRoster(time: time, log: logs.Add);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        { RegistrySnapshot = new("0123456789abcdef", 1, [Frame(truncated)]) });
        if (!truncated) { time.Advance(TimeSpan.FromSeconds(61)); }
        var machine = Assert.Single((await reader.ReadScopedAsync(default)).Machines);
        Assert.Equal(truncated, machine.Truncated);
        Assert.Equal(truncated, machine.Online);
        Assert.Equal($"roster read miss read=1 cause={cause}", Assert.Single(logs));
        Assert.Equal(1, reader.ReadMetrics.Snapshot.Misses);
    }

    [Theory]
    [InlineData(false, "connection_changed")]
    [InlineData(true, "membership_changed")]
    public async Task A_late_completion_refusal_converts_the_same_read_to_a_miss_only_once(bool pinFailure, string cause)
    {
        var logs = new List<string>();
        var refused = false;
        var reader = new RelayFleetRoster(() => refused ? throw new InvalidOperationException("private pin failure") : null,
            time: new FakeTimeProvider(Now), log: logs.Add);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        { RegistrySnapshot = new("0123456789abcdef", 1, [Frame()]) });
        var snapshot = await reader.ReadScopedAsync(default);
        if (pinFailure) { refused = true; } else { reader.AttachRegistry(null); }
        Assert.Throws<InvalidOperationException>(() => snapshot.CompleteRead(() => true));
        Assert.Throws<InvalidOperationException>(() => snapshot.CompleteRead(() => true));
        Assert.Equal($"roster read miss read=1 cause={cause}", Assert.Single(logs));
        Assert.Equal(1, reader.ReadMetrics.Snapshot.Reads);
        Assert.Equal(1, reader.ReadMetrics.Snapshot.Misses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Captured_messaging_reads_charge_the_original_reader_after_a_connection_switch(bool exact)
    {
        var logs = new List<string>();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now), log: logs.Add);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        { RegistrySnapshot = new("0123456789abcdef", 1, [Frame()]) });
        var captured = reader.CaptureMessagingConnection()!;
        reader.AttachRegistry(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => exact
            ? captured.ReadForIdAsync!("agent_bridge_aaaaaaaaaaaaaaaa", null, default) : captured.ReadAsync(default));
        Assert.Equal("roster read miss read=1 cause=connection_changed", Assert.Single(logs));
        Assert.Equal(1, reader.ReadMetrics.Snapshot.Misses);
    }

    [Fact]
    public async Task Known_only_offline_rows_and_an_absent_exact_id_are_successful_reads()
    {
        var logs = new List<string>();
        var reader = new RelayFleetRoster(log: logs.Add);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        { RegistrySnapshot = new("0123456789abcdef", 1, []), Snapshot = new([], [new("M", "offline", "host", Now)]) });
        Assert.False(Assert.Single((await reader.ReadScopedAsync(default)).Machines).Online);
        Assert.DoesNotContain((await reader.ReadForIdAsync("agent_bridge_aaaaaaaaaaaaaaaa", null, default)).Machines, m => m.Online);
        Assert.Empty(logs);
        Assert.Equal(0, reader.ReadMetrics.Snapshot.Misses);
        Assert.True(reader.ReadMetrics.Snapshot.WithinBudget);
    }

    [Theory]
    [InlineData("aaaaaaaaaaaaaaaa", 0)]
    [InlineData("bbbbbbbbbbbbbbbb", 0)]
    [InlineData("cccccccccccccccc", 1)]
    public async Task Truncation_only_charges_an_exact_lookup_without_a_live_match(string id, int misses)
    {
        var logs = new List<string>();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now), log: logs.Add);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        {
            RegistrySnapshot = new("0123456789abcdef", 1, [Frame(true), Frame(machine: "B", node: "agent_bridge_bbbbbbbbbbbbbbbb")]),
            Snapshot = new([new("M", "M", "host", Now), new("B", "B", "host", Now)], []),
        });
        await reader.ReadForIdAsync(id, null, default);
        Assert.Equal(misses, reader.ReadMetrics.Snapshot.Misses);
        Assert.Equal(misses, logs.Count);
    }

    [Fact]
    public async Task An_expired_peer_does_not_charge_a_positive_exact_match()
    {
        var logs = new List<string>();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now), log: logs.Add);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        {
            RegistrySnapshot = new("0123456789abcdef", 1, [Frame(at: Now.AddSeconds(-61)), Frame(machine: "B", node: "agent_bridge_bbbbbbbbbbbbbbbb")]),
            Snapshot = new([new("M", "M", "host", Now), new("B", "B", "host", Now)], []),
        });
        Assert.Single((await reader.ReadForIdAsync("bbbbbbbbbbbbbbbb", null, default)).Machines);
        Assert.Equal(0, reader.ReadMetrics.Snapshot.Misses);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task Expiry_during_publication_is_charged_but_ordinary_offline_truncated_history_is_not()
    {
        var time = new FakeTimeProvider(Now.AddSeconds(61));
        var logs = new List<string>();
        var reader = new RelayFleetRoster(time: time, log: logs.Add);
        var connection = new LocalFleetRegistryTests.Connection { RegistrySnapshot = new("0123456789abcdef", 1, [Frame(true)]) };
        reader.AttachRegistry(connection);
        await reader.ReadScopedAsync(default);
        Assert.Equal("roster read miss read=1 cause=stale", Assert.Single(logs));
        await reader.ReadForIdAsync("agent_bridge_aaaaaaaaaaaaaaaa", null, default);
        Assert.Equal("roster read miss read=2 cause=stale", logs[1]);
        reader = new RelayFleetRoster(time: new FakeTimeProvider(Now), log: logs.Add);
        reader.AttachRegistry(connection);
        connection.Presence(new([], [new("M", "offline", "host", Now)]));
        await reader.ReadScopedAsync(default);
        Assert.Equal(0, reader.ReadMetrics.Snapshot.Misses);
        Assert.Equal(2, logs.Count);
    }

    [Fact]
    public async Task An_invalid_publication_logs_no_exception_or_record_content()
    {
        var logs = new List<string>();
        var reader = new RelayFleetRoster(log: logs.Add);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        { RegistrySnapshot = new("0123456789abcdef", 1, [JsonSerializer.SerializeToElement(new
            { machine = "M", name = "private", online = "secret", record = new { sessions = Array.Empty<object>() } })]) });
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadScopedAsync(default));
        Assert.Equal("roster read miss read=1 cause=invalid_record", Assert.Single(logs));
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { RegistrySnapshot = null });
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadScopedAsync(default));
        Assert.Equal("roster read miss read=2 cause=unavailable", logs[1]);
    }

    [Fact]
    public async Task A_registry_stream_reset_after_an_invalid_publication_is_unavailable_not_invalid()
    {
        var logs = new List<string>();
        var reader = new RelayFleetRoster(log: logs.Add);
        var connection = new LocalFleetRegistryTests.Connection
        { RegistrySnapshot = new("0123456789abcdef", 1, [JsonSerializer.SerializeToElement(new { machine = "M", online = "bad", record = new { sessions = Array.Empty<object>() } })]) };
        reader.AttachRegistry(connection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadScopedAsync(default));
        connection.RegistrySnapshot = null;
        connection.Registry();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadScopedAsync(default));
        Assert.Equal(["roster read miss read=1 cause=invalid_record", "roster read miss read=2 cause=unavailable"], logs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fresh_online_record_refused_as_out_of_order_is_charged_as_stale(bool exact)
    {
        var logs = new List<string>();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now), log: logs.Add);
        var connection = new LocalFleetRegistryTests.Connection
        {
            RegistrySnapshot = new("0123456789abcdef", 1, [Frame(seq: 2)]),
            Snapshot = new([new("M", "M", "host", Now)], []),
        };
        reader.AttachRegistry(connection);
        connection.RegistrySnapshot = new("0123456789abcdef", 2, [Frame(seq: 1)]);
        connection.Registry();
        connection.RegistrySnapshot = new("0123456789abcdef", 3, [Frame(at: Now.AddSeconds(-5), epoch: "fedcba9876543210")]);
        connection.Registry();
        var machine = Assert.Single((exact ? await reader.ReadForIdAsync("aaaaaaaaaaaaaaaa", null, default) : await reader.ReadScopedAsync(default)).Machines);
        Assert.False(machine.Online);
        Assert.Equal("roster read miss read=1 cause=stale", Assert.Single(logs));
    }

    [Theory]
    [InlineData(null, false, false, 1, 61)]
    [InlineData("M", false, false, 1, 61)]
    [InlineData("B", false, false, 0, 61)]
    [InlineData(null, true, false, 0, 61)]
    [InlineData(null, true, true, 0, 61)]
    [InlineData(null, false, true, 1, 61)]
    [InlineData(null, false, false, 1, 86401)]
    public async Task Absent_ids_charge_only_expiry_in_the_current_membership_and_machine_scope(string? machine, bool exclude, bool expiredAtPublication, int misses, int seconds)
    {
        var time = new FakeTimeProvider(expiredAtPublication ? Now.AddSeconds(61) : Now);
        var logs = new List<string>();
        AgentBridge.Roster.RosterVerifier? membership = null;
        var reader = new RelayFleetRoster(() => membership, time: time, log: logs.Add);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { RegistrySnapshot = new("0123456789abcdef", 1, [Frame()]) });
        if (exclude)
        {
            var world = new World();
            world.Genesis("P");
            membership = new(world.AccountId, world.GenerationId, () => world.Now);
            world.Feed(membership, "G");
        }
        if (!expiredAtPublication) { time.Advance(TimeSpan.FromSeconds(seconds)); }
        Assert.DoesNotContain((await reader.ReadForIdAsync("bbbbbbbbbbbbbbbb", machine, default)).Machines, m => m.Online);
        Assert.Equal(misses, reader.ReadMetrics.Snapshot.Misses);
        Assert.Equal(misses, logs.Count);
        if (misses != 0) { Assert.Equal("roster read miss read=1 cause=stale", Assert.Single(logs)); }
    }

    [Fact]
    public void The_offline_measure_uses_the_same_counter_and_five_nines_budget_as_the_reader()
    {
        var measured = new RosterSloMeasurements(_ => { });
        measured.Read("registry.read", () => null);
        measured.Read("registry.read", () => throw new IOException("private message"));
        Assert.Equal(2, measured.Counts.Reads);
        Assert.Equal(1, measured.Counts.Misses);
        Assert.Equal(measured.Counts.Availability, measured.Availability);
        Assert.Equal(measured.Counts.WithinBudget, measured.WithinBudget);
        Assert.False(RosterReadMetrics.FitsBudget(99_999, 1));
        Assert.True(RosterReadMetrics.FitsBudget(100_000, 1));
        Assert.False(RosterReadMetrics.FitsBudget(100_000, 2));
        var empty = new RosterReadMetrics(_ => { }).Snapshot;
        Assert.Null(empty.Availability);
        Assert.False(empty.WithinBudget);
    }
}

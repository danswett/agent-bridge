using System.Text.Json;
using AgentBridge.Host.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class RosterReadMissTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    static JsonElement Frame() => JsonSerializer.SerializeToElement(new
    {
        machine = "M", online = true,
        record = new { epoch = "0123456789abcdef", seq = 1, at = Now, truncated = false,
            sessions = new[] { new { node = "agent_bridge_aaaaaaaaaaaaaaaa", state = "idle", since = Now } } },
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

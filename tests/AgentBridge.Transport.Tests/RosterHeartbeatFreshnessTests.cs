using System.Text.Json;
using AgentBridge.Relay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RosterHeartbeatFreshnessTests
{
    const string Machine = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task An_unchanged_online_host_stays_within_a_minute_in_memory_and_storage_without_reconnecting()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var store = new MemoryRosterStore();
        var roster = new MachineRoster(new RelayOptions { Roster = { Time = clock } },
            new RelayMetrics(services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(), () => 1),
            NullLogger<MachineRoster>.Instance, store);
        await roster.ConnectedAsync("account", Machine, "host", "host");
        await roster.FlushAsync();

        // Step only the existing writer cadence; no reconnects, changes or forced flushes.
        for (var tick = 0; tick < 16; tick++)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            await roster.FlushAsync();
            var known = Assert.Single(roster.Known("account", _ => false)!);
            Assert.InRange(clock.GetUtcNow() - known.LastSeen, TimeSpan.Zero, TimeSpan.FromSeconds(60));
            var stored = await store.ReadAsync(roster.NameOf("account"), default);
            var persisted = Assert.Single(JsonSerializer.Deserialize<RosterDocument>(stored!.Body, Json)!.Machines);
            Assert.InRange(clock.GetUtcNow() - persisted.LastSeen, TimeSpan.Zero, TimeSpan.FromSeconds(60));
        }
        Assert.Equal(3, store.Writes);

        roster.Disconnected("account", Machine, "host");
        var leftAt = Assert.Single(roster.Known("account", _ => false)!).LastSeen;
        clock.Advance(TimeSpan.FromSeconds(80));
        await roster.FlushAsync();
        Assert.Equal(leftAt, Assert.Single(roster.Known("account", _ => false)!).LastSeen);
    }

    [Fact]
    public async Task Faster_host_refresh_does_not_make_a_reader_only_account_reload_storage_every_heartbeat()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var store = new CountingStore();
        var roster = new MachineRoster(new RelayOptions { TokenKey = Convert.ToBase64String(new byte[32]), Roster = { Time = clock } },
            new RelayMetrics(services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(), () => 1),
            NullLogger<MachineRoster>.Instance, store);
        await roster.ConnectedAsync("account", Machine, "phone", "pwa");
        Assert.Equal(1, store.Reads);
        clock.Advance(TimeSpan.FromSeconds(60));
        await roster.FlushAsync();
        Assert.Equal(2, store.Reads);
        clock.Advance(TimeSpan.FromSeconds(25));
        await roster.FlushAsync();
        Assert.Equal(2, store.Reads);
        clock.Advance(TimeSpan.FromSeconds(575));
        await roster.FlushAsync();
        Assert.Equal(3, store.Reads);
    }

    sealed class CountingStore : IRosterStore
    {
        public int Reads;
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult<StoredRoster?>(null);
        }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) =>
            throw new InvalidOperationException("A reader-only account must not write.");
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) =>
            throw new InvalidOperationException("A reader-only account must not delete.");
    }

    [Fact]
    public void Online_deltas_carry_relay_receipt_time_without_changing_the_record_or_refreshing_offline_rows()
    {
        var clock = new FakeTimeProvider();
        var stream = new RegistryStream(clock);
        var record = JsonSerializer.SerializeToElement(new { at = clock.GetUtcNow().AddHours(-1), sessions = new object[0] });
        clock.Advance(TimeSpan.FromSeconds(80));
        var changed = JsonSerializer.Deserialize<JsonElement>(stream.Changed(new
        {
            t = "registry-changed", machine = Machine, online = true, record,
        }, Json));
        Assert.True(changed.TryGetProperty("lastSeen", out var seen));
        Assert.Equal(clock.GetUtcNow(), seen.GetDateTimeOffset());
        Assert.True(JsonElement.DeepEquals(record, changed.GetProperty("record")));
        var offline = JsonSerializer.Deserialize<JsonElement>(stream.Changed(new
        {
            t = "registry-changed", machine = Machine, online = false, record = (object?)null,
        }, Json));
        Assert.False(offline.TryGetProperty("lastSeen", out _));
    }
}

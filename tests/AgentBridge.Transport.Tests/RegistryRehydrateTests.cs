using AgentBridge.Relay;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

// #6420: the session registry kept in the relay's store, so a restarted relay shows every machine at once.
public sealed class RegistryRehydrateTests
{
    static JsonElement Record(string machine, long seq) => JsonSerializer.SerializeToElement(new JsonObject
    {
        ["v"] = 1, ["machine"] = machine, ["epoch"] = "0123456789abcdef", ["seq"] = seq,
        ["at"] = DateTimeOffset.UtcNow.ToString("o"), ["truncated"] = false,
        ["sessions"] = new JsonArray(new JsonObject
        {
            ["id"] = "0000000000010000", ["node"] = "agent_bridge_0000000000010000",
            ["sessionId"] = "00000000-0001-0000-0000-000000000000", ["displayRole"] = "builder",
            ["name"] = "build", ["state"] = "working", ["since"] = DateTimeOffset.UtcNow.ToString("o"),
        }),
    });

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_restarted_relay_shows_the_registry_at_once_stale_until_the_host_puts_again()
    {
        var store = new MemoryRosterStore();
        var key = P256KeyPair.Generate();
        string machine;
        await using (var relay = await TestRelay.StartAsync(o => { o.Roster.RegistryStore = store; o.Roster.FlushEvery = TimeSpan.FromHours(1); }))
        {
            var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "desk", "host", key);
            machine = host.Id;
            await host.Relay.RegistryPutAsync(Record(machine, 1));
            var snapshot = relay.App.Services.GetRequiredService<RegistrySnapshot>();
            await snapshot.FlushAsync(CancellationToken.None);
            Assert.Equal(1, store.Writes);
            await relay.App.StopAsync();
            // Draining closed the host's socket; a write now would store an empty registry.
            await snapshot.FlushAsync(CancellationToken.None);
            Assert.Equal(1, store.Writes);
        }

        await using var again = await TestRelay.StartAsync(o => o.Roster.RegistryStore = store);
        var phone = await again.ConnectAsync(again.TokenFor(1, "octo"), "phone", "pwa");
        var row = Assert.Single(await phone.Relay.RegistryGetAsync());
        Assert.Equal(machine, row.GetProperty("machine").GetString());
        Assert.True(row.GetProperty("online").GetBoolean());
        Assert.True(row.GetProperty("stale").GetBoolean());
        Assert.Equal("build", row.GetProperty("record").GetProperty("sessions")[0].GetProperty("name").GetString());
        // Another account sees none of it.
        var mallory = await again.ConnectAsync(again.TokenFor(2, "mallory"), "mallory", "pwa");
        Assert.Empty(await mallory.Relay.RegistryGetAsync());
        // Public counts wait for the host to confirm.
        var hub = again.App.Services.GetRequiredService<RelayHub>();
        Assert.Null(hub.ReadPublicWorking("1").Working.ByRole.Builders);

        var back = await again.ConnectAsync(again.TokenFor(1, "octo"), "desk", "host", key);
        await back.Relay.RegistryPutAsync(Record(machine, 2));
        var confirmed = Assert.Single(await phone.Relay.RegistryGetAsync());
        Assert.True(confirmed.GetProperty("online").GetBoolean());
        Assert.False(confirmed.TryGetProperty("stale", out _));
        Assert.Equal(1, hub.ReadPublicWorking("1").Working.ByRole.Builders);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Forgetting_a_rehydrated_machine_drops_its_row()
    {
        var store = new MemoryRosterStore();
        var roster = new MemoryRosterStore();
        var tokenKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        string machine;
        await using (var relay = await TestRelay.StartAsync(o => { o.TokenKey = tokenKey; o.Roster.Store = roster; o.Roster.RegistryStore = store; o.Roster.FlushEvery = TimeSpan.FromHours(1); }))
        {
            var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "desk", "host");
            var watcher = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "pwa");
            machine = host.Id;
            await host.Relay.RegistryPutAsync(Record(machine, 1));
            await relay.App.Services.GetRequiredService<RegistrySnapshot>().FlushAsync(CancellationToken.None);
            // The roster keeps a machine once its host has left.
            await host.DisposeAsync();
            await Wait.UntilAsync(() => watcher.Relay.Known?.Any(k => k.Id == machine) == true, "the host is known");
            await relay.App.StopAsync();
        }

        await using var again = await TestRelay.StartAsync(o => { o.TokenKey = tokenKey; o.Roster.Store = roster; o.Roster.RegistryStore = store; });
        var phone = await again.ConnectAsync(again.TokenFor(1, "octo"), "phone", "pwa");
        await Wait.UntilAsync(() => phone.Relay.Known?.Any(k => k.Id == machine) == true, "the host is known again");
        Assert.Single(await phone.Relay.RegistryGetAsync());
        Assert.Null(await phone.Relay.ForgetAsync(machine));
        Assert.Empty(await phone.Relay.RegistryGetAsync());
        var snapshot = again.App.Services.GetRequiredService<RegistrySnapshot>();
        var writes = store.Writes;
        await snapshot.FlushAsync(CancellationToken.None);
        Assert.Equal(writes + 1, store.Writes);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_failing_store_leaves_the_registry_in_memory_and_never_blocks_a_put()
    {
        var store = new BrokenStore();
        await using var relay = await TestRelay.StartAsync(o =>
        {
            o.Roster.RegistryStore = store;
            o.Roster.FlushEvery = TimeSpan.FromHours(1);
            o.Roster.StoreTimeout = TimeSpan.FromMilliseconds(100);
        });
        Assert.Contains(relay.Logs, l => l.Contains("Registry not rehydrated"));
        var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "desk", "host");
        await host.Relay.RegistryPutAsync(Record(host.Id, 1));
        await relay.App.Services.GetRequiredService<RegistrySnapshot>().FlushAsync(CancellationToken.None);
        Assert.Contains(relay.Logs, l => l.Contains("Registry snapshot not written"));
        Assert.Equal(host.Id, Assert.Single(await host.Relay.RegistryGetAsync()).GetProperty("machine").GetString());
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expiry_is_persisted_without_a_subscriber_even_after_a_read_erases_the_record(bool read)
    {
        var store = new MemoryRosterStore();
        var time = new FakeTimeProvider();
        await using var relay = await TestRelay.StartAsync(o =>
        { o.Roster.RegistryStore = store; o.Roster.Time = time; o.Roster.FlushEvery = TimeSpan.FromHours(1); });
        var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "desk", "host");
        await host.Relay.RegistryPutAsync(Record(host.Id, 1));
        var snapshot = relay.App.Services.GetRequiredService<RegistrySnapshot>();
        await snapshot.FlushAsync(default);
        time.Advance(TimeSpan.FromSeconds(61));
        if (read) { Assert.False(Assert.Single(await host.Relay.RegistryGetAsync()).GetProperty("online").GetBoolean()); }
        await snapshot.FlushAsync(default);
        using var stored = JsonDocument.Parse((await store.ReadAsync(RegistrySnapshot.Name, default))!.Body);
        Assert.Empty(stored.RootElement.GetProperty("rows").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rehydrated_rows_survive_flush_and_restart_until_removed_or_expired(bool remove)
    {
        var store = new MemoryRosterStore();
        await store.WriteAsync(RegistrySnapshot.Name, JsonSerializer.SerializeToUtf8Bytes(new
        { v = 1, rows = new[] { new { a = "1", m = "desk", j = Record("desk", 1).GetRawText() } } }), null, default);
        var time = new FakeTimeProvider();
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var metrics = new RelayMetrics(services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(), () => 0);
        var options = new RelayOptions { Roster = { Time = time, FlushEvery = TimeSpan.FromHours(1) } };
        RelayHub Hub() => new(options, null!, null!, null!, null!, null!, null!, null!, metrics,
            NullLogger<RelayHub>.Instance, null!, null!);
        static SessionRegistry Registry(RelayHub hub) => (SessionRegistry)typeof(RelayHub)
            .GetField("registry", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(hub)!;
        RegistrySnapshot Snapshot(RelayHub hub) => new(hub, options, metrics, NullLogger<RegistrySnapshot>.Instance, store);
        var hub = Hub();
        using var snapshot = Snapshot(hub);
        await snapshot.StartAsync(default);
        await snapshot.FlushAsync(default);
        Assert.Null(Registry(hub).Put("1", "other", Record("other", 1)));
        if (remove) { Assert.Null(Registry(hub).Read("1").Single(r => r.Machine == "desk").LastSeen); }
        else { Assert.Equal(2, Registry(hub).Snapshot().Count); }
        await snapshot.FlushAsync(default);
        var restarted = Hub();
        using var again = Snapshot(restarted);
        await again.StartAsync(default);
        Assert.True(Registry(restarted).IsStale("1", "desk"));
        using var recovered = JsonDocument.Parse(Registry(restarted).Read("1").Single(r => r.Machine == "desk").Json);
        Assert.Equal("build", recovered.RootElement.GetProperty("sessions")[0].GetProperty("name").GetString());
        if (remove) { Registry(restarted).Drop("1", "desk"); }
        else { time.Advance(TimeSpan.FromSeconds(61)); }
        await again.FlushAsync(default);
        using var stored = JsonDocument.Parse((await store.ReadAsync(RegistrySnapshot.Name, default))!.Body);
        Assert.DoesNotContain(stored.RootElement.GetProperty("rows").EnumerateArray(), r => r.GetProperty("m").GetString() == "desk");
        await again.StopAsync(default);
        await snapshot.StopAsync(default);
    }

    // Reads hang until the caller gives up; writes fail.
    sealed class BrokenStore : IRosterStore
    {
        public async Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) { await Task.Delay(Timeout.Infinite, ct); return null; }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) => throw new IOException("down");
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new IOException("down");
    }
}

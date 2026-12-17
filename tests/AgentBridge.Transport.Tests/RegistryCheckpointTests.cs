using System.Text.Json;
using AgentBridge.Relay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RegistryCheckpointTests
{
    const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    static readonly DateTimeOffset Now = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
    static JsonElement Record(string machine, long seq = 50) => JsonSerializer.SerializeToElement(new
    {
        v = 1, machine, epoch = "0123456789abcdef", seq, at = Now, truncated = false,
        sessions = new[] { new { id = "aaaaaaaaaaaaaaaa", node = "agent_bridge_aaaaaaaaaaaaaaaa", name = "builder", state = "idle", since = Now } },
    });

    sealed class Fixture : IAsyncDisposable
    {
        readonly ServiceProvider services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        public readonly SessionRegistry Registry;
        public readonly RegistrySnapshot Snapshot;
        public bool Draining;
        public Fixture(MemoryRosterStore store, FakeTimeProvider clock)
        {
            Registry = new(clock);
            var options = new RelayOptions { Roster = { Time = clock, FlushEvery = TimeSpan.FromDays(1) } };
            Snapshot = new(Registry, () => Draining, options,
                new RelayMetrics(services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(), () => 0),
                NullLogger<RegistrySnapshot>.Instance, store);
        }
        public async ValueTask DisposeAsync()
        { await Snapshot.StopAsync(default); Snapshot.Dispose(); await services.DisposeAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovered_checkpoints_survive_a_flush_and_second_restart_without_renewing_unconfirmed_rows(bool confirmOne)
    {
        var store = new MemoryRosterStore();
        var clock = new FakeTimeProvider(Now);
        await using (var first = new Fixture(store, clock))
        {
            await first.Snapshot.StartAsync(default);
            Assert.Null(first.Registry.Put("account", A, Record(A)));
            Assert.Null(first.Registry.Put("account", B, Record(B)));
            await first.Snapshot.FlushAsync(default);
        }
        clock.Advance(TimeSpan.FromSeconds(20));
        await using (var recovered = new Fixture(store, clock))
        {
            await recovered.Snapshot.StartAsync(default);
            Assert.Equal(2, recovered.Registry.Read("account").Count);
            if (confirmOne) { Assert.Null(recovered.Registry.Put("account", A, Record(A, 1))); }
            await recovered.Snapshot.FlushAsync(default);
        }
        clock.Advance(TimeSpan.FromSeconds(20));
        await using (var again = new Fixture(store, clock))
        {
            await again.Snapshot.StartAsync(default);
            Assert.Equal(2, again.Registry.Read("account").Count);
            Assert.True(again.Registry.IsStale("account", B));
            await again.Snapshot.FlushAsync(default);
        }
        clock.Advance(TimeSpan.FromSeconds(21));
        await using var expired = new Fixture(store, clock);
        await expired.Snapshot.StartAsync(default);
        var fresh = expired.Registry.Read("account").Where(r => r.Fresh).ToList();
        if (confirmOne) { Assert.Equal(A, Assert.Single(fresh).Machine); }
        else { Assert.Empty(fresh); }
        await expired.Snapshot.FlushAsync(default);
        using var persisted = JsonDocument.Parse((await store.ReadAsync(RegistrySnapshot.Name, default))!.Body);
        Assert.Equal(confirmOne ? 1 : 0, persisted.RootElement.GetProperty("rows").GetArrayLength());
    }

    [Fact]
    public async Task A_legacy_checkpoint_receives_one_expiry_deadline_before_the_next_restart()
    {
        var store = new MemoryRosterStore();
        await store.WriteAsync(RegistrySnapshot.Name, JsonSerializer.SerializeToUtf8Bytes(new
        { v = 1, rows = new[] { new { a = "account", m = A, j = Record(A).GetRawText() } } }), null, default);
        var clock = new FakeTimeProvider(Now);
        await using (var recovered = new Fixture(store, clock))
        {
            await recovered.Snapshot.StartAsync(default);
            Assert.Single(recovered.Registry.Read("account"));
            await recovered.Snapshot.FlushAsync(default);
        }
        clock.Advance(TimeSpan.FromSeconds(61));
        await using var again = new Fixture(store, clock);
        await again.Snapshot.StartAsync(default);
        Assert.Empty(again.Registry.Read("account"));
        await again.Snapshot.FlushAsync(default);
        using var persisted = JsonDocument.Parse((await store.ReadAsync(RegistrySnapshot.Name, default))!.Body);
        Assert.Empty(persisted.RootElement.GetProperty("rows").EnumerateArray());
    }

    [Fact]
    public async Task A_recovered_checkpoint_keeps_explicit_drops_and_never_flushes_a_draining_relay()
    {
        var store = new MemoryRosterStore();
        var clock = new FakeTimeProvider(Now);
        await using (var first = new Fixture(store, clock))
        {
            await first.Snapshot.StartAsync(default);
            Assert.Null(first.Registry.Put("account", A, Record(A)));
            await first.Snapshot.FlushAsync(default);
        }
        await using (var recovered = new Fixture(store, clock))
        {
            await recovered.Snapshot.StartAsync(default);
            Assert.True(recovered.Registry.Drop("account", A));
            recovered.Draining = true;
            var writes = store.Writes;
            await recovered.Snapshot.FlushAsync(default);
            Assert.Equal(writes, store.Writes);
            recovered.Draining = false;
            await recovered.Snapshot.FlushAsync(default);
        }
        await using var again = new Fixture(store, clock);
        await again.Snapshot.StartAsync(default);
        Assert.Empty(again.Registry.Read("account"));
    }
}

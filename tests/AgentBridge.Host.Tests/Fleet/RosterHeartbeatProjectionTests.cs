using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Relay;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class RosterHeartbeatProjectionTests
{
    [Fact]
    public void Heartbeats_refresh_host_machine_json_without_a_new_baseline_and_offline_keeps_the_last_receipt()
    {
        var clock = new FakeTimeProvider();
        var started = clock.GetUtcNow();
        var stream = new RegistryStream(clock);
        var cache = new RelayRegistryCache();
        var reader = new RelayFleetRoster(time: clock);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        const string Machine = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        JsonElement Record(long seq) => JsonSerializer.SerializeToElement(new
        {
            machine = Machine,
            epoch = "0123456789abcdef",
            seq,
            at = clock.GetUtcNow(),
            sessions = new[] { new { node = "agent_bridge_aaaaaaaaaaaaaaaa", state = "working", since = started } },
        });
        var (generation, revision) = stream.Capture((g, r) => (g, r));
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [
            JsonSerializer.SerializeToElement(new
            {
                t = "registry", generation, revision, part = 1, of = 1, machine = Machine,
                name = "host", online = true, lastSeen = started, record = Record(1),
            }),
            JsonSerializer.SerializeToElement(new { t = "registry", generation, revision, known = new object[0] }),
        ]));

        for (var seq = 2; seq <= 5; seq++)
        {
            clock.Advance(TimeSpan.FromSeconds(20));
            cache.ApplyChanged(JsonSerializer.Deserialize<JsonElement>(stream.Changed(new
            {
                t = "registry-changed",
                machine = Machine,
                online = true,
                record = Record(seq),
            }, json)));
        }

        var machine = Assert.Single(reader.Read(cache.Snapshot!.Frames, enforceFreshness: true));
        Assert.True(machine.Online);
        Assert.Single(machine.Sessions);
        var hostJson = JsonSerializer.SerializeToElement(machine, json);
        var seen = hostJson.GetProperty("lastSeen").GetDateTimeOffset();
        Assert.InRange(clock.GetUtcNow() - seen, TimeSpan.Zero, TimeSpan.FromSeconds(60));
        Assert.Equal(clock.GetUtcNow(), seen);
        clock.Advance(TimeSpan.FromSeconds(20));
        cache.ApplyChanged(JsonSerializer.Deserialize<JsonElement>(stream.Changed(new
        {
            t = "registry-changed",
            machine = Machine,
            online = false,
            record = (object?)null,
        }, json)));
        var offline = Assert.Single(reader.Read(cache.Snapshot!.Frames, enforceFreshness: true));
        Assert.False(offline.Online);
        Assert.Equal(seen, offline.LastSeen);
    }

    [Fact]
    public Task A_new_host_process_refreshes_roster_last_seen_after_the_old_one_disconnected() =>
        SlotSwitchRefreshesLastSeen(oldHostDisconnectsFirst: true);

    [Fact]
    public Task A_new_host_process_refreshes_roster_last_seen_while_the_old_one_is_still_connected() =>
        SlotSwitchRefreshesLastSeen(oldHostDisconnectsFirst: false);

    // #6639: a slot switch starts a new host process (new epoch, seq from 1); its first publish on connecting must reach
    // the relay and refresh lastSeen in the relay registry and the host roster, not leave the old process's receipt.
    static async Task SlotSwitchRefreshesLastSeen(bool oldHostDisconnectsFirst)
    {
        const string Account = "account";
        const string Machine = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var clock = new FakeTimeProvider();
        var registry = new SessionRegistry(clock);
        var stream = new RegistryStream(clock);
        var cache = new RelayRegistryCache();
        var reader = new RelayFleetRoster(time: clock);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var (generation, revision) = stream.Capture((g, r) => (g, r));
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [
            JsonSerializer.SerializeToElement(new { t = "registry", generation, revision, known = new object[0] }),
        ]));
        void Announce(object frame) => cache.ApplyChanged(JsonSerializer.Deserialize<JsonElement>(stream.Changed(frame, json)));
        var published = new List<JsonElement>();
        Task Put(JsonElement record, CancellationToken ct)
        {
            Assert.Null(registry.Put(Account, Machine, record));
            published.Add(record.Clone());
            Announce(new { t = "registry-changed", machine = Machine, online = true, record });
            return Task.CompletedTask;
        }
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1)] };

        var old = new FleetPublication(source, Machine, share: true, time: clock);
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(20));
            Assert.True(await old.PollAsync(Put, force: true));
        }
        var oldSeen = clock.GetUtcNow();
        Assert.Equal([1L, 2L, 3L], published.Select(r => r.GetProperty("seq").GetInt64()));
        // The reader caches the old process's entry (epoch, seq 3), so the final read covers replacing it, not a first read.
        var before = Assert.Single(reader.Read(cache.Snapshot!.Frames, enforceFreshness: true));
        Assert.True(before.Online);
        Assert.Equal(oldSeen, before.LastSeen);
        if (oldHostDisconnectsFirst)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.True(registry.Drop(Account, Machine));
            Announce(new { t = "registry-changed", machine = Machine, online = false, record = (object?)null });
            Assert.False(Assert.Single(reader.Read(cache.Snapshot!.Frames, enforceFreshness: true)).Online);
        }

        clock.Advance(TimeSpan.FromSeconds(30));
        var switchedAt = clock.GetUtcNow();
        var fresh = new FleetPublication(source, Machine, share: true, time: clock);
        using var stop = new CancellationTokenSource();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = fresh.RunAsync(async (record, ct) =>
        {
            await Put(record, ct);
            connected.TrySetResult();
        }, new TaskCompletionSource().Task, stop.Token);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        var first = published[^1];
        Assert.Equal(1, first.GetProperty("seq").GetInt64());
        Assert.NotEqual(published[0].GetProperty("epoch").GetString(), first.GetProperty("epoch").GetString());
        var relay = Assert.Single(registry.Read(Account));
        Assert.True(relay.Fresh);
        Assert.Equal(switchedAt, relay.LastSeen);
        var machine = Assert.Single(reader.Read(cache.Snapshot!.Frames, enforceFreshness: true));
        Assert.True(machine.Online);
        Assert.Single(machine.Sessions);
        Assert.NotEqual(oldSeen, machine.LastSeen);
        Assert.Equal(switchedAt, machine.LastSeen);
    }
}

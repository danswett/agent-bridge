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
}

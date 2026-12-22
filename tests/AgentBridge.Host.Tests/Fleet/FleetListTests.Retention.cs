using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class FleetListTests
{
    [WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task Listing_retains_same_account_rows_through_gaps_and_reconnect_without_routing_them()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var account = "account";
        var connection = new LocalFleetRegistryTests.Connection();
        var reader = new RelayFleetRoster(time: clock, currentAccount: () => account);
        reader.AttachRegistry(connection);
        var op = new FleetList(store, reader, clock, new AgentAuditLog(root));
        var caller = Hello(AgentProtocol.ScopeRead);
        await op.HandleAsync(caller, Body("{}"));
        connection.RegistrySnapshot = null;
        connection.Registry();
        await Retained();
        reader.AttachRegistry(null);
        await Retained();
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { RegistrySnapshot = null });
        await Retained();
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(caller, Body("""{"fresh":true}""")));
        var display = await reader.ReadDisplayAsync(default);
        using (RegistryReads.Scope(true)) { Assert.Throws<InvalidOperationException>(() => display.CompleteRead(() => new object())); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadForIdAsync("aaaaaaaaaaaaaaaa", null, default));
        account = "other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(caller, Body("{}")));
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { AccountId = account, RegistrySnapshot = null });
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(caller, Body("{}")));
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { AccountId = account });
        Assert.Single(Assert.Single(await reader.ReadAsync(default)).Sessions);

        async Task Retained()
        {
            var result = JsonSerializer.SerializeToElement(await op.HandleAsync(caller, Body("{}")), Web);
            var row = Assert.Single(result.GetProperty("sessions").EnumerateArray());
            Assert.Equal("idle", row.GetProperty("state").GetString());
            Assert.True(row.GetProperty("stale").GetBoolean());
            Assert.False(row.GetProperty("machineOnline").GetBoolean());
            var machine = Assert.Single(result.GetProperty("machines").EnumerateArray());
            Assert.True(machine.GetProperty("connectionUnavailable").GetBoolean());
            Assert.False(machine.GetProperty("complete").GetBoolean());
        }
    }

    [WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task Restart_restores_only_same_account_display_rows_with_the_original_expiry_and_order()
    {
        var now = DateTimeOffset.Parse("2026-11-30T00:00:00Z");
        var clock = new FakeTimeProvider(now);
        var path = Path.Combine(root, "checkpoint.json");
        var account = "account";
        var original = new RelayFleetRoster(time: clock, currentAccount: () => account, checkpointPath: path);
        var source = new LocalFleetRegistryTests.Connection();
        source.RegistrySnapshot = source.RegistrySnapshot! with
        { Frames = [JsonSerializer.Deserialize<JsonElement>(source.RegistrySnapshot.Frames[0].GetRawText().Replace("\"seq\":1", "\"seq\":2"))] };
        original.AttachRegistry(source);
        await original.FlushCheckpointAsync();
        clock.Advance(TimeSpan.FromHours(23));
        var reader = new RelayFleetRoster(time: clock, currentAccount: () => account, checkpointPath: path);
        var caller = Hello(AgentProtocol.ScopeRead);
        var op = new FleetList(store, reader, clock, new AgentAuditLog(root));
        var result = JsonSerializer.SerializeToElement(await op.HandleAsync(caller, Body("{}")), Web);
        Assert.Single(result.GetProperty("sessions").EnumerateArray());
        var capture = await reader.ReadDisplayAsync(default);
        Assert.False(Assert.Single(capture.Machines).HasRegistryRecord);
        Assert.Equal(2, Assert.Single(capture.Machines).Order!.Value.Seq);
        account = "other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(caller, Body("{}")));
        var other = new RelayFleetRoster(time: clock, currentAccount: () => account, checkpointPath: path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.ReadDisplayAsync(default));
        account = "account";
        clock.Advance(TimeSpan.FromHours(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(caller, Body("{}")));
        Assert.Throws<InvalidOperationException>(() => capture.CompleteRead(() => new object()));
        var expired = new RelayFleetRoster(time: clock, currentAccount: () => account, checkpointPath: path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => expired.ReadDisplayAsync(default));
    }

    sealed class JumpClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public TimeSpan Jump { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Jump;
        public override long GetTimestamp() => base.GetUtcNow().UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    // Copilot review (#9119): restored rows age on the reader's monotonic clock as the retained view does, so a wall-clock jump
    // neither drops a live checkpoint row nor keeps one whose time has elapsed.
    [Fact]
    public async Task Restored_checkpoint_rows_expire_on_elapsed_time_not_wall_time()
    {
        var clock = new JumpClock(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var path = Path.Combine(root, "checkpoint.json");
        var original = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path);
        original.AttachRegistry(new LocalFleetRegistryTests.Connection());
        await original.FlushCheckpointAsync();
        clock.Advance(TimeSpan.FromHours(23));
        var reader = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path);
        Assert.Single(reader.Restored("account"));
        clock.Jump = TimeSpan.FromHours(2);
        Assert.Single(reader.Restored("account"));
        clock.Jump = TimeSpan.FromHours(-2);
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Empty(reader.Restored("account"));
    }

    [Fact]
    public async Task Restarted_reader_does_not_promote_a_replayed_lower_order_baseline()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var path = Path.Combine(root, "checkpoint.json");
        var source = new LocalFleetRegistryTests.Connection();
        source.RegistrySnapshot = source.RegistrySnapshot! with
        { Frames = [JsonSerializer.Deserialize<JsonElement>(source.RegistrySnapshot.Frames[0].GetRawText().Replace("\"seq\":1", "\"seq\":2"))] };
        var original = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path);
        original.AttachRegistry(source);
        await original.FlushCheckpointAsync();
        var reader = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path);
        var replay = new LocalFleetRegistryTests.Connection();
        reader.AttachRegistry(replay);
        var stale = Assert.Single(await reader.ReadAsync(default));
        Assert.False(stale.Online);
        Assert.False(stale.HasRegistryRecord);
        Assert.False(stale.ConnectionUnavailable);
        Assert.Equal(2, stale.Order!.Value.Seq);
        replay.RegistrySnapshot = source.RegistrySnapshot;
        replay.Registry();
        Assert.True(Assert.Single(await reader.ReadAsync(default)).HasRegistryRecord);
        await reader.FlushCheckpointAsync();
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Restart_keeps_relay_rehydration_and_rows_above_64_sessions(bool large)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var path = Path.Combine(root, "checkpoint.json");
        var source = new LocalFleetRegistryTests.Connection();
        var frame = System.Text.Json.Nodes.JsonNode.Parse(source.RegistrySnapshot!.Frames[0].GetRawText())!;
        var sessions = frame["record"]!["sessions"]!.AsArray();
        for (var i = 1; large && i <= 64; i++) { sessions.Add(System.Text.Json.Nodes.JsonNode.Parse(sessions[0]!.ToJsonString().Replace("aaaaaaaaaaaaaaaa", $"{i:x16}"))); }
        if (!large) { frame["stale"] = true; frame["record"]!["seq"] = 50; }
        source.RegistrySnapshot = source.RegistrySnapshot with { Frames = [JsonSerializer.SerializeToElement(frame)] };
        var original = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path);
        original.AttachRegistry(source);
        await original.FlushCheckpointAsync();
        var reader = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path);
        Assert.Equal(large ? 65 : 1, Assert.Single((await reader.ReadDisplayAsync(default)).Machines).Sessions.Count);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection());
        Assert.True(Assert.Single(await reader.ReadAsync(default)).HasRegistryRecord);
        await reader.FlushCheckpointAsync();
    }

    [Theory, InlineData("json"), InlineData("future"), InlineData("size")]
    public async Task A_completed_empty_baseline_replaces_retention_and_checkpoint_failures_are_explicit(string invalid)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var path = Path.Combine(root, "checkpoint.json");
        var logs = new List<string>();
        var connection = new LocalFleetRegistryTests.Connection();
        var reader = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path, log: logs.Add);
        reader.AttachRegistry(connection);
        connection.RegistrySnapshot = new("fedcba9876543210", 0, []);
        connection.Snapshot = new([], []);
        connection.Registry();
        Assert.Empty(await reader.ReadAsync(default));
        reader.AttachRegistry(null);
        await reader.FlushCheckpointAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadDisplayAsync(default));
        var restarted = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ReadDisplayAsync(default));
        var checkpoint = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        checkpoint["CapturedAt"] = clock.GetUtcNow().AddDays(1);
        File.WriteAllText(path, invalid == "json" ? "{broken" : invalid == "size" ? new string(' ', 8 * 1024 * 1024 + 1) : checkpoint.ToJsonString());
        var broken = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path, log: logs.Add);
        await Assert.ThrowsAsync<InvalidOperationException>(() => broken.ReadDisplayAsync(default));
        Assert.Contains("fleet reader checkpoint: read failed", logs);
        var blocked = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: root, log: logs.Add);
        blocked.AttachRegistry(new LocalFleetRegistryTests.Connection());
        Assert.Single(await blocked.ReadAsync(default));
        await blocked.FlushCheckpointAsync();
        Assert.Contains("fleet reader checkpoint: write failed", logs);
    }

    [WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task Messaging_listing_retains_display_rows_but_kill_and_completion_fences_still_apply()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var gate = new object();
        var reader = new RelayFleetRoster(time: clock, accountGate: gate, currentAccount: () => "account");
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection());
        reader.AttachRegistry(null);
        var mode = new RetentionMode();
        var lite = new LiteFleetRoster(reader.CaptureMessagingConnection, mode, () => "account", gate, displayRoster: reader);
        Assert.Single((await lite.ReadDisplayAsync(default)).Machines);
        var reconnect = await Assert.ThrowsAsync<LiteFleetRoster.ReconnectPending>(() => lite.ReadForIdAsync("aaaaaaaaaaaaaaaa", null, default));
        Assert.StartsWith("refused: notConnected:", reconnect.Message);
        var captured = await lite.ReadDisplayAsync(default);
        mode.On = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => lite.ReadDisplayAsync(default));
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
    }

    sealed class RetentionMode : ILiteMode
    {
        public bool On { get; set; } = true;
        public long KillEpoch => 0;
        public void TurnOff(string why) => On = false;
        public void RaiseEpoch(long epoch) { }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Reconnect_baseline_omissions_remove_retained_rows_even_if_presence_still_lists_the_host(bool restart)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var path = Path.Combine(root, "checkpoint.json");
        var reader = new RelayFleetRoster(time: clock, currentAccount: () => "account", checkpointPath: path);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection());
        await reader.FlushCheckpointAsync();
        if (restart) { reader = new(time: clock, currentAccount: () => "account", checkpointPath: path); }
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { RegistrySnapshot = new("fedcba9876543210", 0, []) });
        Assert.Empty(await reader.ReadAsync(default));
        reader.AttachRegistry(null);
        await reader.FlushCheckpointAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadDisplayAsync(default));
    }

    // #6577: right after a host restart, a session known before it is found as its last-known row, marked stale and never
    // routable, rather than refused as an outage; an unknown ID or another account's history still refuses; fresh data then
    // answers with the live row.
    [WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task A_restarted_host_finds_a_known_session_as_its_stale_last_known_row_until_fresh_data_arrives()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var path = Path.Combine(root, "checkpoint.json");
        var account = "account";
        var original = new RelayFleetRoster(time: clock, currentAccount: () => account, checkpointPath: path);
        original.AttachRegistry(new LocalFleetRegistryTests.Connection());
        await original.FlushCheckpointAsync();
        var gate = new object();
        var reader = new RelayFleetRoster(time: clock, accountGate: gate, currentAccount: () => account, checkpointPath: path);
        var connection = new LocalFleetRegistryTests.Connection { RegistrySnapshot = null };
        reader.AttachRegistry(connection);
        // As the host wires it (Program.cs): lookups route through the Lite roster, which pins the signed-in account before reading.
        var lite = new LiteFleetRoster(reader.CaptureMessagingConnection, new RetentionMode(), () => account, gate, displayRoster: reader);
        var op = new FleetList(store, reader, clock, new AgentAuditLog(root), messagingRoster: lite) { LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { } };
        var caller = Hello(AgentProtocol.ScopeRead);
        async Task<JsonElement> Find(string id) => JsonSerializer.SerializeToElement(await op.FindAsync(caller, Body($$"""{"sessionId":"{{id}}"}""")), Web);
        var held = await Find("aaaaaaaaaaaaaaaa");
        Assert.Equal("stale", held.GetProperty("result").GetString());
        Assert.Equal("account", held.GetProperty("fleetScope").GetString());
        Assert.Equal("agent_bridge_aaaaaaaaaaaaaaaa", held.GetProperty("session").GetProperty("node").GetString());
        Assert.False(held.GetProperty("session").GetProperty("online").GetBoolean());
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            Assert.Equal(5, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", "aaaaaaaaaaaaaaaa"], output, error, "fixture-token",
                (verb, _) => Task.FromResult(verb == FleetList.FindOp ? held : Body("{}"))));
            Assert.Contains("is stale", error.ToString());
        }
        Assert.Equal("refused: " + FleetLookupOutcome.LookupUnavailable,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Find("bbbbbbbbbbbbbbbb"))).Message);
        account = "other";
        Assert.DoesNotContain("stale", (await Assert.ThrowsAnyAsync<Exception>(() => Find("aaaaaaaaaaaaaaaa"))).Message);
        account = "account";
        connection.RegistrySnapshot = new LocalFleetRegistryTests.Connection().RegistrySnapshot;
        connection.Registry();
        // Fresh data answers from the live row, own-account trusted as the host's Lite roster reads it.
        var live = await Find("aaaaaaaaaaaaaaaa");
        Assert.Equal("found", live.GetProperty("result").GetString());
        Assert.True(live.GetProperty("session").GetProperty("online").GetBoolean());
    }
}

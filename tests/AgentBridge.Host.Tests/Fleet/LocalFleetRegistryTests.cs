using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Relay;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public sealed class LocalFleetRegistryTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-30T00:00:00Z");
    static JsonElement Frame(long seq = 1) => JsonSerializer.SerializeToElement(new
    {
        machine = "M", online = true, record = new { epoch = "0123456789abcdef", seq, at = Now,
            sessions = new[] { new { node = "agent_bridge_aaaaaaaaaaaaaaaa", name = "session", state = "idle", since = Now } } },
    });
    internal sealed class Connection : ILocalFleetRegistry
    {
        public string AccountId { get; init; } = "account";
        public RelayRegistrySnapshot? RegistrySnapshot { get; set; } = new("0123456789abcdef", 1, [Frame()]);
        public PresenceSnapshot Snapshot { get; set; } = new([new("M", "machine", "host", Now)], []);
        public string? RegistryStreamError { get; set; } = "not-ready";
        public event Action? RegistryChanged;
        public event Action<IReadOnlyList<PresenceEntry>>? PresenceChanged;
        public void Registry() => RegistryChanged?.Invoke();
        public void Presence() => PresenceChanged?.Invoke(Snapshot.Presence);
        public void Presence(PresenceSnapshot snapshot) { Snapshot = snapshot; Presence(); }
    }

    [Fact]
    public async Task Cached_recovery_without_presence_is_display_only_and_confirmation_replaces_its_old_order()
    {
        var cache = new RelayRegistryCache();
        const string Generation = "0123456789abcdef";
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 0, part = 1, of = 1,
                machine = "M", online = true, stale = true, record = Frame(50).GetProperty("record") }),
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 0, known = new object[0] })]));
        var connection = new Connection { RegistrySnapshot = cache.Snapshot, Snapshot = new([], []) };
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        var recovered = Assert.Single(await reader.ReadAsync(default));
        Assert.Single(recovered.Sessions);
        Assert.True(recovered.Rehydrated);
        Assert.False(recovered.Online);
        Assert.False(recovered.HasRegistryRecord);
        Assert.False(recovered.Verified);
        Assert.Null(recovered.MessagingTrust);
        Assert.Null(recovered.Launch);
        Assert.Null(recovered.HealthReader);
        var completed = await reader.ReadForIdAsync("agent_bridge_aaaaaaaaaaaaaaaa", null, default);
        // A recovered row for the ID on an offline machine is a typed targetUnreachable (#6405), not a registry outage.
        Assert.Contains("refused: " + FleetLookupOutcome.TargetUnreachable, JsonSerializer.Serialize(FleetList.Find(completed, "agent_bridge_aaaaaaaaaaaaaaaa", null)));
        cache.ApplyChanged(JsonSerializer.SerializeToElement(new { t = "registry-changed", generation = Generation, revision = 1,
            machine = "M", online = true, record = Frame().GetProperty("record") }));
        connection.RegistrySnapshot = cache.Snapshot;
        connection.Snapshot = new([new("M", "machine", "host", Now)], []);
        connection.Registry();
        var confirmed = Assert.Single(await reader.ReadAsync(default));
        Assert.False(confirmed.Rehydrated);
        Assert.True(confirmed.Online);
        Assert.True(confirmed.HasRegistryRecord);
        Assert.Equal(1, confirmed.Order!.Value.Seq);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Relay_restart_preserves_recovered_sessions_as_non_actionable_until_the_host_confirms()
    {
        var store = new MemoryRosterStore();
        var key = P256KeyPair.Generate();
        JsonNode record = JsonSerializer.SerializeToNode(Frame(50).GetProperty("record"))!;
        string machine;
        await using (var relay = await TestRelay.StartAsync(o =>
        { o.Roster.RegistryStore = store; o.Roster.FlushEvery = TimeSpan.FromHours(1); }))
        {
            var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "desk", "host", key);
            machine = host.Id;
            record["v"] = 1; record["machine"] = machine; record["truncated"] = false;
            record["sessions"]![0]!["id"] = "aaaaaaaaaaaaaaaa";
            await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(record));
            await relay.App.Services.GetRequiredService<RegistrySnapshot>().FlushAsync(default);
        }
        await using var again = await TestRelay.StartAsync(o => o.Roster.RegistryStore = store);
        var phone = await again.ConnectAsync(again.TokenFor(1, "octo"), "phone", "pwa");
        phone.Relay.StartRegistryStream();
        await Wait.UntilAsync(() => phone.Relay.RegistrySnapshot is not null, "recovered baseline");
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now.AddMinutes(2)));
        reader.Attach(phone.Relay);
        var recovered = Assert.Single(await reader.ReadAsync(default));
        Assert.Single(recovered.Sessions);
        Assert.False(recovered.Online);
        Assert.False(recovered.HasRegistryRecord);
        Assert.False(recovered.Verified);
        var back = await again.ConnectAsync(again.TokenFor(1, "octo"), "desk", "host", key);
        record["seq"] = 1; record["at"] = Now.AddMinutes(2);
        await back.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(record));
        await Wait.UntilAsync(() => phone.Relay.RegistrySnapshot!.Frames.Any(f =>
            f.TryGetProperty("record", out var r) && r.ValueKind == JsonValueKind.Object && r.GetProperty("seq").GetInt64() == 1), "host confirmation");
        // The registry snapshot shows the confirming record before the roster's change callback publishes it, so read until
        // the roster does (a loaded CI runner read the previous, recovered view); a broken publication still fails below.
        var confirmed = Assert.Single(await reader.ReadAsync(default));
        for (var deadline = DateTime.UtcNow.AddSeconds(10); !(confirmed.Online && confirmed.HasRegistryRecord && confirmed.Order?.Seq == 1) && DateTime.UtcNow < deadline;)
        {
            await Task.Delay(20);
            confirmed = Assert.Single(await reader.ReadAsync(default));
        }
        Assert.Single(confirmed.Sessions);
        Assert.True(confirmed.Online);
        Assert.True(confirmed.HasRegistryRecord);
        Assert.Equal(1, confirmed.Order!.Value.Seq);
    }

    // The Fleet page, from the roster only (owner, Dec 15): a host in presence whose signed record is not in yet is connecting, and an
    // offline host says how it starts.
    [Fact]
    public async Task The_fleet_list_says_which_machine_is_still_connecting_and_how_an_offline_one_starts()
    {
        var connection = new Connection
        {
            Snapshot = new([new("M", "machine", "host", Now), new("N", "new", "host", Now)], [new KnownMachine("O", "laptop", "host", Now.AddHours(-1), StartModes.Logon)]),
        };
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);

        var machines = FleetList.ProjectMachines(await reader.ReadAsync(default), Now).ToDictionary(m => m.Machine);
        Assert.Equal(("online", (bool?)null, (string?)null), (machines["M"].State, machines["M"].Connecting, machines["M"].Start));
        Assert.Equal(("online", (bool?)true), (machines["N"].State, machines["N"].Connecting));
        Assert.Equal(("offline", (bool?)null, StartModes.Logon), (machines["O"].State, machines["O"].Connecting, machines["O"].Start));
        var json = JsonSerializer.Serialize(machines["O"], AgentBridge.Protocol.ProtocolJson.Options);
        Assert.Contains("\"start\":\"logon\"", json);
        Assert.DoesNotContain("connecting", json);
    }

    // A machine with cached history keeps both: back in presence before its record, it is connecting; gone, it says how it starts.
    [Fact]
    public async Task A_machine_with_cached_history_still_says_connecting_and_its_start_mode()
    {
        var connection = new Connection();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        Assert.True(Assert.Single(await reader.ReadAsync(default)).HasRegistryRecord);

        connection.RegistrySnapshot = new("0123456789abcdef", 2, [JsonSerializer.SerializeToElement(new { machine = "M", online = false, lastSeen = Now })]);
        connection.Presence(new([], [new KnownMachine("M", "machine", "host", Now, StartModes.Boot)]));
        connection.Registry();
        var gone = Assert.Single(FleetList.ProjectMachines(await reader.ReadAsync(default), Now));
        Assert.Equal(("offline", StartModes.Boot, (bool?)null), (gone.State, gone.Start, gone.Connecting));

        connection.Presence(new([new("M", "machine", "host", Now)], []));
        var back = Assert.Single(FleetList.ProjectMachines(await reader.ReadAsync(default), Now));
        Assert.Equal(((bool?)true, (string?)null), (back.Connecting, back.Start));

        // Shown from retained history while the registry is unavailable: presence then is history, not connecting.
        connection.RegistrySnapshot = new("0123456789abcdef", 3, [Frame(3)]);
        connection.Registry();
        Assert.True(Assert.Single(await reader.ReadAsync(default)).HasRegistryRecord);
        connection.RegistrySnapshot = null;
        connection.Registry();
        var retained = Assert.Single(FleetList.ProjectMachines((await reader.ReadDisplayAsync(default)).Machines, Now));
        Assert.Equal(((bool?)true, (bool?)null), (retained.ConnectionUnavailable, retained.Connecting));
    }

    [Fact]
    public async Task Malformed_metadata_in_baseline_notifications_clears_publication_without_escaping_the_callback() =>
        await MalformedMetadata(delta: false);

    [Fact]
    public async Task Malformed_metadata_in_delta_notifications_clears_publication_without_escaping_the_callback() =>
        await MalformedMetadata(delta: true);

    [Theory, InlineData(false), InlineData(true)]
    public async Task Duplicate_presence_ids_refuse_publication_without_escaping_the_callback(bool known)
    {
        var connection = new Connection();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        var captured = await reader.ReadScopedAsync(default);
        var duplicate = known
            ? new PresenceSnapshot([], [new("M", "first", "host", Now), new("M", "second", "host", Now)])
            : new PresenceSnapshot([new("M", "first", "host", Now), new("M", "second", "host", Now)], []);

        Assert.Null(Record.Exception(() => connection.Presence(duplicate)));
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
        Assert.Equal("refused: local fleet registry unavailable: invalid registry publication", refusal.Message);
        // Battery B8: a fresh read does not publish the same failing input again, nor wake a fleet.find wait for it.
        var waiting = reader.Changed;
        using (RegistryReads.Scope(true)) { await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default)); }
        Assert.False(waiting.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
        connection.Presence(new([new("M", "recovered", "host", Now)], []));
        Assert.Equal("recovered", Assert.Single(await reader.ReadAsync(default)).Name);
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
    }

    [Fact]
    public async Task An_unsupported_relay_explains_the_required_relay_first_deployment()
    {
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(new Connection { RegistrySnapshot = null, RegistryStreamError = "unsupported" });

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
        Assert.StartsWith("refused: local fleet registry unavailable: unsupported", refusal.Message);
        Assert.Contains("registryStreamV1", refusal.Message);
        Assert.Contains("deploy a compatible relay", refusal.Message);
    }

    static async Task MalformedMetadata(bool delta)
    {
        const string Generation = "0123456789abcdef";
        var connection = new Connection();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        Assert.Single(Assert.Single(await reader.ReadAsync(default)).Sessions);
        var cache = new RelayRegistryCache();
        void Baseline(JsonElement record) => Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 0, part = 1, of = 1, machine = "M", online = true, record }),
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 0, known = new object[0] })]));
        var bad = JsonSerializer.SerializeToNode(Frame(2).GetProperty("record"))!;
        bad["sessions"]![0]!["metadata"] = JsonNode.Parse(RegistryRoleMetadataTests.Metadata.Replace("untrusted", "verified"));
        if (delta)
        {
            Baseline(Frame().GetProperty("record"));
            cache.ApplyChanged(JsonSerializer.SerializeToElement(new { t = "registry-changed", generation = Generation, revision = 1, machine = "M", online = true, record = bad }));
        }
        else { Baseline(JsonSerializer.SerializeToElement(bad)); }
        connection.RegistrySnapshot = cache.Snapshot;
        Assert.Null(Record.Exception(connection.Registry));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
        Assert.Equal("refused: local fleet registry unavailable: invalid metadata observation", error.Message);
        connection.RegistrySnapshot = new(Generation, 2, [Frame(3)]);
        connection.Registry();
        Assert.Single(Assert.Single(await reader.ReadAsync(default)).Sessions);
    }

    [Fact]
    public async Task Repeated_reads_use_local_publication_and_delta_presence_and_forget_update_the_next_result()
    {
        var connection = new Connection();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        var first = await reader.ReadAsync(default);
        Assert.Equal("machine", Assert.Single(first).Name);
        using (RegistryReads.Scope(true)) { Assert.Equal(first, await reader.ReadAsync(default)); }
        connection.RegistrySnapshot = new("0123456789abcdef", 2, [Frame(2)]);
        // Battery B8: a read that needs the current publication publishes the stream it finds ahead, before its change event.
        using (RegistryReads.Scope(true)) { Assert.Equal(2, Assert.Single(await reader.ReadAsync(default)).Order!.Value.Seq); }
        Assert.Equal(0, reader.ReadMetrics.Snapshot.Misses);
        connection.Registry();
        Assert.Equal(2, Assert.Single(await reader.ReadAsync(default)).Order!.Value.Seq);
        connection.Presence(new([], [new("M", "renamed", "host", Now)]));
        var offline = Assert.Single(await reader.ReadAsync(default));
        Assert.False(offline.Online);
        Assert.Equal("renamed", offline.Name);
        Assert.Single(offline.Sessions);
        connection.RegistrySnapshot = new("0123456789abcdef", 3, []);
        connection.Registry();
        Assert.Empty(await reader.ReadAsync(default));
        connection.Presence(new([], []));
        connection.Presence(new([], [new("M", "new-known", "host", Now)]));
        Assert.Empty(Assert.Single(await reader.ReadAsync(default)).Sessions);
    }

    [Fact]
    public async Task Known_only_hosts_join_rename_and_leave_without_a_registry_delta()
    {
        var connection = new Connection { RegistrySnapshot = new("0123456789abcdef", 0, []) };
        var reader = new RelayFleetRoster();
        reader.AttachRegistry(connection);
        Assert.True(Assert.Single(await reader.ReadAsync(default)).Online);
        connection.Presence(new([], [new("M", "offline-name", "host", Now)]));
        Assert.Equal("offline-name", Assert.Single(await reader.ReadAsync(default)).Name);
        connection.Presence(new([], []));
        Assert.Empty(await reader.ReadAsync(default));
    }

    [Fact]
    public async Task Gap_disconnect_and_account_switch_fence_snapshots_and_late_old_callbacks()
    {
        var connection = new Connection();
        var account = "account";
        AgentBridge.Roster.RosterVerifier? membership = null;
        var reader = new RelayFleetRoster(() => membership, time: new FakeTimeProvider(Now), currentAccount: () => account);
        reader.AttachRegistry(connection);
        var captured = await reader.ReadScopedAsync(default);
        var world = new World();
        world.Genesis("P");
        membership = new(world.AccountId, world.GenerationId, () => world.Now);
        world.Feed(membership, "G");
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
        membership = null;
        account = "other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
        account = "account";
        connection.RegistrySnapshot = null;
        connection.Registry();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
        reader.AttachRegistry(new Connection { AccountId = account, RegistrySnapshot = new("fedcba9876543210", 0, []), Snapshot = new([], []) });
        connection.RegistrySnapshot = new("0123456789abcdef", 5, [Frame()]);
        connection.Registry();
        Assert.Empty((await reader.ReadScopedAsync(default)).Machines);
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
        reader.Attach(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Captured_nonfresh_view_stays_fenced_after_gap_rebaseline_removes_a_machine(bool newGeneration)
    {
        var connection = new Connection();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        using var ordinary = RegistryReads.Scope(false);
        var captured = await reader.ReadScopedAsync(default);
        connection.RegistrySnapshot = null;
        connection.Registry();
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
        connection.RegistrySnapshot = new(newGeneration ? "fedcba9876543210" : "0123456789abcdef", 2, []);
        connection.Registry();

        var completed = false;
        var refusal = Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => completed = true));
        Assert.StartsWith("refused:", refusal.Message);
        Assert.False(completed);
        var recovered = await reader.ReadScopedAsync(default);
        Assert.Same(recovered.Machines, recovered.CompleteRead(() => recovered.Machines));
        Assert.Empty(recovered.Machines);
        Assert.Equal(1, Assert.Single(captured.Machines).Order!.Value.Seq);
    }

    [Fact]
    public async Task Publication_refusal_does_not_allow_an_old_capture_to_complete_after_repair()
    {
        var connection = new Connection();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        using var ordinary = RegistryReads.Scope(false);
        var captured = await reader.ReadScopedAsync(default);
        connection.RegistrySnapshot = new("0123456789abcdef", 2,
            [JsonSerializer.SerializeToElement(new { machine = "M", online = "malformed", record = new { sessions = Array.Empty<object>() } })]);
        connection.Registry();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadScopedAsync(default));
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
        connection.RegistrySnapshot = new("0123456789abcdef", 3, [Frame(3)]);
        connection.Registry();

        var completed = false;
        var refusal = Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => completed = true));
        Assert.StartsWith("refused:", refusal.Message);
        Assert.False(completed);
        var recovered = await reader.ReadScopedAsync(default);
        Assert.Same(recovered.Machines, recovered.CompleteRead(() => recovered.Machines));
        Assert.Equal(3, Assert.Single(recovered.Machines).Order!.Value.Seq);
    }

    [Fact]
    public async Task Malformed_peer_start_invalidates_the_view_without_faulting_the_registry_callback()
    {
        var connection = new Connection();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        var captured = await reader.ReadScopedAsync(default);
        var malformed = JsonSerializer.Deserialize<JsonElement>(Frame(2).GetRawText()
            .Replace("\"state\":\"idle\"", "\"state\":\"idle\",\"startedAt\":42", StringComparison.Ordinal));
        connection.RegistrySnapshot = new("0123456789abcdef", 2, [malformed]);

        connection.Registry();

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
        Assert.Contains("invalid session evidence", refusal.Message);
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
        connection.RegistrySnapshot = new("0123456789abcdef", 3, [Frame(3)]);
        connection.Registry();
        Assert.Single((await reader.ReadAsync(default)).Single().Sessions);
        Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
    }

    [Fact]
    public async Task Uninterrupted_nonfresh_capture_survives_normal_delta_and_presence_changes()
    {
        var connection = new Connection();
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        using var ordinary = RegistryReads.Scope(false);
        var captured = await reader.ReadScopedAsync(default);
        connection.RegistrySnapshot = new("0123456789abcdef", 2, [Frame(2)]);
        connection.Registry();
        connection.Presence(new([], [new("M", "offline-name", "host", Now)]));

        Assert.Same(captured.Machines, captured.CompleteRead(() => captured.Machines));
        var old = Assert.Single(captured.Machines);
        Assert.True(old.Online);
        Assert.Equal("machine", old.Name);
        Assert.Equal(1, old.Order!.Value.Seq);
        var latest = await reader.ReadScopedAsync(default);
        Assert.False(Assert.Single(latest.Machines).Online);
        Assert.Equal("offline-name", Assert.Single(latest.Machines).Name);
        Assert.Equal(2, Assert.Single(latest.Machines).Order!.Value.Seq);
        using (RegistryReads.Scope(true))
        {
            Assert.Throws<InvalidOperationException>(() => captured.CompleteRead(() => new object()));
        }
    }

    [Fact]
    public async Task Local_projection_expires_liveness_and_history_without_queries_rebuilding_the_cache()
    {
        var time = new FakeTimeProvider(Now);
        var reader = new RelayFleetRoster(time: time);
        reader.AttachRegistry(new Connection());
        time.Advance(TimeSpan.FromSeconds(61));
        var stale = Assert.Single(await reader.ReadAsync(default));
        Assert.False(stale.Online);
        Assert.Single(stale.Sessions);
        var late = new RelayFleetRoster(time: time);
        late.AttachRegistry(new Connection());
        Assert.Empty(Assert.Single(await late.ReadAsync(default)).Sessions);
        time.Advance(TimeSpan.FromHours(24));
        Assert.Empty(Assert.Single(await reader.ReadAsync(default)).Sessions);
    }

    [Fact]
    public async Task Readers_do_not_wait_on_a_writer_holding_the_registry_parse_cache_lock()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = 0;
        var reader = new RelayFleetRoster(() =>
        {
            if (Interlocked.Exchange(ref block, 0) == 1) { entered.SetResult(); release.Wait(); }
            return null;
        }, new FakeTimeProvider(Now));
        var connection = new Connection();
        reader.AttachRegistry(connection);
        block = 1;
        // A blocked writer must not consume the pool worker needed to resume the reader.
        var writer = Task.Factory.StartNew(reader.Refresh, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var reading = Task.Factory.StartNew(() => reader.ReadAsync(default), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            Assert.Single(await reading.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally { release.Set(); await writer; }
    }
}

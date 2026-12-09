using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class RosterAppUpdateTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 8, 8, 0, 0, TimeSpan.Zero);
    readonly FakeTimeProvider time = new(Start);
    readonly World world = new();
    readonly RosterVerifier roster;
    readonly UpdateService updates;
    readonly Chan app = new();
    JsonElement sent;

    public RosterAppUpdateTests()
    {
        world.Genesis("P"); world.AddHostV2("H", "P", "H", "G");
        roster = new(world.AccountId, world.GenerationId, () => world.Now) { AcceptHostSign = true };
        Assert.All(world.Feed(roster, "G", "H"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
        updates = new("0.1.123", time: time);
    }

    FleetPublication Publisher() => new(new FleetPublisherTests.Source(), world.Id("H"), true, time: time,
        health: updates.RosterHealth, sign: record => FleetRecordSigning.Sign(record, World.Keys("H").Sign.Sign));
    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, world.Id("H"), out _, out _, out _));
        sent = record.Clone(); return Task.CompletedTask;
    }
    JsonElement Frame(bool online = true) => JsonSerializer.SerializeToElement(new
    { machine = world.Id("H"), online, lastSeen = time.GetUtcNow(), record = online ? sent : (JsonElement?)null }, ProtocolJson.Options);
    JsonElement List(RelayFleetRoster reader, JsonElement frame) =>
        JsonSerializer.SerializeToElement(FleetList.Pack("test", reader.Read([frame]), false, time.GetUtcNow())[0], ProtocolJson.Options);
    void Report(UpdatePhase phase = UpdatePhase.Idle, bool downloaded = false, UpdateOutcome? outcome = null, string current = "0.1.122") =>
        updates.Report(app, new UpdateReport(new UpdateState
        {
            Current = current, Available = "0.1.124", Downloaded = downloaded, Phase = phase,
            Last = outcome is { } result ? new() { Outcome = result, At = Start, Code = "checksum", Step = "download", Reason = "private path" } : null,
        }));

    [Theory, InlineData(UpdatePhase.Idle, false, null, "idle"), InlineData(UpdatePhase.Idle, true, null, "staged")]
    [InlineData(UpdatePhase.Installing, true, UpdateOutcome.Failed, "installing"), InlineData(UpdatePhase.Idle, true, UpdateOutcome.Failed, "failed")]
    [InlineData(UpdatePhase.Downloading, false, UpdateOutcome.Failed, "idle"), InlineData(UpdatePhase.Checking, false, UpdateOutcome.Updated, "idle")]
    [InlineData(UpdatePhase.Waiting, true, null, "staged"), InlineData(UpdatePhase.Idle, false, UpdateOutcome.Refused, "failed")]
    [InlineData(UpdatePhase.Idle, false, UpdateOutcome.Updated, "updated")]
    public void App_facts_come_from_the_report_not_the_host_version_or_available_offer(
        UpdatePhase phase, bool downloaded, UpdateOutcome? outcome, string state)
    {
        Report(phase, downloaded, outcome);
        var facts = JsonSerializer.SerializeToElement(updates.RosterHealth(Start), ProtocolJson.Options).GetProperty("appUpdate");
        Assert.Equal("0.1.122", facts.GetProperty("version").GetString());
        Assert.Equal(state, facts.GetProperty("state").GetString());
        Assert.Equal(Start, facts.GetProperty("at").GetDateTimeOffset());
        Assert.Equal(downloaded, facts.TryGetProperty("stagedVersion", out var staged));
        if (downloaded) { Assert.Equal("0.1.124", staged.GetString()); }
        Assert.Equal(state == "failed", facts.TryGetProperty("code", out var code));
        if (state == "failed") { Assert.Equal("checksum", code.GetString()); Assert.Equal("download", facts.GetProperty("step").GetString()); }
        Assert.DoesNotContain("private", facts.GetRawText());
    }

    [Fact]
    public async Task Signed_app_facts_refresh_after_updates_and_survive_offline_in_cli_json()
    {
        var publication = Publisher();
        Report(downloaded: true);
        await publication.PollAsync(Put, relaySupportsHealth: true, relaySupportsAppUpdate: true);
        var reader = new RelayFleetRoster(() => roster, time);
        Assert.Equal("staged", List(reader, Frame()).GetProperty("machines")[0].GetProperty("appUpdate").GetProperty("state").GetString());
        time.Advance(TimeSpan.FromSeconds(1));
        Report(UpdatePhase.Installing, downloaded: true);
        Assert.True(await publication.PollAsync(Put, relaySupportsHealth: true, relaySupportsAppUpdate: true));
        Assert.Equal("installing", sent.GetProperty("health").GetProperty("appUpdate").GetProperty("state").GetString());
        Report(outcome: UpdateOutcome.Updated, current: "0.1.123");
        Assert.True(await publication.PollAsync(Put, relaySupportsHealth: true, relaySupportsAppUpdate: true));
        var fresh = List(reader, Frame());
        Assert.Equal("updated", fresh.GetProperty("machines")[0].GetProperty("appUpdate").GetProperty("state").GetString());
        time.Advance(TimeSpan.FromMinutes(2));
        var offline = List(reader, Frame(false));
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(0, await FleetListCommands.ExecuteAsync(["fleet", "list", "--json"], output, error, "fixture",
            (op, _) => Task.FromResult(op == FleetList.Op ? offline : JsonSerializer.SerializeToElement(new { }))));
        var machine = JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("machine");
        Assert.Equal("offline", machine.GetProperty("state").GetString());
        Assert.Equal(time.GetUtcNow(), machine.GetProperty("lastSeen").GetDateTimeOffset());
        var facts = machine.GetProperty("appUpdate");
        Assert.Equal("0.1.123", facts.GetProperty("version").GetString());
        Assert.Equal("updated", facts.GetProperty("state").GetString());
        Assert.Equal(Start.AddSeconds(1), facts.GetProperty("at").GetDateTimeOffset());
        Assert.False(facts.TryGetProperty("stagedVersion", out _));
        Assert.Empty(error.ToString());
    }

    [Theory, InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    public async Task App_update_and_keep_awake_negotiate_independently(bool appUpdate, bool keepAwake)
    {
        Report(downloaded: true);
        var publication = new FleetPublication(new FleetPublisherTests.Source(), world.Id("H"), true, time: time,
            health: now => updates.RosterHealth(now) with { DevBoxKeepAwake = new("may-hibernate", now) });
        await publication.PollAsync(Put, relaySupportsHealth: true, relaySupportsAppUpdate: appUpdate, relaySupportsDevBoxKeepAwake: keepAwake);
        var health = sent.GetProperty("health");
        Assert.Equal(appUpdate, health.TryGetProperty("appUpdate", out _));
        Assert.Equal(keepAwake, health.TryGetProperty("devBoxKeepAwake", out _));
        var read = Assert.IsType<MachineHealth>(MachineHealth.Read(health));
        Assert.Equal(appUpdate, read.AppUpdate is not null);
        Assert.Equal(keepAwake, read.DevBoxKeepAwake is not null);
    }

    [Fact]
    public async Task Old_hosts_and_unverified_facts_are_unknown_without_breaking_the_list()
    {
        await Publisher().PollAsync(Put, relaySupportsHealth: true, relaySupportsAppUpdate: true);
        var machines = List(new(() => roster, time), Frame()).GetProperty("machines");
        Assert.Equal("unknown", machines[0].GetProperty("appUpdate").GetProperty("state").GetString());
        Report(downloaded: true);
        await Publisher().PollAsync(Put, relaySupportsHealth: true, relaySupportsAppUpdate: true);
        Assert.Equal("unknown", List(new(time: time), Frame()).GetProperty("machines")[0].GetProperty("appUpdate").GetProperty("state").GetString());
        sent = JsonSerializer.Deserialize<JsonElement>(sent.GetRawText().Replace("0.1.123", "0.1.999", StringComparison.Ordinal));
        Assert.Equal("unknown", List(new(() => roster, time), Frame()).GetProperty("machines")[0].GetProperty("appUpdate").GetProperty("state").GetString());
    }

    [Theory, InlineData(false, true, true), InlineData(true, false, true), InlineData(true, true, false)]
    public async Task App_update_requires_sharing_and_both_relay_capabilities_without_losing_legacy_health(bool share, bool health, bool facts)
    {
        Report(downloaded: true);
        var publication = new FleetPublication(new FleetPublisherTests.Source(), world.Id("H"), share, time: time, health: updates.RosterHealth);
        await publication.PollAsync(Put, relaySupportsHealth: health, relaySupportsAppUpdate: facts);
        Assert.False(sent.TryGetProperty("health", out var h) && h.TryGetProperty("appUpdate", out _));
        if (share && health) { Assert.Equal(updates.RosterHealth(Start) with { AppUpdate = null }, MachineHealth.Read(h)); }
    }

    [Theory, InlineData("\"reason\":\"private path\""), InlineData("\"state\":\"updated\"")]
    [InlineData("\"code\":\"private path\""), InlineData("\"step\":null")]
    [InlineData("\"version\":\"not a version\""), InlineData("\"at\":12")]
    public void Malformed_or_diagnostic_app_facts_are_rejected(string extra)
    {
        var health = JsonSerializer.Deserialize<JsonElement>("""{"appUpdate":{"state":"failed","at":"2026-12-08T08:00:00Z","code":"checksum","step":"download",""" + extra + "}}");
        Assert.Null(MachineHealth.Read(health));
    }

    [Fact]
    public void Unknown_version_and_failure_codes_stay_unknown_and_future_observations_are_rejected()
    {
        updates.Report(app, new UpdateReport(new UpdateState { Last = new() { Outcome = UpdateOutcome.Failed, At = Start, Code = "private path" } }));
        var facts = updates.RosterHealth(Start).AppUpdate!;
        Assert.Null(facts.Version);
        Assert.Equal("unknown", facts.Code);
        Assert.Equal("unknown", facts.Step);
        Assert.NotNull(facts.Known(Start.AddDays(1)));
        Assert.Null(facts.Known(Start.AddMinutes(-2)));
    }

    [Theory, InlineData("bad", "0.1.124", "checksum", "download", "failed"), InlineData("0.1.123", "bad", "checksum", "download", "failed")]
    [InlineData("0.1.123", "0.1.124", "private path", "download", "failed"), InlineData("0.1.123", "0.1.124", "checksum", "private path", "failed")]
    [InlineData("0.1.123", null, null, null, "staged"), InlineData("0.1.123", null, "checksum", null, "failed")]
    [InlineData("0.1.123", null, "checksum", "download", "updated"), InlineData("0.1.123", null, null, null, "other")]
    public void Invalid_versions_codes_steps_and_state_shapes_do_not_enter_signed_health(string version, string? staged, string? code, string? step, string state)
    {
        var health = new MachineHealth(null, null, AppUpdate: new(version, staged, state, Start, code, step));
        Assert.Null(MachineHealth.Read(JsonSerializer.SerializeToElement(health, ProtocolJson.Options)));
    }

    [Fact]
    public async Task Progress_only_reports_preserve_the_fact_timestamp_and_do_not_republish()
    {
        var changed = 0;
        updates.RosterChanged += () => changed++;
        var publication = Publisher();
        Report(UpdatePhase.Downloading);
        Assert.True(await publication.PollAsync(Put, relaySupportsHealth: true, relaySupportsAppUpdate: true));
        time.Advance(TimeSpan.FromSeconds(1));
        updates.Report(app, new UpdateReport(new UpdateState
        { Current = "0.1.122", Available = "0.1.124", Downloaded = false, Phase = UpdatePhase.Downloading, Progress = 75, Bytes = 100 }));
        Assert.False(await publication.PollAsync(Put, relaySupportsHealth: true, relaySupportsAppUpdate: true));
        Assert.Equal(Start, updates.RosterHealth(time.GetUtcNow()).AppUpdate!.At);
        Assert.Equal(1, changed);
    }

    async Task<(RelayFleetRoster Reader, LocalFleetRegistryTests.Connection Connection)> LocalView(bool staleAtAdmission = false)
    {
        Report(downloaded: true);
        await Publisher().PollAsync(Put, relaySupportsHealth: true, relaySupportsAppUpdate: true);
        var reader = new RelayFleetRoster(time: time, verifiedHealth: () => roster);
        var connection = new LocalFleetRegistryTests.Connection { RegistrySnapshot = new("0123456789abcdef", 1, [Frame()]),
            Snapshot = new([new(world.Id("H"), "fixture", "host", Start)], []) };
        if (staleAtAdmission) { time.Advance(RelayFleetRoster.CacheAge + TimeSpan.FromSeconds(1)); }
        reader.AttachRegistry(connection);
        return (reader, connection);
    }

    [AgentBridge.Transport.Tests.WindowsFact("paging snapshots use Windows credential custody")]
    public async Task Cursor_pages_drop_app_facts_at_the_monotonic_cache_deadline()
    {
        var (reader, _) = await LocalView();
        using var fixture = new Fixture();
        var store = new AgentCredentials(fixture.Root, "fixture");
        var token = store.Mint("fixture", "launch", 100, Start, AgentProtocol.ScopeRead);
        store.Accept(app, store.Check(token, new ProcessAncestry([new PeerProcess(100, Start, "agent.exe")], true)).Accepted!);
        var op = new FleetList(store, reader, time, new AgentAuditLog(fixture.Root));
        time.Advance(RelayFleetRoster.CacheAge - TimeSpan.FromSeconds(5));
        var first = JsonSerializer.SerializeToElement(await op.HandleAsync(app,
            JsonSerializer.SerializeToElement(new { page = new { size = 1 } })), ProtocolJson.Options);
        Assert.Equal("staged", first.GetProperty("machines")[0].GetProperty("appUpdate").GetProperty("state").GetString());
        time.Advance(TimeSpan.FromSeconds(5));
        var second = JsonSerializer.SerializeToElement(await op.HandleAsync(app, JsonSerializer.SerializeToElement(new
        { page = new { cursor = first.GetProperty("page").GetProperty("next").GetString() } })), ProtocolJson.Options);
        Assert.Equal("unknown", second.GetProperty("machines")[0].GetProperty("appUpdate").GetProperty("state").GetString());
    }

    [Theory, InlineData(true, false), InlineData(false, false), InlineData(false, true)]
    public async Task Local_views_drop_app_facts_on_stale_admission_or_expiry_with_or_without_refresh(bool staleAtAdmission, bool refresh)
    {
        var (reader, connection) = await LocalView(staleAtAdmission);
        if (!staleAtAdmission)
        {
            Assert.Equal("staged", Assert.Single(await reader.ReadAsync(default)).Health?.AppUpdate?.State);
            time.Advance(RelayFleetRoster.CacheAge + TimeSpan.FromSeconds(1));
            if (refresh) { connection.Registry(); }
        }
        var snapshot = await reader.ReadScopedAsync(default);
        Assert.Null(Assert.Single(snapshot.Machines).Health);
        Assert.Equal("unknown", FleetList.Pack("uncached", snapshot.Machines, false, time.GetUtcNow())[0].Machines[0].AppUpdate.State);
    }

    internal sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed { get; } = new TaskCompletionSource().Task;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}

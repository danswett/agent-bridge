using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Local;
using AgentBridge.Relay;
using AgentBridge.Roster;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed partial class FleetPublisherTests
{
    [Fact]
    public void Production_pages_only_when_the_relay_advertises_page_sets_and_dual_view()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        var publication = program[program.IndexOf("fleetPublication.RunAsync(", StringComparison.Ordinal)..];
        publication = publication[..publication.IndexOf(")));", StringComparison.Ordinal)];
        // #6397: widened field stamps stay dark until reader hosts accept them.
        Assert.Contains("relaySupportsFieldObservedAtV2: false", publication);
        // #6394: an older relay refuses the legacy companion as a conflict, so paging needs both capabilities.
        Assert.Contains("relaySupportsPages: relay.Capabilities.Contains(RegistryStreamProtocol.PagesCapability) && relay.Capabilities.Contains(RegistryStreamProtocol.DualViewCapability),", publication);
    }

    [Theory]
    [InlineData(65, 98304)]
    [InlineData(64, 16384)]
    public async Task Production_keeps_legacy_rows_health_and_heartbeats_when_inventory_exceeds_the_cap(int count, int budget)
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Fixture.T0);
        source.Sessions = Enumerable.Range(1, 64).Select(i => NewSession(i) with
        { Owner = new() { State = SessionEvidenceState.Known, Principal = new string('p', 128) } }).ToList();
        var registry = new SessionRegistry(time);
        var publication = new FleetPublication(source, "machine", true, _ => new string('n', 64), time,
            health: at => new MachineHealth(new HealthObservation("1.2.3", at), null));
        Task Store(JsonElement record, CancellationToken ct)
        {
            Assert.InRange(Encoding.UTF8.GetByteCount(record.GetRawText()), 1, budget);
            Assert.Null(registry.Put("account", "machine", record));
            return Put(record, ct);
        }
        Assert.True(await publication.PollAsync(Store, relayRecordMaxBytes: budget, relaySupportsHealth: true));
        var visible = Published(sent[^1]).Select(s => s.GetProperty("id").GetString()).ToArray();
        if (count > 64) { source.Sessions.Add(NewSession(count) with { StatusSince = Fixture.T0 }); }
        source.Sessions[^2] = source.Sessions[^2] with { Status = SessionStatus.Working };
        Assert.True(await publication.PollAsync(Store, force: true, relayRecordMaxBytes: budget, relaySupportsHealth: true));
        Assert.Equal(visible, Published(sent[^1]).Select(s => s.GetProperty("id").GetString()));
        Assert.Contains(Published(sent[^1]), s => s.GetProperty("state").GetString() == "working");
        for (var i = 0; i < 4; i++)
        {
            time.Advance(TimeSpan.FromSeconds(20));
            Assert.True(await publication.PollAsync(Store, relayRecordMaxBytes: budget, relaySupportsHealth: true));
        }
        var current = Assert.Single(registry.Read("account"));
        Assert.True(current.Fresh);
        Assert.Equal(visible, Published(JsonSerializer.Deserialize<JsonElement>(current.Json)).Select(s => s.GetProperty("id").GetString()));
        Assert.True(sent[^1].GetProperty("truncated").GetBoolean());
        Assert.Equal(count, sent[^1].GetProperty("total").GetInt32());
        Assert.Equal(time.GetUtcNow(), sent[^1].GetProperty("health").GetProperty("hostVersion").GetProperty("observedAt").GetDateTimeOffset());
        Assert.Null(publication.Status.Failure);
    }

    [Theory]
    [InlineData(16384)]
    [InlineData(98304)]
    public async Task Paging_eight_hosts_keep_all_one_thousand_executions_and_their_old_idle_fields(int budget)
    {
        var registry = new SessionRegistry(time);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        byte[] publicKey = [4, .. point.X!, .. point.Y!];
        for (var host = 0; host < 8; host++)
        {
            var machine = $"machine-{host}";
            source.Sessions = Enumerable.Range(host * 125 + 1, 125).Select(i => NewSession(i) with
            { Owner = new() { State = SessionEvidenceState.Known, Principal = new string('p', 128) } }).ToList();
            var publisher = new FleetPublisher(source, machine, _ => new string('n', 64), time,
                sign: r => FleetRecordSigning.Sign(r, bytes => P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))), launchOffers: LaunchOffer);
            Assert.True(await publisher.PublishAsync((record, _) =>
            {
                Assert.InRange(Encoding.UTF8.GetByteCount(record.GetRawText()), 1, budget);
                Assert.True(FleetRecordSigning.Verify(record, publicKey));
                Assert.Null(registry.Put("account", machine, record));
                return Task.CompletedTask;
            }, relayRecordMaxBytes: budget, relaySupportsEvidence: true, relaySupportsLaunchOffers: true, relaySupportsPages: true));
        }
        var records = registry.Read("account").Select(r => JsonSerializer.Deserialize<JsonElement>(r.Json)).ToArray();
        var sessions = records.SelectMany(r => r.GetProperty("sessions").EnumerateArray()).ToArray();
        Assert.Equal(1000, sessions.Length);
        Assert.Equal(1000, sessions.Select(s => s.GetProperty("node").GetString()).Distinct().Count());
        Assert.All(records, r => { Assert.False(r.GetProperty("truncated").GetBoolean()); Assert.True(r.TryGetProperty("launch", out _)); });
        Assert.All(sessions, s =>
        {
            Assert.Equal("idle", s.GetProperty("state").GetString());
            Assert.Equal(new string('p', 128), s.GetProperty("owner").GetProperty("principal").GetString());
            Assert.Equal(new string('n', 64), s.GetProperty("name").GetString());
            Assert.True(s.TryGetProperty("observedAt", out _));
        });
        Assert.Contains(sessions, s => s.GetProperty("since").GetDateTimeOffset() == NewSession(1).StatusSince);
        Assert.Empty(registry.Read("other-account"));

        // #6394: a page-aware read gets one frame per page; the host reader assembles each set into one machine.
        var held = registry.Read("account");
        var cache = new RelayRegistryCache();
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [.. held.Select((r, i) => JsonSerializer.SerializeToElement(new
        {
            t = "registry", generation = "0123456789abcdef", revision = 0, part = i + 1, of = held.Count,
            machine = r.Machine, online = true, lastSeen = r.LastSeen, record = JsonSerializer.Deserialize<JsonElement>(r.Json),
        })), JsonSerializer.SerializeToElement(new { t = "registry", generation = "0123456789abcdef", revision = 0, known = Array.Empty<object>() })]));
        var reader = new RelayFleetRoster(time: time);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { RegistrySnapshot = cache.Snapshot,
            Snapshot = new([.. Enumerable.Range(0, 8).Select(h => new PresenceEntry($"machine-{h}", "host", "host", time.GetUtcNow()))], []) });
        var machines = await reader.ReadAsync(default);
        Assert.Equal(8, machines.Count);
        Assert.All(machines, m => { Assert.True(m.Online); Assert.False(m.Truncated); Assert.Equal(125, m.Sessions.Count); Assert.NotNull(m.Launch); });
        Assert.Equal(1000, machines.SelectMany(m => m.Sessions).Select(s => s.Node).Distinct().Count());
        var absent = FleetList.Find(await reader.ReadForIdAsync("agent_bridge_ffffffffffffffff", null, default), "agent_bridge_ffffffffffffffff", null);
        Assert.DoesNotContain("incomplete", JsonSerializer.Serialize(absent));
    }

    [Fact]
    public async Task Paging_failed_sets_leave_the_previous_revision_whole_and_retry_without_losing_idle_rows()
    {
        var registry = new SessionRegistry(time);
        var publisher = new FleetPublisher(source, "machine", _ => new string('n', 64), time: time);
        int Count() => registry.Read("account").Sum(r => JsonSerializer.Deserialize<JsonElement>(r.Json).GetProperty("sessions").GetArrayLength());
        Task Store(JsonElement record, CancellationToken _)
        {
            Assert.Null(registry.Put("account", "machine", record));
            return Task.CompletedTask;
        }
        await publisher.PublishAsync(Store, relaySupportsPages: true);
        source.Sessions = Enumerable.Range(1, 125).Select(NewSession).ToList();
        var calls = 0;
        await Assert.ThrowsAsync<IOException>(() => publisher.PublishAsync(async (record, ct) =>
        {
            if (++calls == 2) { throw new IOException("fake page failure"); }
            await Store(record, ct);
            Assert.Equal(3, Count());
        }, relaySupportsPages: true));
        Assert.Equal(3, Count());
        Assert.True(await publisher.PublishAsync(async (record, ct) =>
        {
            await Store(record, ct);
            var (page, pages) = RosterFields.PageOf(record);
            Assert.Equal(record.TryGetProperty("pages", out _) && page + 1 == pages ? 125 : 3, Count());
        }, relaySupportsPages: true));
        source.Sessions.RemoveAt(0);
        Assert.True(await publisher.PublishAsync(Store, relaySupportsPages: true));
        Assert.Equal(124, Count());
    }

    [Fact]
    public async Task Paging_discovery_keeps_more_than_two_hundred_fifty_live_sessions_without_an_overflow_hold()
    {
        using var fixture = new Fixture();
        for (var i = 1; i <= 251; i++)
        {
            fixture.CopilotSession($"{i:x8}-1111-4111-8111-111111111111", lockPid: i + 100);
            fixture.Processes.Run(AgentKind.Copilot, i + 100);
        }
        await using var discovery = fixture.Source();
        await discovery.RefreshAsync();
        Assert.Equal(251, discovery.Snapshot().Count);
        Assert.Null(discovery.Held);
        await discovery.RefreshAsync();
        Assert.Equal(251, discovery.Snapshot().Select(s => s.Id).Distinct().Count());
    }

    // #6394: an inventory over the legacy record cap is a set even when it fits one negotiated record, so it has a companion.
    [Fact]
    public async Task Paging_sends_a_set_with_a_companion_when_one_record_would_pass_the_legacy_cap()
    {
        var registry = new SessionRegistry(time);
        source.Sessions = Enumerable.Range(1, 64).Select(i => NewSession(i) with
        { Owner = new() { State = SessionEvidenceState.Known, Principal = new string('p', 128) } }).ToList();
        var puts = new List<JsonElement>();
        Assert.True(await new FleetPublisher(source, "machine", _ => new string('n', 64), time).PublishAsync((record, _) =>
        {
            Assert.Null(registry.Put("account", "machine", record));
            puts.Add(record);
            return Task.CompletedTask;
        }, relayRecordMaxBytes: RegistryStreamProtocol.MaxRecordBytes, relaySupportsEvidence: true, relaySupportsPages: true));
        Assert.InRange(puts.Where((_, i) => i != 1).Sum(p => Encoding.UTF8.GetByteCount(p.GetRawText())), RegistryStreamProtocol.LegacyMaxRecordBytes + 1, RegistryStreamProtocol.MaxRecordBytes);
        Assert.Equal(3, puts.Count);
        Assert.Equal([(0, 2), (0, 1), (1, 2)], puts.Select(RosterFields.PageOf));
        Assert.NotNull(registry.Legacy("account", "machine"));
        Assert.Equal(64, registry.Read("account").Sum(r => JsonSerializer.Deserialize<JsonElement>(r.Json).GetProperty("sessions").GetArrayLength()));
    }

    // #6394 dual view: a paged revision also carries one signed legacy companion, the newest fitting rows, sent after page 0.
    [Fact]
    public async Task Paging_sends_a_signed_legacy_companion_that_the_relay_keeps_beside_the_set()
    {
        var registry = new SessionRegistry(time);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        byte[] publicKey = [4, .. point.X!, .. point.Y!];
        source.Sessions = Enumerable.Range(1, 125).Select(i => NewSession(i) with
        { Owner = new() { State = SessionEvidenceState.Known, Principal = new string('p', 128) } }).ToList();
        var puts = new List<JsonElement>();
        Assert.True(await new FleetPublisher(source, "machine", _ => new string('n', 64), time,
            sign: r => FleetRecordSigning.Sign(r, bytes => P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))), launchOffers: LaunchOffer).PublishAsync((record, _) =>
        {
            Assert.True(FleetRecordSigning.Verify(record, publicKey));
            Assert.Null(registry.Put("account", "machine", record));
            puts.Add(record);
            return Task.CompletedTask;
        }, relaySupportsEvidence: true, relaySupportsLaunchOffers: true, relaySupportsPages: true));
        var companion = puts[1];
        Assert.Equal((0, 1), RosterFields.PageOf(companion));
        Assert.False(companion.TryGetProperty("pages", out _));
        Assert.All(puts.Where((_, i) => i != 1), p => Assert.True(p.TryGetProperty("pages", out _)));
        Assert.InRange(Encoding.UTF8.GetByteCount(companion.GetRawText()), 1, RegistryStreamProtocol.LegacyMaxRecordBytes);
        Assert.True(companion.GetProperty("truncated").GetBoolean());
        Assert.Equal(125, companion.GetProperty("total").GetInt32());
        foreach (var member in new[] { "epoch", "seq", "at" }) { Assert.Equal(puts[0].GetProperty(member).GetRawText(), companion.GetProperty(member).GetRawText()); }
        var newest = Published(companion).Select(s => s.GetProperty("id").GetString()).ToArray();
        Assert.NotEmpty(newest);
        Assert.Equal(puts.Where((_, i) => i != 1).SelectMany(Published).Take(newest.Length).Select(s => s.GetProperty("id").GetString()), newest);
        Assert.Equal(companion.GetRawText(), registry.Legacy("account", "machine"));
        Assert.Equal(125, registry.Read("account").Sum(r => JsonSerializer.Deserialize<JsonElement>(r.Json).GetProperty("sessions").GetArrayLength()));
    }

    // A companion that left out only launch offers is still a partial view, so the relay admits it as truncated.
    [Fact]
    public async Task Paging_marks_a_companion_truncated_even_when_only_launch_offers_were_left_out()
    {
        var offer = LaunchOffer();
        for (var i = 0; ; i++)
        {
            var next = offer with { Workspaces = [.. offer.Workspaces, new($"workspace-{i:D3}-" + new string('w', 40))] };
            if (!FleetLaunchOffers.Valid(JsonSerializer.SerializeToElement(next, ProtocolJson.Options))) { break; }
            offer = next;
        }
        for (var n = 1; n <= 64; n++)
        {
            source.Sessions = Enumerable.Range(1, n).Select(i => NewSession(i) with
            { Owner = new() { State = SessionEvidenceState.Known, Principal = new string('p', 128) } }).ToList();
            var registry = new SessionRegistry(time);
            var puts = new List<JsonElement>();
            Assert.True(await new FleetPublisher(source, "machine", time: time, launchOffers: () => offer).PublishAsync((record, _) =>
            {
                Assert.Null(registry.Put("account", "machine", record));
                puts.Add(record);
                return Task.CompletedTask;
            }, relaySupportsLaunchOffers: true, relaySupportsPages: true));
            if (puts.Count == 1) { continue; }
            Assert.True(puts[1].GetProperty("truncated").GetBoolean());
            Assert.False(puts[1].TryGetProperty("launch", out _));
            Assert.Equal(n, Published(puts[1]).Length);
            return;
        }
        Assert.Fail("the launch offer never paged a revision");
    }

    // #6394: above 32 pages the host never trims a set; it sends one signed heartbeat-only record instead.
    [Fact]
    public async Task Above_32_pages_publishes_a_signed_heartbeat_only_record_and_counts_as_a_heartbeat()
    {
        var registry = new SessionRegistry(time);
        var logs = new List<string>();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        byte[] publicKey = [4, .. point.X!, .. point.Y!];
        source.Sessions = Enumerable.Range(1, 2000).Select(i => NewSession(i) with
        { Owner = new() { State = SessionEvidenceState.Known, Principal = new string('p', 128) } }).ToList();
        var publication = new FleetPublication(source, "machine", true, _ => new string('n', 64), time, log: logs.Add,
            health: at => new MachineHealth(new HealthObservation("1.2.3", at), null),
            sign: r => FleetRecordSigning.Sign(r, bytes => P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))));
        Task Store(JsonElement record, CancellationToken ct)
        {
            Assert.True(FleetRecordSigning.Verify(record, publicKey));
            Assert.Null(registry.Put("account", "machine", record));
            return Put(record, ct);
        }
        for (var beat = 0; beat < 3; beat++)
        {
            Assert.True(await publication.PollAsync(Store, relaySupportsPages: true, relaySupportsHealth: true));
            Assert.Null(publication.Status.Failure);
            time.Advance(TimeSpan.FromSeconds(20));
        }
        Assert.Equal(3, sent.Count);
        var record = sent[^1];
        Assert.Empty(Published(record));
        Assert.True(record.GetProperty("truncated").GetBoolean());
        Assert.Equal(2000, record.GetProperty("total").GetInt32());
        Assert.True(record.TryGetProperty("health", out _));
        Assert.Equal((0, 1), RosterFields.PageOf(record));
        Assert.True(Assert.Single(registry.Read("account")).Fresh);
        Assert.Single(logs, l => l == "fleet publication: over 32 pages, heartbeat only");
    }

    [WindowsFact("FleetList agent credentials use Windows process attribution")]
    public async Task A_heartbeat_only_record_lists_the_machine_online_but_incomplete_and_find_says_incomplete()
    {
        using var fixture = new Fixture();
        var registry = new SessionRegistry(time);
        source.Sessions = Enumerable.Range(1, 2000).Select(i => NewSession(i) with
        { Owner = new() { State = SessionEvidenceState.Known, Principal = new string('p', 128) } }).ToList();
        Assert.True(await new FleetPublisher(source, "machine", _ => new string('n', 64), time).PublishAsync((record, _) =>
        {
            Assert.Null(registry.Put("account", "machine", record));
            return Task.CompletedTask;
        }, relaySupportsPages: true));
        var credentials = new AgentCredentials(fixture.Root, "machine");
        var channel = new Chan();
        var started = time.GetUtcNow();
        var token = credentials.Mint("caller", "launch", 100, started, AgentProtocol.ScopeRead);
        credentials.Accept(channel, credentials.Check(token, new ProcessAncestry([new PeerProcess(100, started, "agent.exe")], true)).Accepted!);
        var roster = new Roster(registry);
        var list = new FleetList(credentials, roster, time, new AgentAuditLog(fixture.Root));
        var result = JsonSerializer.SerializeToElement(await list.HandleAsync(channel, JsonSerializer.SerializeToElement(new { })), ProtocolJson.Options);
        var machine = Assert.Single(result.GetProperty("machines").EnumerateArray());
        Assert.Equal("online", machine.GetProperty("state").GetString());
        Assert.False(machine.GetProperty("complete").GetBoolean());
        Assert.Equal(0, result.GetProperty("sessions").GetArrayLength());
        var absent = JsonSerializer.SerializeToElement(FleetList.Find(new FleetRosterSnapshot("account", await roster.ReadAsync(default)),
            "agent_bridge_ffffffffffffffff", null));
        Assert.Equal("incomplete", absent.GetProperty("result").GetString());
        Assert.Equal(["machine"], absent.GetProperty("machines").EnumerateArray().Select(m => m.GetString()));
    }
}

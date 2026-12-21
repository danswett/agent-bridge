using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Xunit;

public sealed class FleetStartedAtTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";
    static async Task<JsonElement> PublishAsync(ISessionSource source)
    {
        JsonElement record = default;
        Assert.True(await new FleetPublisher(source, "machine").PublishAsync((r, _) => { record = r; return Task.CompletedTask; }));
        return record;
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public async Task Only_a_bound_process_start_is_published_floored_to_utc_and_resume_renews_it(AgentKind agent)
    {
        using var fixture = new Fixture();
        var start = Fixture.T0.AddMilliseconds(-1).ToOffset(TimeSpan.FromHours(5.5));
        if (agent == AgentKind.Copilot) { fixture.CopilotSession(Id, 100); }
        else if (agent == AgentKind.Claude) { fixture.ClaudeRegistration(Id, 100, null); }
        else { fixture.CodexRegistration(Id, 100, null); }
        fixture.Processes.Run(agent, 100, startedAt: start);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        Assert.Null(source.Held);
        Assert.Equal(start, source.ProcessOf(Id)!.StartedAt);
        Assert.Equal("2026-10-28T03:59:59Z", (await PublishAsync(source)).GetProperty("sessions")[0].GetProperty("startedAt").GetString());
        fixture.Processes.RunUndated(agent, 100);
        await source.RefreshAsync();
        Assert.False((await PublishAsync(source)).GetProperty("sessions")[0].TryGetProperty("startedAt", out _));
        fixture.Processes.Exit(agent, 100);
        await source.RefreshAsync();
        Assert.Empty(source.Snapshot());
        fixture.Processes.Run(agent, 100, startedAt: Fixture.T0);
        await source.RefreshAsync();
        Assert.Equal("2026-10-28T04:00:00Z", (await PublishAsync(source)).GetProperty("sessions")[0].GetProperty("startedAt").GetString());
    }

    [Fact]
    public async Task Missing_process_evidence_never_uses_transcript_start_or_state_time_and_legacy_records_still_read()
    {
        var source = new FleetPublisherTests.Source();
        source.Sessions = [FleetPublisherTests.NewSession(1) with { StartedAt = Fixture.T0 }];
        foreach (var binding in new SessionProcess?[] { null, new(100, null) })
        {
            source.Binding = _ => binding;
            var record = await PublishAsync(source);
            Assert.False(record.GetProperty("sessions")[0].TryGetProperty("startedAt", out _));
            var machines = RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record })]);
            Assert.Single(Assert.Single(machines).Sessions);
        }
    }

    [Fact]
    public async Task Signer_is_called_once_per_publication()
    {
        var source = new FleetPublisherTests.Source
        {
            Sessions = Enumerable.Range(1, 64).Select(i => FleetPublisherTests.NewSession(i) with { StatusSince = Fixture.T0.AddTicks(i) }).ToList(),
            Binding = _ => new(100, Fixture.T0),
        };
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = key.ExportParameters(false).Q;
        byte[] point = [4, .. q.X!, .. q.Y!];
        var signatures = 0;
        // Ordinary 64-row records fit; oversize the fixture header to exercise defensive byte fitting.
        var publisher = new FleetPublisher(source, new string('m', 2048), _ => new string('+', 64), sign: r =>
        {
            signatures++;
            return FleetRecordSigning.Sign(r, bytes => P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));
        });
        Assert.True(await publisher.PublishAsync((record, _) =>
        {
            var entries = record.GetProperty("sessions");
            Assert.InRange(entries.GetArrayLength(), 1, 63);
            Assert.True(record.GetProperty("truncated").GetBoolean());
            Assert.Equal(64, record.GetProperty("total").GetInt32());
            Assert.Equal(source.Sessions.AsEnumerable().Reverse().Take(entries.GetArrayLength()).Select(s => s.Id[..16]),
                entries.EnumerateArray().Select(s => s.GetProperty("id").GetString()));
            Assert.All(entries.EnumerateArray(), s => Assert.Equal("2026-10-28T04:00:00Z", s.GetProperty("startedAt").GetString()));
            Assert.True(FleetRecordSigning.Verify(record, point));
            Assert.True(Encoding.UTF8.GetByteCount(record.GetRawText()) <= 16 * 1024);
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(new { t = "registry-put", record }, ProtocolJson.Options).Length <= 24 * 1024);
            return Task.CompletedTask;
        }));
        Assert.Equal(1, signatures);
    }

    [Theory]
    [InlineData(RegistryStreamProtocol.LegacyMaxRecordBytes)]
    [InlineData(RegistryStreamProtocol.MaxRecordBytes)]
    public async Task Record_exactly_at_the_cap_is_published_unchanged(int cap)
    {
        var record = await PublishBoundaryAsync(cap - 105, cap);
        Assert.Equal(cap, Encoding.UTF8.GetByteCount(record.GetRawText()));
        Assert.Equal(2, record.GetProperty("sessions").GetArrayLength());
        Assert.False(record.GetProperty("truncated").GetBoolean());
        Assert.False(record.TryGetProperty("total", out _));
    }

    [Theory]
    [InlineData(RegistryStreamProtocol.LegacyMaxRecordBytes)]
    [InlineData(RegistryStreamProtocol.MaxRecordBytes)]
    public async Task Record_one_byte_over_the_cap_drops_the_least_recent_session_before_signing(int cap)
    {
        var record = await PublishBoundaryAsync(cap - 105 + 1, cap);
        Assert.Single(record.GetProperty("sessions").EnumerateArray());
        Assert.Equal(FleetPublisherTests.NewSession(2).Id[..16], record.GetProperty("sessions")[0].GetProperty("id").GetString());
        Assert.True(record.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, record.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Record_at_cap_plus_signature_signs_once_and_stays_under_the_cap()
    {
        var record = await PublishBoundaryAsync(RegistryStreamProtocol.LegacyMaxRecordBytes, RegistryStreamProtocol.LegacyMaxRecordBytes);
        Assert.Single(record.GetProperty("sessions").EnumerateArray());
        Assert.True(record.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, record.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task A_signer_exceeding_the_reserved_field_is_refused_before_publication()
    {
        var published = false;
        var cap = RegistryStreamProtocol.LegacyMaxRecordBytes;
        await Assert.ThrowsAsync<InvalidDataException>(() => PublishBoundaryAsync(cap - 105, cap, 97, () => published = true));
        Assert.False(published);
    }

    static async Task<JsonElement> PublishBoundaryAsync(int unsignedBytes, int cap, int signatureCharacters = 96, Action? put = null)
    {
        var source = new FleetPublisherTests.Source
        {
            Sessions = Enumerable.Range(1, 2).Select(i => FleetPublisherTests.NewSession(i) with { StatusSince = Fixture.T0.AddSeconds(i) }).ToList(),
        };
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Fixture.T0);
        var baseline = 0;
        await new FleetPublisher(source, "m", time: time).PublishAsync((r, _) =>
        {
            baseline = Encoding.UTF8.GetByteCount(r.GetRawText());
            return Task.CompletedTask;
        });
        var signatures = 0;
        JsonElement signedInput = default;
        var publisher = new FleetPublisher(source, new string('m', 1 + unsignedBytes - baseline), time: time, sign: r =>
        {
            signatures++;
            Assert.True(Encoding.UTF8.GetByteCount(r.GetRawText()) + 105 <= cap);
            signedInput = r.Clone();
            var result = JsonNode.Parse(r.GetRawText())!.AsObject();
            // Worst-case P-256 DER (72 bytes) takes 96 base64url characters plus 9 JSON bytes.
            result["sig"] = new string('s', signatureCharacters);
            return JsonSerializer.SerializeToElement(result, ProtocolJson.Options);
        });
        JsonElement record = default;
        Assert.True(await publisher.PublishAsync((r, _) => { put?.Invoke(); record = r; return Task.CompletedTask; }, relayRecordMaxBytes: cap));
        Assert.Equal(1, signatures);
        Assert.Equal(FleetRecordSigning.CanonicalBytes(signedInput), FleetRecordSigning.CanonicalBytes(record));
        Assert.InRange(Encoding.UTF8.GetByteCount(record.GetRawText()), 1, cap);
        var frameCap = cap == RegistryStreamProtocol.LegacyMaxRecordBytes ? 24 * 1024 : RegistryStreamProtocol.MaxFrameBytes;
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(new { t = "registry-put", record }, ProtocolJson.Options).Length, 1, frameCap);
        return record;
    }

    [Fact, Trait("Category", "Process")]
    public async Task Restarting_a_disposable_publisher_host_keeps_the_live_session_start_but_resets_epoch_and_sequence()
    {
        using var fixture = new Fixture();
        using var agent = HostCliProcessTests.StartFixtureAgent(fixture);
        try
        {
            Assert.Equal("ready", await agent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            fixture.CopilotSession(Id, agent.Id, lockWrite: DateTimeOffset.UtcNow);
            var first = await RunHostAsync(fixture, agent.Id);
            Assert.False(agent.HasExited);
            var restarted = await RunHostAsync(fixture, agent.Id);
            Assert.False(agent.HasExited);
            var before = first[^1];
            var after = restarted[0];
            var startedAt = before.GetProperty("sessions")[0].GetProperty("startedAt").GetString();
            // Each process on Linux estimates boot time from its own wall clock (.NET caches it once), so
            // this test's Process.StartTime and the host's can straddle a second (#7779). The host publishes
            // its estimate floored to the second, so this floors the test's too: two estimates under a
            // second apart floor at most one second apart.
            var reported = DateTimeOffset.ParseExact(startedAt!, "yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
            var own = new DateTimeOffset(agent.StartTime.ToUniversalTime());
            own = own.AddTicks(-(own.UtcTicks % TimeSpan.TicksPerSecond));
            Assert.InRange((reported - own).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
            Assert.Equal(startedAt, after.GetProperty("sessions")[0].GetProperty("startedAt").GetString());
            Assert.NotEqual(before.GetProperty("epoch").GetString(), after.GetProperty("epoch").GetString());
            Assert.Equal(2, before.GetProperty("seq").GetInt64());
            Assert.Equal(1, after.GetProperty("seq").GetInt64());
            Assert.True(after.GetProperty("at").GetDateTimeOffset() > before.GetProperty("at").GetDateTimeOffset());
        }
        finally
        {
            if (!agent.HasExited) { agent.Kill(); }
            await agent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    static async Task<JsonElement[]> RunHostAsync(Fixture fixture, int pid)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in new[] { typeof(AgentBridge.Host.Tests.Program).Assembly.Location, "fleet-start-child",
            Path.Combine(fixture.Root, "home"), pid.ToString(System.Globalization.CultureInfo.InvariantCulture) })
        { start.ArgumentList.Add(arg); }
        using var host = Process.Start(start)!;
        var output = host.StandardOutput.ReadToEndAsync();
        var error = host.StandardError.ReadToEndAsync();
        try { await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally
        {
            if (!host.HasExited) { host.Kill(entireProcessTree: true); }
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(0, host.ExitCode);
        Assert.Empty(await error);
        var records = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
        Assert.Equal(2, records.Length);
        return records;
    }

    public static async Task<int> PublishChildAsync(string home, int pid)
    {
        // Inspect only the fixture's real process; never enroll other sessions on this machine.
        var seen = new SystemProcessInspector().GetAgentProcesses(AgentKind.Copilot).Single(p => p.Id == pid);
        var processes = new FakeProcesses();
        processes.Run(AgentKind.Copilot, seen.Id, seen.CommandLine, seen.StartedAt);
        var options = ReadCommandRoots.Resolve(["sessions", "--read-root", home], () => throw new InvalidOperationException("fixture roots required"));
        await using var source = new SessionSource(options, processes);
        await source.RefreshAsync();
        Assert.Null(source.Held);
        Assert.Single(source.Snapshot());
        var publisher = new FleetPublisher(source, "fixture-host");
        for (var i = 0; i < 2; i++)
        {
            await publisher.PublishAsync((record, _) => { Console.WriteLine(record.GetRawText()); return Task.CompletedTask; }, force: true);
        }
        return 0;
    }
}

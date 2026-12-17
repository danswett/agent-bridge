using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// Each case serves a real pipe (a Unix socket off Windows), so it stays out of ring 0.
[Trait("Category", "Network")]
public sealed class FleetRoleLaunchSettingsTests : IAsyncLifetime
{
    const string Op = "host.agents.fleetRoleLaunch";
    const string Policy = """{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["Chief","Engineering"]}""";
    readonly string folder = Directory.CreateTempSubdirectory("ab-role-setting-").FullName;
    readonly List<string> logged = [];
    readonly Callers callers = new();
    AgentCredentials credentials = null!;
    AgentCredential? credential;
    LocalServer server = null!;
    Func<IProtocolChannel, string, JsonElement, Task<object?>> handler = null!;
    string Config => Path.Combine(folder, HostSettings.FileName);

    public Task InitializeAsync()
    {
        credentials = new AgentCredentials(folder, "machine", rootAlive: (_, _) => true);
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test",
            Folder = folder,
            Version = "0.1.0",
            Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(),
            SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(),
            Restart = () => throw new NotSupportedException(),
        }, logged.Add);
        handler = LocalApi.Handler(null!, control, callers, logged.Add, credentials: credentials, audit: new AgentAuditLog(folder));
        server = LocalServer.Start(LocalEndpoint.For(folder), (channel, op, data) =>
        {
            if (credential is { } held && !credentials.IsCredentialed(channel)) { credentials.Accept(channel, held); }
            return handler(channel, op, data);
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await server.DisposeAsync();
        Directory.Delete(folder, true);
    }

    Task<LocalChannel> Connect() => LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
    static JsonElement Change(string policy) => JsonSerializer.Deserialize<JsonElement>("{\"value\":" + policy + "}");
    void Agent(string scope = AgentProtocol.ScopeRead)
    {
        var started = DateTimeOffset.UtcNow;
        var token = credentials.Mint("parent", "launch", 100, started, scope);
        credential = credentials.Check(token, new ProcessAncestry([new PeerProcess(100, started, "fixture.exe")], true)).Accepted!;
    }

    [Fact]
    public async Task The_absent_setting_reads_off_without_creating_config()
    {
        await using var ch = await Connect();
        var result = await ch.CallAsync(Op, new { });
        Assert.False(result.GetProperty("value").GetProperty("enabled").GetBoolean());
        Assert.Empty(result.GetProperty("value").GetProperty("leadRoles").EnumerateArray());
        Assert.False(File.Exists(Config));
        Assert.Empty(logged);
    }

    [Fact]
    public async Task Person_changes_read_back_immediately_preserve_other_settings_and_survive_connections()
    {
        File.WriteAllText(Config, """{"version":1,"retained":7,"agents":{"enabled":false}}""");
        await using var ch = await Connect();
        foreach (var policy in new[] { Policy, Policy.Replace("true", "false", StringComparison.Ordinal) })
        {
            var result = await ch.CallAsync(Op, Change(policy));
            Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(policy), result.GetProperty("value")));
            await using var verify = await Connect();
            Assert.True(JsonElement.DeepEquals(result, await verify.CallAsync(Op, new { })));
            var saved = HostSettings.Load(folder).Settings.Agents;
            Assert.Equal(result.GetProperty("value").GetProperty("enabled").GetBoolean(), saved.FleetRoleLaunch.Enabled);
            Assert.False(saved.Enabled);
        }
        Assert.Equal(7, JsonNode.Parse(File.ReadAllText(Config))!["retained"]!.GetValue<int>());
        Assert.Equal(2, logged.Count(line => line.Contains("changed", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_live_agent_read_credential_can_read_but_never_change_even_if_classified_as_app()
    {
        await using var ch = await Connect();
        await ch.CallAsync(Op, Change(Policy));
        var before = File.ReadAllText(Config);
        Agent();
        callers.Kind = CallerKind.Agent;
        await using var agent = await Connect();
        Assert.True((await agent.CallAsync(Op, new { })).GetProperty("value").GetProperty("enabled").GetBoolean());
        foreach (var kind in new[] { CallerKind.Agent, CallerKind.App })
        {
            callers.Kind = kind;
            var error = await Assert.ThrowsAsync<HostErrorException>(() => agent.CallAsync(Op, Change(Policy.Replace("true", "false", StringComparison.Ordinal))));
            Assert.Contains("person-only", error.Message);
            Assert.Equal(before, File.ReadAllText(Config));
        }
        callers.Kind = CallerKind.Agent;
        credentials.RevokeSession("parent", "fixture");
        await Assert.ThrowsAsync<HostErrorException>(() => agent.CallAsync(Op, new { }));
        callers.Kind = CallerKind.App;
        await Assert.ThrowsAsync<HostErrorException>(() => agent.CallAsync(Op, Change(Policy)));
        Assert.True(callers.Fresh);
    }

    [Theory]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    [InlineData(CallerKind.Agent)]
    public async Task Unauthenticated_callers_cannot_read_or_set(CallerKind kind)
    {
        callers.Kind = kind;
        await using var ch = await Connect();
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, new { }));
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, Change(Policy)));
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public async Task Script_and_scope_none_credentials_and_remote_channels_never_gain_setting_authority()
    {
        Agent(AgentPolicy.ScopeNone);
        callers.Kind = CallerKind.Agent;
        await using (var ch = await Connect())
        { await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, new { })); }
        credential = credentials.MintScript("fixture").Credential;
        callers.Kind = CallerKind.App;
        await using (var ch = await Connect())
        {
            await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, new { }));
            await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, Change(Policy)));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler(new Remote(), Op, Change(Policy)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler(new Remote(), Op, JsonSerializer.SerializeToElement(new { })));
        Assert.False(File.Exists(Config));
    }

    [Theory]
    [InlineData("""{"value":null}""")]
    [InlineData("""{"value":{"enabled":true,"leadRoles":["Chief"]}}""")]
    [InlineData("""{"value":{"enabled":true,"livePerMachine":0,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}}""")]
    [InlineData("""{"value":{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":61,"leadRoles":["Chief"]}}""")]
    [InlineData("""{"value":{},"value":{}}""")]
    [InlineData("""{"value":{},"extra":true}""")]
    public async Task Invalid_or_unbounded_changes_leave_the_saved_setting_untouched(string json)
    {
        await using var ch = await Connect();
        await ch.CallAsync(Op, Change(Policy));
        var before = File.ReadAllText(Config);
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, JsonSerializer.Deserialize<JsonElement>(json)));
        Assert.Equal(before, File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("""{"version":2}""")]
    [InlineData("""{"agents":false}""")]
    [InlineData("""{"agents":{"fleetRoleLaunch":{}}}""")]
    public async Task Invalid_saved_configuration_is_not_reported_as_an_off_default(string text)
    {
        File.WriteAllText(Config, text);
        await using var ch = await Connect();
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, new { }));
        Assert.Equal(text, File.ReadAllText(Config));
    }

    [Fact]
    public async Task A_writer_lease_never_blocks_reads_but_refuses_changes_without_overwriting()
    {
        await using var ch = await Connect();
        await ch.CallAsync(Op, Change(Policy));
        var before = File.ReadAllText(Config);
        using (HostConfigFile.Lock(folder))
        {
            Assert.True((await ch.CallAsync(Op, new { })).GetProperty("value").GetProperty("enabled").GetBoolean());
            await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, Change(Policy.Replace("true", "false", StringComparison.Ordinal))));
        }
        Assert.Equal(before, File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("""{"agents":{"fleetRoleLaunch":{}}}""")]
    [InlineData("""{"agents":{"fleetRoleLaunch":{"enabled":true,"livePerMachine":0,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}}}""")]
    public void An_invalid_policy_saved_after_the_caller_checked_is_refused_under_the_lease_not_overwritten(string text)
    {
        File.WriteAllText(Config, text);
        var policy = FleetRoleLaunchPolicy.Read(JsonSerializer.Deserialize<JsonElement>(Policy), []);
        Assert.Throws<InvalidOperationException>(() => HostConfigFile.Patch(folder, null, null, fleetRoleLaunch: policy));
        Assert.Equal(text, File.ReadAllText(Config));
    }

    [Fact]
    public async Task A_person_connection_that_becomes_an_agent_before_commit_cannot_save()
    {
        var calls = 0;
        callers.OnFresh = () => { if (++calls == 2) { callers.Kind = CallerKind.Agent; } };
        await using var ch = await Connect();
        var error = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, Change(Policy)));
        Assert.Contains("person-only", error.Message);
        Assert.False(File.Exists(Config));
        Assert.DoesNotContain(logged, line => line.Contains("changed", StringComparison.Ordinal));
    }

    // #6862 N8b: host.fleet.roles, the role catalog the person edits in Settings, written only as FleetRoleCatalog would load it.
    const string Roles = """{"builder":{"kind":"builder","agent":"copilot","models":[{"model":"claude-opus-5.5","effort":"medium"}],"brief":"Work your lane."},"chief":{"kind":"lead","models":[{"model":"m"}],"handover":{"transcriptMB":30}}}""";
    static JsonElement Catalog(string roles) => JsonSerializer.Deserialize<JsonElement>("{\"roles\":" + roles + "}");

    [Fact]
    public async Task The_person_saves_a_role_catalog_that_fleet_roles_reads_and_other_settings_are_kept()
    {
        File.WriteAllText(Config, """{"version":1,"retained":7,"fleet":{"share":true}}""");
        await using var ch = await Connect();
        var result = await ch.CallAsync(HostOps.FleetRoles, Catalog(Roles));
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(Roles), result.GetProperty("roles")));
        Assert.True(JsonElement.DeepEquals(result, await ch.CallAsync(HostOps.FleetRoles, new { })));
        var (roles, problem) = FleetRoleCatalog.Current(folder);
        Assert.Equal((null, "Work your lane."), (problem, roles[0].Brief));
        Assert.Equal(["builder", "chief"], roles.Select(r => r.Name));
        var saved = JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.Equal((7, true), (saved["retained"]!.GetValue<int>(), saved["fleet"]!["share"]!.GetValue<bool>()));
        Assert.Single(logged, line => line.Contains(HostOps.FleetRoles, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"roles":{"builder":{"kind":"builder","models":[]}}}""")]
    [InlineData("""{"roles":{"builder":{"kind":"chief","models":[{"model":"m"}]}}}""")]
    [InlineData("""{"roles":{"SG Builder":{"kind":"builder","models":[{"model":"m"}]}}}""")]
    [InlineData("""{"roles":{"builder":{"kind":"builder","models":[{"model":"m"}],"extra":1}}}""")]
    [InlineData("""{"roles":[]}""")]
    [InlineData("""{"roles":{},"extra":1}""")]
    public async Task An_invalid_role_catalog_is_refused_with_the_loaders_reason_and_nothing_is_written(string json)
    {
        await using var ch = await Connect();
        await ch.CallAsync(HostOps.FleetRoles, Catalog(Roles));
        var before = File.ReadAllText(Config);
        var error = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.FleetRoles, JsonSerializer.Deserialize<JsonElement>(json)));
        Assert.Contains("fleet.roles", error.Message);
        Assert.Equal(before, File.ReadAllText(Config));
    }

    [Theory]
    [InlineData(CallerKind.Agent, false)]
    [InlineData(CallerKind.HostCli, false)]
    [InlineData(CallerKind.Other, false)]
    [InlineData(CallerKind.App, true)]
    public async Task Only_the_person_in_the_app_without_a_credential_reads_or_saves_the_role_catalog(CallerKind kind, bool credentialed)
    {
        if (credentialed) { Agent(); }
        callers.Kind = kind;
        await using (var ch = await Connect())
        {
            Assert.Contains("person-only", (await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.FleetRoles, Catalog(Roles)))).Message);
            await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.FleetRoles, new { }));
        }
        credential = credentials.MintScript("fixture").Credential;
        callers.Kind = CallerKind.App;
        await using (var ch = await Connect()) { await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.FleetRoles, Catalog(Roles))); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler(new Remote(), HostOps.FleetRoles, Catalog(Roles)));
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public async Task A_person_connection_that_becomes_an_agent_before_commit_cannot_save_the_role_catalog()
    {
        var calls = 0;
        callers.OnFresh = () => { if (++calls == 2) { callers.Kind = CallerKind.Agent; } };
        await using var ch = await Connect();
        Assert.Contains("person-only", (await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.FleetRoles, Catalog(Roles)))).Message);
        Assert.False(File.Exists(Config));
    }

    sealed class Callers : ICallerGuard
    {
        public CallerKind Kind { get; set; } = CallerKind.App;
        public bool Fresh { get; private set; }
        public Action? OnFresh { get; set; }
        public Caller Classify(IProtocolChannel channel, bool fresh = false)
        {
            Fresh = fresh;
            if (fresh) { OnFresh?.Invoke(); }
            return new(Kind, "fixture");
        }
    }

    sealed class Remote : IProtocolChannel
    {
        public string PeerId => "remote";
        public string PeerName => "Remote";
        public string PeerKind => "app";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}

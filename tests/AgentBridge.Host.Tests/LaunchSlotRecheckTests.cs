using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class LaunchSlotRecheckTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    const string Limits = """
        {"launchesPerOriginPerHour":2,"launchesPerMachinePerHour":2,
         "liveAgentLaunched":2,"agentLaunchedIdleHours":2,"launchAttemptsPerOriginPerHour":2}
        """;

    string WritePolicy(string limits, bool enabled = true)
    {
        var folder = Directory.CreateDirectory(Path.Combine(f.Root, "slot-policy")).FullName;
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName),
            """{"agents":{"enabled":true,"launch":{"enabled":""" + (enabled ? "true" : "false")
            + """},"limits":""" + limits + """},"launch":{"enabled":true}}""");
        return folder;
    }

    [Fact]
    public void Dispatch_counts_its_reservation_once_and_never_recharges_attempt_or_hourly_budgets()
    {
        var gate = new AgentLaunchGate(WritePolicy(Limits));
        Assert.True(gate.CheckLaunch("parent", "first", "hash").Allowed);
        for (var i = 0; i < 3; i++) { Assert.True(gate.CheckDispatch("parent", "first", "hash").Allowed); }
        Assert.True(gate.CheckLaunch("parent", "second", "other-hash").Allowed);
        Assert.True(gate.CheckDispatch("parent", "second", "other-hash").Allowed);
        WritePolicy(Limits.Replace("Launched\":2", "Launched\":1"));
        Assert.Equal("live-limit", gate.CheckDispatch("parent", "second", "other-hash").Reason);
        gate.LaunchFinished("parent", "first");
        Assert.True(gate.CheckDispatch("parent", "second", "other-hash").Allowed);
        gate.LaunchFinished("parent", "second");
        Assert.Equal("rate-limited", gate.CheckLaunch("parent", "third", "hash").Reason);
    }

    [Theory]
    [InlineData("hash", "missing")]
    [InlineData("changed-hash", "first")]
    [InlineData("hash", "finished")]
    [InlineData("hash", "started")]
    public void Dispatch_requires_its_exact_unstarted_reservation(string hash, string request)
    {
        var gate = new AgentLaunchGate(WritePolicy(Limits));
        Assert.True(gate.CheckLaunch("parent", "first", "hash").Allowed);
        if (request == "finished") { gate.LaunchFinished("parent", "first"); request = "first"; }
        if (request == "started") { gate.LaunchStarted("parent", "first", "child"); request = "first"; }
        Assert.Equal("policy", gate.CheckDispatch("parent", request, hash).Reason);
        Assert.Equal("policy", gate.CheckDispatch("other-parent", "first", "hash").Reason);
    }

    [Fact]
    public void Dispatch_reloads_disable_and_invalid_policy_without_forgetting_the_reservation()
    {
        var gate = new AgentLaunchGate(WritePolicy(Limits));
        Assert.True(gate.CheckLaunch("parent", "first", "hash").Allowed);
        WritePolicy(Limits, enabled: false);
        Assert.Equal("kill-switch", gate.CheckDispatch("parent", "first", "hash").Reason);
        WritePolicy(Limits.Replace("Launched\":2", "Launched\":0"));
        Assert.Equal("policy", gate.CheckDispatch("parent", "first", "hash").Reason);
        WritePolicy(Limits);
        Assert.True(gate.CheckDispatch("parent", "first", "hash").Allowed);
    }

    [Theory]
    [InlineData("account", "grant-revoked")]
    [InlineData("account", "policy")]
    [InlineData("account", "kill-switch")]
    [InlineData("credential", "grant-revoked")]
    [InlineData("credential", "policy")]
    [InlineData("credential", "kill-switch")]
    public async Task Authority_changed_during_preparation_refuses_before_process_creation(string stage, string reason)
    {
        string? denied = null;
        var prepared = false;
        var credentials = new ChangingCredentials(() => { if (stage == "credential") { denied = reason; } });
        var launcher = Launcher(Config(), credentials: credentials,
            account: new ChangingAccount(() => { if (stage == "account") { denied = reason; } }));
        var result = await launcher.LaunchAuditedAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App",
        }, "fixture", _ => { prepared = true; return _ => { }; }, () => denied);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Equal(reason, result.Reason);
        Assert.Empty(starter.Specs);
        Assert.Equal(stage == "credential", prepared);
        Assert.Equal(stage == "credential", credentials.Abandoned);
        Assert.False(credentials.Bound);
        Assert.Empty(launcher.LaunchedProcesses());
    }

    [Theory]
    [InlineData("grant-revoked")]
    [InlineData("kill-switch")]
    public async Task Authority_lapsing_while_the_starter_waits_for_its_bootstrap_refuses_before_the_client_starts(string reason)
    {
        string? denied = null;
        var credentials = new ChangingCredentials(() => { });
        starter.Connecting = _ => denied = reason;
        var launcher = Launcher(Config(), credentials: credentials);
        var result = await launcher.LaunchAuditedAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App",
        }, "fixture", _ => _ => { }, () => denied);

        Assert.Equal((LaunchOutcome.Refused, reason), (result.Outcome, result.Reason));
        Assert.Empty(starter.Specs);
        Assert.True(credentials.Abandoned);
        Assert.False(credentials.Bound);
        Assert.Empty(launcher.LaunchedProcesses());
        Assert.Empty(launcher.PendingCopilotLaunches());
        using var provenance = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(f.Root, "profile", "launch-provenance.json")));
        Assert.Empty(provenance.RootElement.EnumerateObject());
    }

    sealed class ChangingAccount(Action change) : ILaunchAccount
    {
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken)
        {
            change();
            return Task.FromResult(LaunchAccount.Allowed("fake-slot-account"));
        }
    }

    sealed class ChangingCredentials(Action change) : ILaunchCredentials
    {
        public bool Abandoned;
        public bool Bound;
        public string? Prepare(string session, string launchId, int depth = 1)
        {
            change();
            return "fake-slot-credential";
        }
        public void Bind(string launchId, int processId, DateTimeOffset startedAt) => Bound = true;
        public void Abandon(string launchId) => Abandoned = true;
    }
}

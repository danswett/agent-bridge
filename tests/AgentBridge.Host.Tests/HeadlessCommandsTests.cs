using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// agent-bridge-host fleet headless: a person's terminal, or an agent session with its credential, sends session.to-headless over the real pipe.
public sealed class HeadlessCommandsTests
{
    const string Id = "99999999-9999-4999-8999-999999999999";

    [Theory]
    [InlineData(CallerKind.HostCli, null, 0, true)]
    [InlineData(CallerKind.HostCli, "in-turn", 4, true)]
    [InlineData(CallerKind.Agent, null, 4, false)]
    [InlineData(CallerKind.Other, null, 4, false)]
    public async Task The_person_terminal_converts_and_an_agent_never_reaches_the_host(CallerKind caller, string? refusal, int exit, bool reached)
    {
        using var fixture = new Fixture();
        fixture.CopilotSession(Id, 100);
        fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0);
        await using var source = new SessionSource(fixture.Options(), fixture.Processes);
        await source.RefreshAsync();
        string? asked = null;
        var service = new SessionService(source, new("machine", "Fixture", "windows", "0.1.0"))
        {
            ToHeadless = id => { asked = id; return Task.FromResult(refusal); },
        };
        await using var server = LocalServer.Start(LocalEndpoint.For(fixture.Root), LocalApi.Handler(service, null!, new FixedCallerGuard(new(caller, "fixture"))));
        var (code, output, error) = await RunAsync(fixture, ["fleet", "headless", Id, "--profile", Path.GetFileName(fixture.Root)]);
        Assert.Equal(exit, code);
        Assert.Equal(reached ? Id : null, asked);
        if (reached)
        {
            var result = System.Text.Json.JsonSerializer.Deserialize<ToHeadlessResult>(output, ProtocolJson.Options)!;
            Assert.Equal((refusal is null ? ToHeadlessOutcome.Converted : ToHeadlessOutcome.Refused, refusal), (result.Outcome, result.Reason));
        }
        else { Assert.Contains("the host refused", error); }
    }

    [Theory]
    [InlineData(false, "fleet", "headless")]
    [InlineData(false, "fleet", "headless", "--profile", "x")]
    [InlineData(false, "fleet", "headless", Id, "--confirm", "x")]
    [InlineData(false, "fleet", "headless", Id, "extra")]
    [InlineData(true, "fleet", "headless", Id)]
    public async Task Bad_arguments_or_an_agent_terminal_never_connect(bool refused, params string[] args)
    {
        using var fixture = new Fixture();
        var connected = false;
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await HeadlessCommands.RunAsync(args, Path.GetDirectoryName(fixture.Root)!, null, () => refused, output, error,
            _ => { connected = true; throw new IOException("unreachable"); });
        Assert.Equal(refused ? 4 : 2, code);
        Assert.False(connected);
        Assert.Contains(refused ? "needs its credential in AGENT_BRIDGE_TOKEN" : "usage:", error.ToString());
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(Other, true, null, 0, "converted")]
    [InlineData(Other, true, "in-turn", 4, "refused")]
    [InlineData(Self, false, null, 4, "refused")]
    [InlineData(Unknown, false, null, 4, "refused")]
    [InlineData(Other, true, null, 0, null, false)]
    [InlineData(Unknown, false, null, 4, null, false)]
    public async Task An_agent_with_its_credential_converts_another_session_audited_but_never_its_own(string target, bool reached, string? refusal, int exit,
        string? audited, bool auditable = true)
    {
        // agent.credential is served on Windows only (LocalApi), as in AgentAdoptionPipeTests.
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture();
        fixture.CopilotSession(Self, Environment.ProcessId);
        fixture.Processes.Run(AgentKind.Copilot, Environment.ProcessId);
        fixture.CopilotSession(Other, 100);
        fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0);
        await using var source = new SessionSource(fixture.Options(), fixture.Processes);
        await source.RefreshAsync();
        string? asked = null;
        var service = new SessionService(source, new("machine", "Fixture", "windows", "0.1.0"))
        {
            ToHeadless = id => { asked = id; return Task.FromResult(refusal); },
        };
        var profile = Path.Combine(fixture.Root, "profile");
        Directory.CreateDirectory(profile);
        var credentials = new AgentCredentials(profile, "machine", TimeProvider.System, _ => { }, (_, _) => true);
        using var started = System.Diagnostics.Process.GetCurrentProcess();
        credentials.Adopt(Self, Environment.ProcessId, started.StartTime.ToUniversalTime(), AgentProtocol.ScopeRead);
        var said = new List<string>();
        if (!auditable) { File.WriteAllText(Path.Combine(profile, "audit"), "not a folder"); }
        await using var server = LocalServer.Start(LocalEndpoint.For(fixture.Root), LocalApi.Handler(service, null!, new FixedCallerGuard(new(CallerKind.Agent, "fixture")),
            credentials: credentials, audit: new AgentAuditLog(profile, log: said.Add)));
        string token;
        await using (var claim = await LocalClient.ConnectAsync(LocalEndpoint.For(fixture.Root)))
        { token = (await claim.CallAsync<AgentCredentialResult>(AgentProtocol.Credential)).Token; }
        var (code, output, _) = await RunAsync(fixture, ["fleet", "headless", target, "--profile", Path.GetFileName(fixture.Root)], token);
        Assert.Equal((exit, reached ? target : null), (code, asked));
        var result = System.Text.Json.JsonSerializer.Deserialize<ToHeadlessResult>(output, ProtocolJson.Options)!;
        Assert.Equal(reached ? refusal : target == Self ? "own-session" : "no such session", result.Reason);
        Assert.Equal(!auditable, said.Any(l => l.StartsWith("agent to-headless unaudited: session=" + target, StringComparison.Ordinal)));
        var rows = auditable && Directory.Exists(Path.Combine(profile, "audit")) ? Directory.GetFiles(Path.Combine(profile, "audit"), "agents-*.jsonl").SelectMany(File.ReadAllLines)
            .Select(l => System.Text.Json.JsonSerializer.Deserialize<AgentAuditEntry>(l, ProtocolJson.Options)!).Where(r => r.Action == SessionHeadless.Op).ToArray() : [];
        Assert.Equal(audited is null ? [] : ["attempted", audited], rows.Select(r => r.Outcome));
        Assert.All(rows, r => Assert.Equal(target, r.Target));
        if (rows.Length == 2) { Assert.Equal(reached ? refusal ?? "" : target == Self ? "own-session" : "no-session", rows[1].Reason); }
    }

    // Phase 1 (Chief, Dec 15): --target converts on another host of the account. The sender signs the agent's subject; the receiver
    // converts and audits only a fresh, bound, signed request, and only fixed codes come back.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData("converted", 0, null, true)]
    [InlineData("in-turn", 4, "in-turn", true)]
    [InlineData("free-text", 4, "refused", true)]
    [InlineData("unlisted", 4, "refused", false)]
    [InlineData("killed-waiting", 1, "unconfirmed", false)]
    [InlineData("lost", 1, "unconfirmed", false)]
    [InlineData("no-outcome", 1, "unconfirmed", false)]
    [InlineData("offline", 4, "target-offline", false)]
    [InlineData("killed", 4, "kill-switch", false)]
    [InlineData("warming", 4, "warming-up", false)]
    [InlineData("forged-subject", 4, "scope", false)]
    [InlineData("replayed", 4, "policy", true)]
    public async Task An_agent_converts_a_session_on_another_host_only_through_a_signed_fresh_request(string scenario, int exit, string? reason, bool reached)
    {
        // agent.credential is served on Windows only (LocalApi), as in AgentAdoptionPipeTests.
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture();
        fixture.CopilotSession(Self, Environment.ProcessId);
        fixture.Processes.Run(AgentKind.Copilot, Environment.ProcessId);
        fixture.CopilotSession(Other, 100);
        fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0);
        await using var source = new SessionSource(fixture.Options(), fixture.Processes);
        await source.RefreshAsync();
        var profile = Path.Combine(fixture.Root, "profile");
        Directory.CreateDirectory(profile);
        var credentials = new AgentCredentials(profile, "machine", TimeProvider.System, _ => { }, (_, _) => true);
        using var started = System.Diagnostics.Process.GetCurrentProcess();
        credentials.Adopt(Self, Environment.ProcessId, started.StartTime.ToUniversalTime(), AgentProtocol.ScopeRead);
        var senderStatic = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var senderDevice = AgentBridge.Transport.Wire.DeviceId(senderStatic);
        var targetDevice = new string('b', 32);
        var asked = new List<string>();
        var targetProfile = Path.Combine(fixture.Root, "target");
        var target = new SessionService(source, new("machine", "Fixture", "windows", "0.1.0"))
        {
            ToHeadless = id => { asked.Add(id); return Task.FromResult(scenario switch { "in-turn" => "in-turn", "free-text" => "the console at a folder did not exit", _ => (string?)null }); },
        };
        var receiver = new FleetRemoteHeadless(target, new AgentAuditLog(targetProfile), new Mode(true), startedAt: scenario == "warming" ? null : DateTimeOffset.UtcNow.AddMinutes(-10));
        var channel = new AgentBridge.Host.Lite.LiteChannel(senderDevice, "host", senderStatic, targetDevice, "123", true);
        var mode = new Mode(scenario != "killed");
        var link = new Link(senderDevice, scenario == "offline" ? [] : [new(targetDevice, "Target", "host", DateTimeOffset.UtcNow)], async (request, ct) =>
        {
            if (scenario == "lost") { throw new IOException("lost"); }
            if (scenario == "unlisted") { return System.Text.Json.JsonSerializer.SerializeToElement(new { outcome = "refused", reason = "see-c-users-x" }); }
            // The kill turns on while the answer is awaited: the watch cancels the request rather than waiting out RequestWait.
            if (scenario == "killed-waiting") { mode.On = false; await Task.Delay(Timeout.Infinite, ct); }
            if (scenario == "no-outcome") { return System.Text.Json.JsonSerializer.SerializeToElement(new { reason = "in-turn" }); }
            if (scenario == "forged-subject")
            {
                var forged = System.Text.Json.Nodes.JsonNode.Parse(request.GetRawText())!;
                forged["subject"]!["session"] = Other;
                request = System.Text.Json.JsonSerializer.SerializeToElement(forged);
            }
            var answer = await receiver.ReceiveAsync(channel, request);
            if (scenario == "replayed") { answer = await receiver.ReceiveAsync(channel, request); }
            return System.Text.Json.JsonSerializer.SerializeToElement(answer, ProtocolJson.Options);
        });
        using var sign = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var q = sign.ExportParameters(false).Q;
        var service = new SessionService(source, new("machine", "Fixture", "windows", "0.1.0"))
        {
            ToHeadless = id => throw new InvalidOperationException("converted on the sending host"),
            RemoteHeadless = new AgentBridge.Host.Lite.FleetRemoteHeadlessSender(link, credentials, mode,
                () => (new AgentBridge.AgentEnvelope.EcdsaEnvelopeSigner(sign), [4, .. q.X!, .. q.Y!]), watchEvery: TimeSpan.FromMilliseconds(20)),
        };
        await using var server = LocalServer.Start(LocalEndpoint.For(fixture.Root), LocalApi.Handler(service, null!, new FixedCallerGuard(new(CallerKind.Agent, "fixture")),
            credentials: credentials, audit: new AgentAuditLog(profile)));
        string token;
        await using (var claim = await LocalClient.ConnectAsync(LocalEndpoint.For(fixture.Root)))
        { token = (await claim.CallAsync<AgentCredentialResult>(AgentProtocol.Credential)).Token; }

        var (code, output, _) = await RunAsync(fixture, ["fleet", "headless", Other, "--target", targetDevice, "--profile", Path.GetFileName(fixture.Root)], token);

        Assert.Equal(exit, code);
        Assert.Equal(reached ? [Other] : [], asked);
        Assert.Equal(reason, System.Text.Json.JsonSerializer.Deserialize<ToHeadlessResult>(output, ProtocolJson.Options)!.Reason);
        Assert.Equal(scenario is "offline" or "killed" ? 0 : 1, link.Calls);
        var rows = Directory.Exists(Path.Combine(targetProfile, "audit")) ? Directory.GetFiles(Path.Combine(targetProfile, "audit"), "agents-*.jsonl").SelectMany(File.ReadAllLines)
            .Select(l => System.Text.Json.JsonSerializer.Deserialize<AgentAuditEntry>(l, ProtocolJson.Options)!).Where(r => r.Action == SessionHeadless.Op).ToArray() : [];
        string[] outcomes = scenario switch
        {
            "converted" or "replayed" => ["attempted", "converted", .. scenario == "replayed" ? new[] { "refused" } : []],
            "in-turn" or "free-text" or "warming" or "forged-subject" => [.. reached ? new[] { "attempted" } : [], "refused"],
            _ => [],
        };
        Assert.Equal(outcomes, rows.Select(r => r.Outcome));
        Assert.All(rows, r => Assert.Equal(Other, r.Target));
        if (reached) { Assert.Equal(AgentProtocol.Principal(senderDevice, Self), rows[0].Principal); }
        if (scenario == "free-text") { Assert.Equal("refused", rows[^1].Reason); }
    }

    sealed class Mode(bool on) : AgentBridge.Host.Lite.ILiteMode
    { public bool On { get; set; } = on; public long KillEpoch => 0; public void TurnOff(string why) { } public void RaiseEpoch(long epoch) { } }

    sealed class Link(string self, IReadOnlyList<AgentBridge.Transport.PresenceEntry> presence,
        Func<System.Text.Json.JsonElement, CancellationToken, Task<System.Text.Json.JsonElement>> serve)
        : AgentBridge.Host.Lite.IFleetLaunchLink
    {
        public int Calls;
        public string Self => self;
        public string Account => "123";
        public IReadOnlyList<AgentBridge.Transport.PresenceEntry> Presence => presence;
        public Task<System.Text.Json.JsonElement> RequestAsync(string peerId, string account, string op, System.Text.Json.JsonElement request, CancellationToken ct)
        { Calls++; Assert.Equal((FleetRemoteHeadless.Op, "123"), (op, account)); return serve(request, ct); }
    }

    const string Self = "88888888-8888-4888-8888-888888888888";
    const string Unknown = "77777777-7777-4777-8777-777777777777";
    const string Other = Id;

    static async Task<(int, string, string)> RunAsync(Fixture fixture, string[] args, string? token = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await HeadlessCommands.RunAsync(args, Path.GetDirectoryName(fixture.Root)!, token, () => token is not null, output, error,
            async endpoint => await LocalClient.ConnectAsync(endpoint));
        return (code, output.ToString(), error.ToString());
    }
}

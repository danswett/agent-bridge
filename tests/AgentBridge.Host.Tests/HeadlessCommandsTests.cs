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

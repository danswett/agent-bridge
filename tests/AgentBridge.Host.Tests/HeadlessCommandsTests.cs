using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// agent-bridge-host fleet headless: the person's terminal sends session.to-headless to the local host over the real pipe.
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
            ToHeadless = id => { asked = id; return Task.FromResult(refusal is null ? new ToHeadlessResult(ToHeadlessOutcome.Converted) : new(ToHeadlessOutcome.Refused, refusal, false)); },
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
        var code = await HeadlessCommands.RunAsync(args, Path.GetDirectoryName(fixture.Root)!, () => refused, output, error,
            _ => { connected = true; throw new IOException("unreachable"); });
        Assert.Equal(refused ? 4 : 2, code);
        Assert.False(connected);
        Assert.Contains(refused ? "for a person in their own terminal" : "usage:", error.ToString());
    }

    static async Task<(int, string, string)> RunAsync(Fixture fixture, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await HeadlessCommands.RunAsync(args, Path.GetDirectoryName(fixture.Root)!, () => false, output, error,
            async endpoint => await LocalClient.ConnectAsync(endpoint));
        return (code, output.ToString(), error.ToString());
    }
}

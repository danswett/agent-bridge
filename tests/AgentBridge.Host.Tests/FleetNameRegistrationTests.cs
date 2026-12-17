using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetNameRegistrationTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;
    const string Machine = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "Person override")]
    [InlineData(true, "")]
    public async Task Registered_sessions_publish_their_enrolled_name_without_claiming_console_readiness(bool late, string? rename)
    {
        screens.Rows = null;
        starter.Registers = !late;
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), readyWait: TimeSpan.FromMilliseconds(50));
        var names = new FleetNames(f.Root);
        launcher.NamedLaunch = new FleetLaunchNames(launcher, source, names, new RelayFleetRoster(), f.Root, logged.Enqueue).RunAsync;
        launcher.RequestObserved += (key, id) =>
        {
            var process = source.ProcessOf(id)!;
            Assert.True(launcher.RegisteredLaunch(key, id, process));
            Assert.False(launcher.RegisteredLaunch(Guid.NewGuid(), id, process));
            Assert.False(launcher.RegisteredLaunch(key, "unrelated", process));
            Assert.False(launcher.RegisteredLaunch(key, id, process with { StartedAt = process.StartedAt!.Value.AddSeconds(1) }));
        };
        var ready = 0;
        launcher.RequestRegistered += (_, _) => Interlocked.Increment(ref ready);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", FleetName = "SG Fixture" };
        var result = await launcher.LaunchAsync(request, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        if (late) { starter.Register(Assert.Single(starter.Specs), Assert.Single(starter.Pids)); }
        await WaitAsync(async () =>
        {
            await source.RefreshAsync();
            return logged.Any(line => line.Contains("but its window was not seen ready within", StringComparison.Ordinal));
        });
        Assert.Equal("SG Fixture", names.Get(result.Session!));
        Assert.Equal(0, Volatile.Read(ref ready));
        var publisher = new FleetPublisher(source, Machine, names.Get);
        await CheckName("SG Fixture");
        if (rename is not null)
        {
            var service = new SessionService(source, new MachineInfo(Machine, "Fixture", "windows", "0.1.0")) { FleetNames = names };
            await service.RenameFleetSessionAsync(JsonSerializer.SerializeToElement(new { id = result.Session, name = rename }), null, Task.Delay(Timeout.Infinite));
            await CheckName(rename.Length == 0 ? null : rename);
        }
        screens.Rows = CopilotReady;
        await WaitAsync(() => Task.FromResult(Volatile.Read(ref ready) == 1));
        await CheckName(rename is null ? "SG Fixture" : rename.Length == 0 ? null : rename);

        async Task CheckName(string? expected)
        {
            JsonElement record = default;
            await publisher.PublishAsync((value, _) => { record = value; return Task.CompletedTask; }, force: true);
            var published = Assert.Single(record.GetProperty("sessions").EnumerateArray());
            Assert.Equal(expected, published.TryGetProperty("name", out var label) ? label.GetString() : null);
            Assert.DoesNotContain("title", published.GetRawText(), StringComparison.OrdinalIgnoreCase);
            var roster = new RelayFleetRoster().Read([JsonSerializer.SerializeToElement(new { machine = Machine, online = true, record })]);
            var page = Assert.Single(FleetList.Pack("fixture", roster, true, DateTimeOffset.UtcNow));
            foreach (var name in new[] { "SG Fixture", "Person override", "Absent" })
            {
                using var output = new StringWriter();
                using var error = new StringWriter();
                var exit = await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--name", name, "--json"],
                    output, error, "fixture-token", (op, _) => Task.FromResult(JsonSerializer.SerializeToElement(
                        op == FleetList.Op ? (object)new { page.Sessions, page.Machines } : new { }, ProtocolJson.Options)));
                Assert.Equal(name == expected ? 0 : 3, exit);
                var reply = JsonSerializer.Deserialize<JsonElement>(output.ToString());
                Assert.Equal(name == expected ? "found" : "notFound", reply.GetProperty("result").GetString());
            }
        }
    }
}

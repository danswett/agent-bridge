using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// Settings > Agents on every host (Phase 1, #6382): one press per connected machine, each machine's own answer shown.
[Trait("Category", "Network")]
public sealed class AgentSwitchesModelTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    HostConnection connection = null!;

    public async Task InitializeAsync()
    {
        host.On(HostOps.AgentSwitches, _ => new { outcome = "done", detail = "agents on, agent launch on" });
        host.Start();
        connection = host.Connect();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "connected");
    }

    public async Task DisposeAsync() { await connection.DisposeAsync(); await host.DisposeAsync(); }

    [Fact]
    public void The_press_names_every_switch_removes_an_empty_role_and_binds_a_catalog_by_its_hash()
    {
        var (args, roles) = AgentSwitchesModel.Press(true, false, true, false, " ", null);
        Assert.Null(roles);
        Assert.Equal(JsonValueKind.Null, args.GetProperty("chiefRole").ValueKind);
        Assert.False(args.TryGetProperty("rolesSha256", out _));

        const string catalog = """{"chief":{"kind":"lead","models":[{"model":"m"}]}}""";
        (args, roles) = AgentSwitchesModel.Press(true, true, true, true, "chief", $"  {catalog}\n");
        Assert.Equal(catalog, roles);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(catalog))), args.GetProperty("rolesSha256").GetString());
        Assert.Throws<ArgumentException>(() => AgentSwitchesModel.Press(true, true, true, true, "not a role", null));
        Assert.Throws<ArgumentException>(() => AgentSwitchesModel.Press(true, true, true, true, "chief", "[1]"));
    }

    [Fact]
    public async Task This_machine_goes_through_its_pipe_and_another_unsigned_or_older_one_is_not_set()
    {
        var signed = 0;
        var model = new AgentSwitchesModel
        {
            Hosts = () => [("Here", "local", true, connection, true), ("Other", "other", false, connection, true), ("Away", "away", false, connection, false)],
            Sign = (_, _, _, _) => { signed++; return null; },
        };

        await model.SetAsync(true, true, true, false, "chief", null);

        var sent = Assert.Single(host.Sent(HostOps.AgentSwitches));
        Assert.Equal("chief", sent.GetProperty("args").GetProperty("chiefRole").GetString());
        Assert.False(sent.TryGetProperty("roles", out _));
        // The fake host offers no manage.agents, as an older host or one with restrictions on: nothing is signed or sent to it.
        Assert.Equal(["Here: Set: agents on, agent launch on", "Other: Not set: it does not take this (an older host, agents.restrictions on, or a problem in its agent settings)"], model.Rows);
        Assert.Equal(0, signed);
        // Whatever one machine's call throws is its row, never an exception out of the press.
        host.On(HostOps.AgentSwitches, _ => throw new InvalidOperationException("refused: config.json could not be written"));
        await model.SetAsync(true, true, true, false, "chief", null);
        Assert.StartsWith("Here: Not set:", model.Rows[0]);
        Assert.False(model.Working);
        Assert.Equal("Not set: unchanged? no", AgentSwitchesModel.Line(JsonSerializer.SerializeToElement(new { outcome = "Done!", detail = "unchanged? no" })));
    }
}

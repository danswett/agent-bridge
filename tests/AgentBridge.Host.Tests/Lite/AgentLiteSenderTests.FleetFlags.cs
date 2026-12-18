using AgentBridge.Host.Lite;
using Xunit;

// #6873: the fleet flags seen through the sender's mode, before the send and while it waits.
public partial class AgentLiteSenderTests
{
    static async Task<(LiteKind, string?)> FleetSend(Rig r, Action<FleetFlags> before, string machine)
    {
        var folder = Path.Combine(Path.GetTempPath(), "fleet-flags-send-" + Guid.NewGuid().ToString("N"));
        var flags = new FleetFlags(folder, Self);
        try
        {
            before(flags);
            var outcome = await new AgentLiteSender(new FleetMode(r.Mode, flags), r.Link, _ => r.Live, () => { r.Signed++; return r.Signer; }, OwnStatic, null,
                TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20)).SendAsync(Caller, new LiteSendInput(machine, "agent-b2", "hello"), default);
            return (outcome.Kind, outcome.Code);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public async Task Fleet_flags_refuse_as_off_and_relay_off_still_allows_same_host_delivery()
    {
        using var r = new Rig();
        Receiving(r);
        Assert.Equal((LiteKind.Off, "off"), await FleetSend(r, f => f.Set(false, true, DateTimeOffset.UtcNow, Self), Other));
        Assert.Equal((LiteKind.Off, "off"), await FleetSend(r, f => f.Set(false, true, DateTimeOffset.UtcNow, Self), Self));
        Assert.Equal((LiteKind.Off, "off"), await FleetSend(r, f => f.Set(true, false, DateTimeOffset.UtcNow, Self), Other));
        r.Mode.On = false;
        Assert.Equal((LiteKind.Off, "off"), await FleetSend(r, f => f.Set(true, true, DateTimeOffset.UtcNow, Self), Other));
        Assert.Equal((0, 0), (r.Link.Opened, r.Signed));
        r.Mode.On = true; Receiving(r, target: Self);
        Assert.Equal(LiteKind.Delivered, (await FleetSend(r, f => f.Set(true, false, DateTimeOffset.UtcNow, Self), Self)).Item1);
    }

    [Fact]
    public async Task Fleet_flag_turned_off_mid_flight_cancels_the_send_as_unconfirmed()
    {
        using var r = new Rig();
        FleetFlags? flags = null;
        r.Link.Reply = async (_, ct) => { flags!.Set(true, false, DateTimeOffset.UtcNow, Self); await Task.Delay(Timeout.Infinite, ct); return null!; };
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff), await FleetSend(r, f => flags = f, Other));
    }
}

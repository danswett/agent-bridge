using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_delayed_signed_Update_now_is_taken_once_and_still_obeys_the_hosts_departure_gate(bool disabled)
    {
        prefs = prefs with { AutoUpdate = false };
        host.On(HostOps.UpdateReport, _ => new { ok = true });
        Departs(disabled ? new UpdateDepartResult(UpdateDepartOutcome.Refused, ManageReason.Disabled) : Committed);
        var pressed = Make.T0 - UpdateProtocol.NowLife - TimeSpan.FromHours(1);
        var ask = new UpdateAsk(Press, UpdateAskKind.Install, Phone, pressed,
            new UpdateNowAsk("0.2.0", null, pressed + UpdateProtocol.NowLife));
        await StartAsync(FakeHost.StatusOf() with { UpdateAsks = [ask] });
        using var reporter = new UpdateReporter(connection, auto, log.Add);

        await Wait.UntilAsync(() => Reports().Any(r => r.Taken?.Contains(Press) == true)
            && (auto.State.Last?.Request == Press || updater.Applied), "the retained dispatch completed");
        await auto.Ask(ask.Kind, ask.Request, ask.At, ask.Now, ask.By);

        Assert.Equal([Press], Departed());
        Assert.Equal(1, updater.Downloads);
        Assert.Equal(!disabled, updater.Applied);
        Assert.DoesNotContain(log, l => l == "update: a press that had lapsed was not carried out");
        if (disabled)
        {
            Assert.Equal(ManageReason.Disabled, auto.State.Last!.Code);
            Assert.Empty(host.Sent(HostOps.Stop));
        }
    }
}

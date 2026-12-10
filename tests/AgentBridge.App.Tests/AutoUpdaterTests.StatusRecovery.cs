using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "Network")]
    public async Task An_accepted_install_reconciles_a_closed_status_pipe_and_rechecks_read_only(bool updateNow, bool readOnly)
    {
        await StartAsync();
        Departs(Committed);
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == 1)
            {
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct())
                {
                    await channel.DisposeAsync();
                }
            }
            return host.Status with { ReadOnly = readOnly ? "read-only now" : null };
        });

        if (updateNow) { await NowAsync(); }
        else { await PressAsync(); }
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the reconnected fake host");
        await TwoIdleTicksAsync();

        Assert.Null(prefs.UpdateRetryAt);
        if (readOnly)
        {
            Assert.False(updater.Applied);
            Assert.Equal((UpdateOutcome.Refused, ManageReason.ReadOnly, Press),
                (auto.State.Last!.Outcome, auto.State.Last.Code, auto.State.Last.Request));
            Assert.Empty(host.Sent(HostOps.Stop));
        }
        else
        {
            Assert.True(updater.Applied);
            Assert.Equal(Press, prefs.UpdateRequest);
            Assert.Single(host.Sent(HostOps.Stop));
            Assert.Equal(updateNow ? [Press] : [], Departed());
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Status_pipe_recovery_does_not_extend_an_Update_now_deadline()
    {
        await StartAsync();
        Departs(Committed);
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == 1)
            {
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct())
                {
                    await channel.DisposeAsync();
                }
            }
            else { time.Advance(UpdateProtocol.NowLife); }
            return host.Status;
        });

        await NowAsync();
        await auto.TickAsync();

        Assert.False(updater.Applied);
        Assert.Equal((UpdateOutcome.Refused, ManageReason.Expired, Press),
            (auto.State.Last!.Outcome, auto.State.Last.Code, auto.State.Last.Request));
        Assert.Empty(Departed());
        Assert.Empty(host.Sent(HostOps.Stop));
    }
}

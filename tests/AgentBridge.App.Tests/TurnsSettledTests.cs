using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Timing reports go when a turn settles, not on a clock (#7700): the app hears of it once per
// update that leaves a settled turn waiting to be reported.
[Trait("Category", "Network")]
public sealed class TurnsSettledTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly FakeTimeProvider clock = new(Make.T0.AddMinutes(10));
    readonly LockedDispatcher ui = new();
    HostConnection connection = null!;
    MainViewModel main = null!;

    public Task InitializeAsync()
    {
        host.Sessions.Add(Make.Session("idle", updated: Make.T0));
        host.On(Ops.SessionReply, _ => new ReplyResult(AnswerOutcome.Delivered));
        host.Start();
        connection = host.Connect(ui, start: false);
        main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, ui, clock), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection, Time = clock }, new UsageViewModel()) { Time = clock };
        connection.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await connection.DisposeAsync();
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_reply_whose_turn_settles_is_announced_once_and_drained_turns_are_not_again()
    {
        var settled = 0;
        main.TurnsSettled += () => Interlocked.Increment(ref settled);
        await Wait.UntilAsync(() => main.AllCards.SingleOrDefault(c => c.Id == "idle")?.Reply is not null, "the session to reply to");
        ui.Post(() =>
        {
            var reply = main.AllCards.Single(c => c.Id == "idle").Reply!;
            reply.Text = "carry on";
            reply.Send();
        });
        await Wait.UntilAsync(() => host.Sent(Ops.SessionReply).Any(), "the reply");

        await host.SendAsync(Events.SessionUpsert, Make.Session("idle", status: SessionStatus.Working, updated: Make.T0.AddMinutes(1)));
        await Wait.UntilAsync(() => TestUi.Read(() => main.AllCards.Single(c => c.Id == "idle").Session.Status == SessionStatus.Working), "working");
        Assert.Equal(0, Volatile.Read(ref settled));

        await host.SendAsync(Events.SessionUpsert, Make.Session("idle", status: SessionStatus.Idle, updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => Volatile.Read(ref settled) == 1, "the settled turn");
        Assert.Single(TestUi.Read(() => main.AllCards.Single(c => c.Id == "idle").Reply!.Turns.Drain()));

        await host.SendAsync(Events.SessionUpsert, Make.Session("idle", status: SessionStatus.Idle, updated: Make.T0.AddMinutes(3), title: "Renamed"));
        await Wait.UntilAsync(() => TestUi.Read(() => main.AllCards.Single(c => c.Id == "idle").Session.UpdatedAt == Make.T0.AddMinutes(3)), "the later update");
        Assert.Equal(1, Volatile.Read(ref settled));
    }
}

using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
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

    sealed class FakeTimingsLink : ITimingsLink
    {
        public List<TurnTiming> Sent { get; } = [];
        public TimeSpan? TimingsDueIn { get; set; }
        public event Action? Changed { add { } remove { } }
        public Task ReportTimingsAsync(Func<IReadOnlyList<TurnTiming>> drain) { Sent.AddRange(drain()); return Task.CompletedTask; }
    }

    // The app's own order (App.StartFleetAsync): the link is made, and reported to, before it has connected to the relay.
    // A turn waiting then is kept, not drained into nothing, and goes once the relay connection is up.
    [Fact]
    public async Task A_turn_waiting_when_the_link_is_made_before_the_relay_connects_goes_once_it_connects()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(7, "octo");
        var gate = new object();
        List<TurnTiming> waiting = [new(1200, 1)];
        var drained = 0;
        var armed = new List<TimeSpan?>();
        IReadOnlyList<TurnTiming> Drain() { lock (gate) { var d = waiting.ToArray(); waiting.Clear(); drained += d.Length; return d; } }
        bool Pending() { lock (gate) { return waiting.Count > 0; } }
        var reports = new TimingReports(Drain, Pending, d => { lock (gate) { armed.Add(d); } }, post: a => a());
        await using var link = new RelayFleetLink(_ => Task.FromResult<RelayAccount?>(new RelayAccount(relay.Url.ToString(), token, "7", "octo")), P256KeyPair.Generate(), "Test PC");

        reports.LinkMade(link);
        Assert.True(Pending());
        lock (gate) { Assert.All(armed, d => Assert.Null(d)); }

        link.Start();
        await Wait.UntilAsync(() => !Pending(), "the waiting turn reported once the relay is up", TimeSpan.FromSeconds(15));
        Assert.Equal(FleetState.Connected, link.State);
        Assert.Equal(1, Volatile.Read(ref drained));
    }

    // A turn that settles while the app is still loading its device key (no relay link yet) is reported when the link is made,
    // not stranded until another turn settles.
    [Fact]
    public void A_turn_settled_before_the_link_is_reported_when_the_link_is_made()
    {
        List<TurnTiming> waiting = [new(1200, 1)];
        var armed = new List<TimeSpan?>();
        var reports = new TimingReports(() => { var d = waiting.ToArray(); waiting.Clear(); return d; }, () => waiting.Count > 0, armed.Add);

        reports.Report();
        Assert.Single(waiting);

        var link = new FakeTimingsLink();
        reports.LinkMade(link);
        Assert.Equal([new TurnTiming(1200, 1)], link.Sent);
        Assert.Empty(waiting);
    }

    // A turn the gate holds is woken when it opens, and the wake is dropped once nothing waits.
    [Fact]
    public void A_report_the_gate_holds_arms_one_wake_for_when_it_opens()
    {
        List<TurnTiming> waiting = [new(900, 1)];
        var armed = new List<TimeSpan?>();
        var link = new FakeTimingsLink { TimingsDueIn = TimeSpan.FromSeconds(40) };
        var reports = new TimingReports(() => [], () => waiting.Count > 0, armed.Add);
        reports.LinkMade(link);
        Assert.Equal(TimeSpan.FromSeconds(40), armed[^1]);

        waiting.Clear();
        reports.Report();
        Assert.Null(armed[^1]);
    }

    sealed class SlowTimingsLink : ITimingsLink
    {
        public List<TaskCompletionSource> Requests { get; } = [];
        // Set as the second request starts, from wherever Report ran it: awaited instead of polling Requests.
        public TaskCompletionSource Retried { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan? TimingsDueIn { get; set; }
        public event Action? Changed { add { } remove { } }
        public Task ReportTimingsAsync(Func<IReadOnlyList<TurnTiming>> drain)
        {
            // Like AppTimings.PostAsync: one request at a time, so a turn settling meanwhile is held.
            if (Requests.Count > 0 && !Requests[^1].Task.IsCompleted) { return Task.CompletedTask; }
            drain();
            var request = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Requests.Add(request);
            if (Requests.Count == 2) { Retried.TrySetResult(); }
            return request.Task;
        }
    }

    // #8832 review: a turn held while an earlier request was still going goes as that request ends, not at the wake armed for
    // a minute later.
    [Fact]
    public async Task A_turn_held_behind_a_request_still_going_is_tried_again_as_it_ends()
    {
        var gate = new object();
        List<TurnTiming> waiting = [new(900, 1)];
        var link = new SlowTimingsLink { TimingsDueIn = TimeSpan.FromSeconds(59) };
        var reports = new TimingReports(() => { lock (gate) { var d = waiting.ToArray(); waiting.Clear(); return d; } }, () => { lock (gate) { return waiting.Count > 0; } }, _ => { });
        reports.LinkMade(link);
        Assert.Single(link.Requests);

        lock (gate) { waiting.Add(new(1100, 1)); }
        reports.Report();
        Assert.Single(link.Requests);

        link.Requests[0].SetResult();
        // The held turn is tried again as the first request ends; the timeout only guards against a hang.
        await link.Retried.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, link.Requests.Count);
        lock (gate) { Assert.Empty(waiting); }
    }
}

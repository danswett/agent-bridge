using AgentBridge.Inbox.Keeper;
using Xunit;

namespace AgentBridge.Host.Tests;

// FABLE-TURNS-REVIEW step 2 and the loop report: the phone is told once per turn when urgent mail, or any mail, stays held behind a headless turn for ten minutes.
public class HeldMailNoticeTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);
    readonly List<(string Session, KeeperTurn? Turn)> open = [];
    readonly List<(string Title, string Body)> told = [];
    readonly HeldMailNotice notice;

    public HeldMailNoticeTests() => notice = new(() => open, due => told.Add(HeldMailNotice.Compose(due)), _ => { });

    static KeeperTurn Turn(string id, int held, int urgent) => new(id, T0.AddMinutes(-30), held, urgent);

    // #8151 review: a keeper's explicit end is not an unknown report. The turn is forgotten, so a notice still waiting drops it; a closed
    // connection, a stale report or a reconnected keeper that has not reported yet keeps it.
    [Fact]
    public void A_turn_its_keeper_ended_is_forgotten_but_an_unknown_report_keeps_it()
    {
        const string session = "6c3f8d2e-1b4a-4f5e-9a7b-2d1c0e9f8a76";
        var request = Guid.NewGuid();
        var channels = new KeeperChannels(s => s == session ? request : null);
        var now = T0;
        var held = new HeldMailNotice(() => HeldMailNotice.Reports([session], channels, now), _ => { }, _ => { });
        var keeper = new KeeperChannelsTests.Chan();
        channels.Registered(request, keeper);
        channels.Report(keeper, KeeperChannelsTests.Turn(request, "t1", held: 2, urgent: 1), now);
        held.Pass(now);
        Assert.True(held.Holds(session, "t1"));

        channels.Report(keeper, KeeperChannelsTests.Turn(request, null), now = T0.AddMinutes(1));
        held.Pass(now);
        Assert.False(held.Holds(session, "t1"));

        channels.Report(keeper, KeeperChannelsTests.Turn(request, "t2", held: 1), now);
        held.Pass(now);
        held.Pass(now = T0.AddMinutes(1) + KeeperTurnReport.Stale);
        Assert.True(held.Holds(session, "t2"));

        keeper.Closing.SetResult();
        held.Pass(now);
        Assert.True(held.Holds(session, "t2"));
        channels.Registered(request, new KeeperChannelsTests.Chan());
        held.Pass(now);
        Assert.True(held.Holds(session, "t2"));
    }

    [Fact]
    public void Urgent_mail_held_ten_minutes_tells_the_phone_once_counted_from_when_it_was_first_seen()
    {
        open.Add(("0123456789abcdef", Turn("t1", 2, 1)));
        notice.Pass(T0);
        notice.Pass(T0.AddMinutes(9));
        Assert.Empty(told);

        notice.Pass(T0.AddMinutes(10));
        notice.Pass(T0.AddMinutes(40));
        Assert.Equal(("Urgent mail is held behind a turn", "Held over 10 min: 01234567"), Assert.Single(told));
    }

    [Fact]
    public void Any_mail_held_ten_minutes_is_told_once_as_a_turn_that_may_be_looping()
    {
        open.Add(("0123456789abcdef", Turn("t1", 5, 0)));
        notice.Pass(T0);
        notice.Pass(T0.AddMinutes(9));
        Assert.Empty(told);

        notice.Pass(T0.AddMinutes(10));
        notice.Pass(T0.AddHours(1));
        Assert.Equal(("A turn may be looping", "Mail held over 10 min, may be looping: 01234567"), Assert.Single(told));
    }

    [Fact]
    public void Urgent_mail_joining_a_turn_already_told_as_looping_is_still_told_as_urgent_once()
    {
        open.Add(("s1", Turn("t1", 1, 0)));
        notice.Pass(T0);
        notice.Pass(T0.AddMinutes(10));
        open[0] = ("s1", Turn("t1", 2, 1));
        notice.Pass(T0.AddMinutes(12));
        notice.Pass(T0.AddMinutes(21));
        Assert.Single(told);

        notice.Pass(T0.AddMinutes(22));
        notice.Pass(T0.AddMinutes(50));
        Assert.Equal(2, told.Count);
        Assert.Equal(("Urgent mail is held behind a turn", "Held over 10 min: s1"), told[1]);
    }

    [Fact]
    public void Urgent_and_looping_turns_due_together_share_one_notice_led_by_urgent()
    {
        open.Add(("aaaa", Turn("t1", 1, 1)));
        open.Add(("bbbb", Turn("t2", 2, 0)));
        notice.Pass(T0);
        notice.Pass(T0.AddMinutes(10));
        Assert.Equal(("Urgent mail is held behind a turn", "Held over 10 min: aaaa; Mail held over 10 min, may be looping: bbbb"), Assert.Single(told));
    }
    [Fact]
    public void A_new_turn_holding_urgent_mail_is_counted_afresh_and_told_again()
    {
        open.Add(("s1", Turn("t1", 1, 1)));
        notice.Pass(T0);
        notice.Pass(T0.AddMinutes(10));
        open[0] = ("s1", Turn("t2", 1, 1));
        notice.Pass(T0.AddMinutes(11));
        notice.Pass(T0.AddMinutes(20));
        Assert.Single(told);

        notice.Pass(T0.AddMinutes(21));
        Assert.Equal(2, told.Count);
    }

    [Fact]
    public void Sessions_due_in_the_same_pass_share_one_notice()
    {
        open.Add(("bbbb", Turn("t1", 1, 1)));
        open.Add(("aaaa", Turn("t2", 3, 2)));
        notice.Pass(T0);
        notice.Pass(T0.AddMinutes(10));
        Assert.Equal(("Urgent mail is held behind 2 turns", "Held over 10 min: aaaa, bbbb"), Assert.Single(told));
    }
    // A keeper that disconnects for a pass reports nothing: the turn is not forgotten, so it is not told again when it reconnects.
    [Fact]
    public void An_unknown_report_keeps_what_the_phone_was_told_and_restarts_the_times()
    {
        open.Add(("s1", Turn("t1", 1, 0)));
        notice.Pass(T0);
        notice.Pass(T0.AddMinutes(10));
        Assert.Single(told);

        open[0] = ("s1", null);
        notice.Pass(T0.AddMinutes(11));
        Assert.True(notice.Holds("s1", "t1"));
        open[0] = ("s1", Turn("t1", 1, 0));
        notice.Pass(T0.AddMinutes(12));
        notice.Pass(T0.AddMinutes(40));
        Assert.Single(told);

        // Urgent mail seen after the gap is timed from when it was seen, not from before the gap.
        open[0] = ("s1", null);
        notice.Pass(T0.AddMinutes(41));
        open[0] = ("s1", Turn("t1", 2, 1));
        notice.Pass(T0.AddMinutes(42));
        notice.Pass(T0.AddMinutes(51));
        Assert.Single(told);
        notice.Pass(T0.AddMinutes(52));
        Assert.Equal(("Urgent mail is held behind a turn", "Held over 10 min: s1"), told[1]);
    }

    [Fact]
    public void A_session_gone_from_the_reports_or_a_turn_with_no_mail_is_forgotten()
    {
        open.Add(("s1", Turn("t1", 1, 0)));
        open.Add(("s2", Turn("t2", 1, 0)));
        notice.Pass(T0);
        open.RemoveAt(0);
        open[0] = ("s2", Turn("t2", 0, 0));
        notice.Pass(T0.AddMinutes(1));
        Assert.False(notice.Holds("s1", "t1"));
        Assert.False(notice.Holds("s2", "t2"));
    }

    // Loop report review: a turn whose urgent mail drained while other mail stays no longer holds urgent mail; an unknown report keeps it.
    [Fact]
    public void A_turn_whose_urgent_mail_drained_no_longer_holds_urgent_mail_but_an_unknown_one_keeps_it()
    {
        open.Add(("s1", Turn("t1", 2, 1)));
        notice.Pass(T0);
        Assert.True(notice.HoldsUrgent("s1", "t1"));

        open[0] = ("s1", null);
        notice.Pass(T0.AddMinutes(1));
        Assert.True(notice.HoldsUrgent("s1", "t1"));

        open[0] = ("s1", Turn("t1", 1, 0));
        notice.Pass(T0.AddMinutes(2));
        Assert.True(notice.Holds("s1", "t1"));
        Assert.False(notice.HoldsUrgent("s1", "t1"));
        Assert.False(notice.HoldsUrgent("s2", "t2"));
    }

    // #8151 review: an unknown report keeps the last known urgency, so a drained turn is not named urgent again before it reports.
    [Fact]
    public void A_drained_turn_stays_not_urgent_through_an_unknown_report()
    {
        open.Add(("s1", Turn("t1", 2, 1)));
        notice.Pass(T0);
        open[0] = ("s1", Turn("t1", 1, 0));
        notice.Pass(T0.AddMinutes(1));
        Assert.False(notice.HoldsUrgent("s1", "t1"));

        open[0] = ("s1", null);
        notice.Pass(T0.AddMinutes(2));
        Assert.True(notice.Holds("s1", "t1"));
        Assert.False(notice.HoldsUrgent("s1", "t1"));
    }

    // #8151 review: ACP turn ids are runtime-local, so a resumed runtime can reuse one; its turn is a new turn, told afresh.
    [Fact]
    public void A_new_runtime_reusing_a_turn_id_is_a_new_turn()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        open.Add(("s1", Turn("t1", 1, 0) with { Epoch = first }));
        notice.Pass(T0);
        notice.Pass(T0.AddMinutes(10));
        Assert.Single(told);

        open[0] = ("s1", null);
        notice.Pass(T0.AddMinutes(11));
        open[0] = ("s1", Turn("t1", 1, 0) with { Epoch = second });
        notice.Pass(T0.AddMinutes(12));
        notice.Pass(T0.AddMinutes(22));
        Assert.Equal(2, told.Count);
    }

    // #8151 review: steering can drain a turn's mail without ending it; the turn stays told once, and holds nothing while drained.
    [Fact]
    public void A_turn_whose_mail_drained_and_came_back_is_not_told_again()
    {
        open.Add(("s1", Turn("t1", 1, 0)));
        notice.Pass(T0);
        notice.Pass(T0.AddMinutes(10));
        Assert.Single(told);

        open[0] = ("s1", Turn("t1", 0, 0));
        notice.Pass(T0.AddMinutes(11));
        Assert.False(notice.Holds("s1", "t1"));
        open[0] = ("s1", Turn("t1", 1, 0));
        notice.Pass(T0.AddMinutes(12));
        notice.Pass(T0.AddMinutes(22));
        Assert.Single(told);
        Assert.True(notice.Holds("s1", "t1"));
    }
}

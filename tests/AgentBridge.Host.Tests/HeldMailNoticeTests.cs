using AgentBridge.Inbox.Keeper;
using Xunit;

namespace AgentBridge.Host.Tests;

// FABLE-TURNS-REVIEW step 2: the phone is told once when urgent mail stays held behind a headless turn for ten minutes.
public class HeldMailNoticeTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);
    readonly List<(string Session, KeeperTurn Turn)> open = [];
    readonly List<(string Title, string Body)> told = [];
    readonly HeldMailNotice notice;

    public HeldMailNoticeTests() => notice = new(() => open, (title, body) => told.Add((title, body)), _ => { });

    static KeeperTurn Turn(string id, int held, int urgent) => new(id, T0.AddMinutes(-30), held, urgent);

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
    public void Mail_that_is_not_urgent_never_tells_the_phone()
    {
        open.Add(("s1", Turn("t1", 5, 0)));
        notice.Pass(T0);
        notice.Pass(T0.AddHours(1));
        Assert.Empty(told);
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
}

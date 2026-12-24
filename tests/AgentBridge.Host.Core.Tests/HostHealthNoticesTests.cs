using AgentBridge.Host.Core.Load;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Core.Watch;
using AnswerOutcome = AgentBridge.Protocol.AnswerOutcome;
using Xunit;

// #6579 (S5c): the R5 evaluators as watch notices for the one digest, and the reply counts that feed "online but not receiving".
public class HostHealthNoticesTests
{
    static readonly DateTimeOffset T = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    static ProcessLoadReport Load(DateTimeOffset at, double cpu) => new(at, new MachineLoad(4, cpu, null), new Dictionary<string, SessionLoad>());

    [Fact]
    public void Cpu_an_update_and_unconfirmed_replies_become_person_only_host_notices()
    {
        var now = T;
        var replies = new ReceiveHealthCounters();
        var health = new HostHealthNotices(() => Load(now, 90), _ => new UpdateRelease("9.9.9", "", ""), replies);
        Assert.Empty(health.Evaluate(now));
        for (var i = 0; i < 3; i++) { replies.Note(now, AnswerOutcome.Unconfirmed); }
        now = T.AddMinutes(61);
        replies.Note(now, AnswerOutcome.Unconfirmed);
        replies.Note(now, AnswerOutcome.Unconfirmed);
        replies.Note(now, AnswerOutcome.Delivered);
        replies.Note(now, AnswerOutcome.Unconfirmed);
        var notices = health.Evaluate(now);
        Assert.All(notices, n => { Assert.Equal(WatchRule.Host, n.Rule); Assert.Null(n.Owner); Assert.Equal("", n.Session); });
        Assert.Equal(
            ["Host CPU has been at or above 85% for 61 minutes.", "A host update has been pending for 61 minutes.",
             "Replies to this host's sessions are not being confirmed."],
            notices.Select(n => n.Text));
    }

    // #9712 review: each notice names its condition, which stays true only while the last pass still saw it.
    [Fact]
    public void A_notice_is_still_true_only_while_its_condition_holds()
    {
        var cpu = 90.0;
        var now = T;
        var health = new HostHealthNotices(() => Load(now, cpu), _ => null, new ReceiveHealthCounters());
        health.Evaluate(now);
        now = T.AddMinutes(6);
        var notice = Assert.Single(health.Evaluate(now));
        Assert.Equal(HostHealthNotices.Cpu, notice.Condition);
        Assert.True(health.StillTrue(notice));
        cpu = 10;
        Assert.Empty(health.Evaluate(now = T.AddMinutes(7)));
        Assert.False(health.StillTrue(notice));
        Assert.False(health.StillTrue(notice with { Condition = null }));
    }

    [Fact]
    public void A_healthy_host_raises_nothing()
    {
        var health = new HostHealthNotices(() => Load(T, 10), _ => null, new ReceiveHealthCounters());
        Assert.Empty(health.Evaluate(T));
        Assert.Empty(health.Evaluate(T.AddHours(2)));
    }

    [Fact]
    public void The_reply_counts_forget_what_is_older_than_ten_minutes_and_stay_bounded()
    {
        var replies = new ReceiveHealthCounters();
        replies.Note(T, AnswerOutcome.Unconfirmed);
        replies.Note(T.AddMinutes(11), AnswerOutcome.Unconfirmed);
        Assert.Equal([T.AddMinutes(11)], replies.Snapshot().Select(r => r.At));
        for (var i = 0; i < 1000; i++) { replies.Note(T.AddMinutes(11), AnswerOutcome.Delivered); }
        Assert.Equal(ReceiveHealthCounters.Kept, replies.Snapshot().Count);
    }

    sealed class Updates : IHostUpdates
    {
        public Func<CancellationToken, Task<UpdateRelease?>> Next = _ => Task.FromResult<UpdateRelease?>(null);
        public int Checks;
        public string? Installed => "1.0.0";
        public string? ReleasesUrl => null;
        public Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken) { Checks++; return Next(cancellationToken); }
        public Task DownloadAsync(UpdateRelease release, Action<int> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public void ApplyAndRestart(UpdateRelease release) { }
    }

    [Fact]
    public async Task The_watch_checks_for_itself_every_half_hour_off_the_pass_and_one_at_a_time()
    {
        var updates = new Updates();
        var answer = new TaskCompletionSource<UpdateRelease?>();
        updates.Next = _ => answer.Task;
        using var checks = new UpdateChecks(updates, _ => { });
        Assert.Null(checks.Read(T));
        Assert.Null(checks.Read(T.AddMinutes(31)));
        answer.SetResult(new("2.0.0", "", ""));
        await checks.Checking;
        Assert.Equal("2.0.0", checks.Read(T.AddMinutes(29))?.Version);
        Assert.Equal(1, updates.Checks);
        updates.Next = _ => Task.FromResult<UpdateRelease?>(null);
        checks.Read(T.AddMinutes(30));
        await checks.Checking;
        Assert.Equal(2, updates.Checks);
        Assert.Null(checks.Read(T.AddMinutes(31)));
    }

    [Fact]
    public async Task With_no_other_caller_a_pending_version_still_raises_the_notice()
    {
        var updates = new Updates { Next = _ => Task.FromResult<UpdateRelease?>(new("2.0.0", "", "")) };
        using var checks = new UpdateChecks(updates, _ => { });
        var health = new HostHealthNotices(() => Load(T, 10), checks.Read);
        Assert.Empty(health.Evaluate(T));
        await checks.Checking;
        Assert.Empty(health.Evaluate(T.AddMinutes(1)));
        await checks.Checking;
        Assert.Equal(["A host update has been pending for 61 minutes."], health.Evaluate(T.AddMinutes(62)).Select(n => n.Text));
        await checks.Checking;
        Assert.Equal(2, updates.Checks);
    }
    [Fact]
    public async Task A_check_that_fails_leaves_the_update_unknown_and_gives_no_update_notice()
    {
        var updates = new Updates { Next = _ => Task.FromResult<UpdateRelease?>(new("2.0.0", "", "")) };
        var logged = new List<string>();
        using var checks = new UpdateChecks(updates, logged.Add);
        var health = new HostHealthNotices(() => Load(T, 10), checks.Read);
        Assert.Empty(health.Evaluate(T));
        await checks.Checking;
        Assert.Empty(health.Evaluate(T.AddMinutes(20)));
        updates.Next = _ => Task.FromException<UpdateRelease?>(new HttpRequestException("feed down"));
        Assert.Empty(health.Evaluate(T.AddMinutes(30)));
        await checks.Checking;
        // Kept, the 2.0.0 seen at T+20 would be 70 minutes pending here and noticed.
        Assert.Empty(health.Evaluate(T.AddMinutes(90)));
        await checks.Checking;
        Assert.Equal(2, logged.Count);
    }

    [Fact]
    public async Task Disposing_cancels_the_check_in_flight_and_starts_no_more()
    {
        var updates = new Updates { Next = async ct => { await Task.Delay(Timeout.Infinite, ct); return null; } };
        var logged = new List<string>();
        var checks = new UpdateChecks(updates, logged.Add);
        checks.Read(T);
        var checking = checks.Checking;
        checks.Dispose();
        await checking;
        checks.Read(T.AddHours(1));
        Assert.Equal(1, updates.Checks);
        Assert.Empty(logged);
    }
}

using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Supervision;
using AgentBridge.Protocol;
using Xunit;

// Design Q1: the host's own notices are system-class mail, filed once per (session, key) and never typed.
public sealed partial class PersonReplyMailboxTests
{
    SystemNotices Notices(Func<string?>? account = null) => new(lane, sessions, account ?? (() => "account"), time);

    [Fact]
    public void A_system_notice_is_filed_once_as_system_mail_rings_and_is_never_typed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var offered = new List<string>();
        lane.Offered += offered.Add;
        var filed = Notices().Notify(S, "review:7369", "Review landed on #7369.");
        Assert.Equal((SystemNoticeOutcome.Filed, (string?)null), (filed.Outcome, filed.Code));
        Assert.Equal([S], offered);
        Assert.Equal(new(SystemNoticeOutcome.Known, null, filed.Id), Notices().Notify(S, "review:7369", "Review landed on #7369."));
        Assert.Equal(SystemNotice.Unavailable("requestReused"), Notices().Notify(S, "review:7369", "Other words."));
        var mail = Assert.Single(Mail());
        Assert.Equal(("system", "system", filed.Id), (mail.Class, mail.Accepted.Header.From, (Guid?)mail.Id));
        // A restart, or a later incarnation of the same session, finds it filed and files nothing more.
        lane.Dispose(); lane = Lane();
        sessions.Process = new(43, time.GetUtcNow());
        Assert.Equal(new(SystemNoticeOutcome.Known, null, filed.Id), Notices().Notify(S, "review:7369", "Review landed on #7369."));
        Assert.Single(Mail());
        Assert.Empty(replier.Typed);
    }

    [Theory, InlineData("off"), InlineData("lowDisk"), InlineData("signedOut"), InlineData("laneOff")]
    public void A_notice_the_mailbox_cannot_take_now_records_nothing_and_files_on_a_later_try(string why)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        string? account = why == "signedOut" ? null : "account";
        if (why == "off") { mode = MessageDeliverySettings.Off; }
        if (why == "lowDisk") { freeDisk = 0; }
        if (why == "laneOff") { laneOn = false; }
        var refused = Notices(() => account).Notify(S, "k", "notice");
        Assert.Equal(SystemNotice.Unavailable(why switch { "off" => "notMailbox", "laneOff" => "laneUnavailable", _ => why }), refused);
        Assert.Empty(Mail());
        // A refusal wrote no record that pins the notice's UUID: the same notice files on the next try.
        (mode, freeDisk, account, laneOn) = (MessageDeliverySettings.All, 2L << 30, "account", true);
        Assert.Equal(SystemNoticeOutcome.Filed, Notices(() => account).Notify(S, "k", "notice").Outcome);
        Assert.Single(Mail());
        Assert.Empty(replier.Typed);
    }

    [Fact]
    public void A_notice_is_ended_only_for_a_session_with_no_process()
    {
        sessions.Process = new(42, null);
        Assert.Equal(SystemNotice.Unavailable("incarnationUnknown"), Notices().Notify(S, "k", "notice"));
        sessions.Process = null;
        Assert.Equal(new(SystemNoticeOutcome.Ended), Notices().Notify(S, "k", "notice"));
        Assert.Equal(SystemNotice.Unavailable("invalidNotice"), Notices().Notify("not a session", "k", "notice"));
        Assert.Empty(Mail());
    }

    // #9742 review: a notice bound to the process it was about is never filed for a later one of the same session.
    [Fact]
    public void A_notice_bound_to_an_observed_process_files_only_while_that_process_is_current()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var observed = Assert.IsType<SessionProcess>(sessions.Process);
        sessions.Process = observed with { Id = observed.Id + 1 };
        Assert.Equal(SystemNotice.Unavailable("incarnationChanged"), Notices().Notify(S, "k", "notice", observed));
        sessions.Process = observed with { StartedAt = observed.StartedAt!.Value.AddSeconds(1) };
        Assert.Equal(SystemNotice.Unavailable("incarnationChanged"), Notices().Notify(S, "k", "notice", observed));
        Assert.Empty(Mail());
        sessions.Process = observed;
        Assert.Equal(SystemNoticeOutcome.Filed, Notices().Notify(S, "k", "notice", observed).Outcome);
    }

    // #7375 review (HWpS8): text that cannot be normalized (an unpaired surrogate) is the documented invalidNotice, not a throw.
    [Fact]
    public void A_notice_whose_text_cannot_be_normalized_is_invalid_and_files_nothing()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Equal(SystemNotice.Unavailable("invalidNotice"), Notices().Notify(S, "k", "half \uD800 a pair"));
        // HdL5L: nor may a key with an unpaired surrogate, whose ID a different malformed key could share.
        Assert.Equal(SystemNotice.Unavailable("invalidNotice"), Notices().Notify(S, "k\uD800", "notice"));
        Assert.Empty(Mail());
        Assert.Equal(SystemNoticeOutcome.Filed, Notices().Notify(S, "k", "notice").Outcome);
    }

    // #9831: scheduler to SystemNotices. Unread mail alone is a measured backlog, its notice reaches the same session, the
    // notice does not add to the backlog, and a session a notice cannot reach is not measured at all.
    [Fact]
    public async Task Unread_mail_alone_is_an_overloaded_backlog_whose_notice_files_and_an_unreachable_session_is_not_measured()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var service = Service();
        for (var i = 0; i < 15; i++) { await Reply(service, "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "message " + i }); }
        var process = Assert.IsType<SessionProcess>(sessions.Process);
        var backlog = lane.Built!.ReadBacklog(S, process);
        Assert.Equal((true, 15), (backlog.Available, backlog.Depth));
        var target = new BacklogPolicyTarget("default", Guid.NewGuid(), Guid.NewGuid(), Guid.Parse(S), Guid.NewGuid());
        var facts = new BacklogPolicyFacts(target, backlog.Depth, backlog.OldestAge, backlog.ObservedAt, true, true);
        Assert.Equal(BacklogPolicySeverity.Overloaded,
            new BacklogPolicy(BacklogPolicySettings.Default, time).Evaluate(BacklogPolicyState.Initial(target), facts).Severity);

        var boundary = new SupervisorNoticeBoundary((session, key, text, observed) => Notices().Notify(session, key, text, observed));
        var identity = new SessionHealthIdentity("default", Guid.NewGuid(), S, Guid.NewGuid(), process);
        Assert.Equal(SupervisorActionOutcome.Requested,
            await boundary.ExecuteAsync(new(Guid.NewGuid(), identity, SupervisorActionKind.NotifyBacklog), default));
        Assert.Equal(SupervisorNoticeBoundary.BacklogText, Assert.Single(Mail(), m => m.Class == "system") is { } notice
            && blobs.TryGetValue(notice.Id, out var blob) ? blob.Body : null);
        Assert.Equal(15, lane.Built!.ReadBacklog(S, process).Depth);

        mode = MessageDeliverySettings.Off;
        Assert.Equal(DeliveryBacklogReason.NotMailbox, lane.Built!.ReadBacklog(S, process).Reason);
        Assert.Equal(SupervisorActionOutcome.Refused,
            await boundary.ExecuteAsync(new(Guid.NewGuid(), identity, SupervisorActionKind.NotifyBacklog), default));
        Assert.Empty(replier.Typed);
    }
}

using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// FABLE step 9: a headless turn left open with mail held and nothing running is cancelled by the host after 10 minutes, once.
public sealed class StuckTurnCancelServiceTests
{
    const string Id = "6bae8de9-7ff1-4e9a-8d33-f68effa5e7be";
    static readonly Guid Epoch = Guid.Parse("0f8b7f7e-3c1a-4d2e-9b6a-5d4c3b2a1908");
    static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-16T20:00:00Z");

    sealed class Rig
    {
        public readonly FakeTimeProvider Time = new(Start);
        public Session Row = Make(SessionStatus.Idle);
        public KeeperTurn? Turn = new("t1", Start, 2, 0, Epoch);
        public bool Owned = true, Enabled = true, Read = true;
        public AnswerOutcome Answer = AnswerOutcome.Queued;
        public readonly List<(string Session, Guid Key, string Turn, Guid Epoch, Origin Origin)> Cancels = [];
        public readonly List<string> Logs = [];
        public readonly StuckTurnCancelService Service;

        public Rig() => Service = new(() => [(Row, Read)], _ => Owned, (_, _) => Turn, () => Enabled, (s, k, t, e, o) =>
        {
            Cancels.Add((s, k, t, e, o));
            return new ReplyResult(Answer);
        }, Time, Logs.Add);

        public void After(TimeSpan by) { Time.Advance(by); Service.Pass(); }
    }

    static Session Make(SessionStatus status, Background? background = null, Question? question = null) => new()
    {
        Id = Id, Agent = AgentKind.Copilot, Status = status, Question = question,
        StatusSince = Start, UpdatedAt = Start, Activity = new() { Background = background },
    };

    [Fact]
    public void A_turn_open_with_mail_held_and_nothing_running_is_cancelled_by_the_host_after_the_hold_and_only_once()
    {
        var rig = new Rig();
        rig.After(TimeSpan.Zero);
        rig.After(StuckTurnCancelService.Hold - TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Cancels);
        rig.After(TimeSpan.FromSeconds(1));
        var cancel = Assert.Single(rig.Cancels);
        Assert.Equal((Id, "t1", Epoch), (cancel.Session, cancel.Turn, cancel.Epoch));
        Assert.Equal(new Origin(OriginKind.Host, "local", null), cancel.Origin);
        Assert.Equal(StuckTurnCancelService.Key(Id, "t1", Epoch), cancel.Key);
        rig.After(StuckTurnCancelService.Hold);
        Assert.Single(rig.Cancels);
        Assert.Contains(rig.Logs, l => l.Contains("stuck turn: 6bae8de9 turn t1") && l.Contains("cancel Queued"));
    }

    [Fact]
    public void A_session_whose_transcript_read_failed_is_never_cancelled_and_its_hold_starts_once_the_read_succeeds()
    {
        // #10267 Q33: a failed replay keeps the last good build, so its Idle is not evidence the turn is stuck.
        var rig = new Rig { Read = false };
        rig.After(TimeSpan.Zero);
        rig.After(TimeSpan.FromHours(1));
        Assert.Empty(rig.Cancels);
        rig.Read = true;
        rig.After(TimeSpan.FromMinutes(1));
        rig.After(StuckTurnCancelService.Hold - TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Cancels);
        rig.After(TimeSpan.FromSeconds(1));
        Assert.Single(rig.Cancels);
    }

    [Fact]
    public void Running_work_or_a_question_restarts_the_hold_and_a_looping_agent_is_never_cancelled()
    {
        var rig = new Rig();
        rig.After(TimeSpan.Zero);
        rig.Row = Make(SessionStatus.Idle, background: new() { Agents = 1 });
        for (var i = 0; i < 30; i++) { rig.After(TimeSpan.FromMinutes(1)); }
        // A shell aged out of Activity.Background (past 4 h) may still run: still not quiet.
        rig.Row = Make(SessionStatus.Idle) with { BackgroundUnaged = new() { Shells = 1 } };
        for (var i = 0; i < 11; i++) { rig.After(TimeSpan.FromMinutes(1)); }
        // #10267 Q35: Copilot can end the main turn while a sync task agent still runs (no background count): still not quiet.
        rig.Row = Make(SessionStatus.Idle) with { Subagents = [new() { Id = "a1", Kind = SubagentKind.Task, Status = SubagentStatus.Working }] };
        for (var i = 0; i < 11; i++) { rig.After(TimeSpan.FromMinutes(1)); }
        rig.Row = Make(SessionStatus.Working) with { StatusSince = Start };
        rig.After(TimeSpan.FromMinutes(1));
        rig.Row = Make(SessionStatus.Idle, question: new() { Id = "q", Kind = QuestionKind.Approval, Message = "?", AskedAt = Start });
        rig.After(TimeSpan.FromMinutes(11));
        Assert.Empty(rig.Cancels);
        // Quiet again: a fresh 10 minutes from now.
        rig.Row = Make(SessionStatus.Idle);
        rig.After(TimeSpan.Zero);
        rig.After(StuckTurnCancelService.Hold - TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Cancels);
        rig.After(TimeSpan.FromSeconds(1));
        Assert.Single(rig.Cancels);
    }

    [Fact]
    public void No_held_mail_no_fresh_report_a_session_not_inbox_owned_or_the_setting_off_cancels_nothing()
    {
        foreach (var setup in new Action<Rig>[]
        {
            r => r.Turn = r.Turn! with { Held = 0 },
            r => r.Turn = null,
            r => r.Turn = r.Turn! with { Epoch = null },
            r => r.Owned = false,
            r => r.Enabled = false,
        })
        {
            var rig = new Rig();
            setup(rig);
            rig.After(TimeSpan.Zero);
            rig.After(TimeSpan.FromHours(1));
            Assert.Empty(rig.Cancels);
        }
    }

    [Fact]
    public void A_busy_inbox_is_tried_again_and_a_new_turn_is_watched_afresh()
    {
        var rig = new Rig { Answer = AnswerOutcome.Busy };
        rig.After(TimeSpan.Zero);
        rig.After(StuckTurnCancelService.Hold);
        rig.Answer = AnswerOutcome.Delivered;
        rig.After(StuckTurnCancelService.Poll);
        Assert.Equal(2, rig.Cancels.Count);
        rig.After(StuckTurnCancelService.Poll);
        Assert.Equal(2, rig.Cancels.Count);
        rig.Turn = new("t2", rig.Time.GetUtcNow(), 1, 0, Epoch);
        rig.After(TimeSpan.Zero);
        rig.After(StuckTurnCancelService.Hold - TimeSpan.FromSeconds(1));
        Assert.Equal(2, rig.Cancels.Count);
        rig.After(TimeSpan.FromSeconds(1));
        Assert.Equal("t2", rig.Cancels[^1].Turn);
    }

    // #7705 (B9): a pass says when it next has a cancel to make, so the loop wakes for it rather than every Poll.
    [Fact]
    public void A_pass_returns_its_nearest_cancel_deadline()
    {
        var rig = new Rig();
        Assert.Equal(StuckTurnCancelService.Hold, rig.Service.Pass());
        rig.Time.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(TimeSpan.FromMinutes(6), rig.Service.Pass());
        rig.Answer = AnswerOutcome.Busy;
        rig.Time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(TimeSpan.Zero, rig.Service.Pass());
        rig.Answer = AnswerOutcome.Queued;
        Assert.Null(rig.Service.Pass());
        rig.Turn = null;
        Assert.Null(rig.Service.Pass());
    }

    // #10771: while the Chief wakes held behind a turn cannot be counted, nothing is cancelled, and the hold starts again once they can be.
    [Fact]
    public void A_turn_whose_held_wakes_cannot_be_counted_is_never_cancelled()
    {
        var rig = new Rig();
        int? wakes = null;
        rig.Service.HostWakesHeld = _ => wakes;
        rig.After(TimeSpan.Zero);
        rig.After(StuckTurnCancelService.Hold + TimeSpan.FromMinutes(5));
        Assert.Empty(rig.Cancels);
        wakes = 0;
        rig.After(TimeSpan.Zero);
        rig.After(StuckTurnCancelService.Hold - TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Cancels);
        rig.After(TimeSpan.FromSeconds(1));
        Assert.Single(rig.Cancels);
    }
}
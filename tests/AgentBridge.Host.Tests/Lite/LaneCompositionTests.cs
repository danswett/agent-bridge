using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using AgentBridge.Host.Fleet.Grants;
using System.Text.Json;

namespace AgentBridge.Host.Tests;

public sealed class LaneCompositionTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "lane-comp-" + Guid.NewGuid().ToString("N"));
    readonly List<string> log = [];
    readonly FakeTimeProvider clock = new();
    bool flag = true, kill = true, unreadable;
    (bool? Idle, bool? Empty) screen = (true, true);
    Func<DeliveryJournal>? open;

    sealed class Replier : ISessionReplier
    {
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
        {
            if (request.StillCurrent?.Invoke() != true) { return Task.FromResult(new ReplyResult(AnswerOutcome.Refused)); }
            _ = request.HandoffText!();
            return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        }
    }

    public LaneCompositionTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);

    LaneComposition Create(Func<DeliveryJournal>? openPriority = null, bool recover = false, DeliveryGate? gate = null) => new(
        () => unreadable ? throw new IOException("settings") : new AgentMessagingSettings { Remote = AgentMessagingSettings.OwnAccount, RemoteSet = true, LaneDelivery = flag },
        () => kill, gate ?? new DeliveryGate(clock), new Replier(), new LaneScreens((_, _) => Task.FromResult(screen), clock), root, log.Add, clock, open, openPriority ?? open,
        recovery: recover ? _ => (() => true, () => false) : null);

    static DeliveryJournal Memory() => new(new byte[32], _ => { }, _ => { });
    static DeliveryHeader Header(string id) => new("owner:user", id, null, DateTimeOffset.UnixEpoch, "normal", 0);

    [Theory, InlineData(false, 1, 60), InlineData(true, 4, 60), InlineData(true, 1, 1441)]
    public void Priority_issuance_refuses_nonperson_or_excessive_caps_without_an_issue_record(bool person, int hourly, int minutes)
    {
        var records = new List<byte[]>();
        open = () => new(new byte[32], records.Add, log.Add);
        using var lane = Create();
        Assert.ThrowsAny<Exception>(() => lane.ChangePriority("priority.issue",
            JsonSerializer.SerializeToElement(new { principal = "agent", hourly, minutes }), () => "person",
            new(new string('a', 32), "profile"), () => person));
        Assert.Empty(records);
    }

    // Audit item 5: with no pump the lane's own doubt names the stop, keeps its first time, and clears when the worker is proven gone.
    [Fact]
    public void Without_a_pump_a_worker_doubt_reports_delivery_stopped_since_it_began_until_the_worker_exits()
    {
        open = Memory;
        var gate = new DeliveryGate(clock);
        using var lane = Create(gate: gate);
        Assert.Null(lane.DeliveryStopped);
        var worker = new TaskCompletionSource();
        gate.MarkWorkerUncertain(worker.Task);
        var since = clock.GetUtcNow();
        Assert.Equal(("worker", since), lane.DeliveryStopped);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(("worker", since), lane.DeliveryStopped);
        flag = false;
        Assert.Null(lane.DeliveryStopped);
        flag = true;
        worker.SetResult();
        Assert.Null(lane.DeliveryStopped);
        gate.MarkWorkerUncertain(null);
        Assert.Equal(("worker", clock.GetUtcNow()), lane.DeliveryStopped);
    }

    // The stop is stamped by the admission that met the doubt, not by a later health read.
    [Fact]
    public void An_offer_that_meets_lane_doubt_stamps_the_stop_time_before_any_health_read()
    {
        open = Memory;
        var gate = new DeliveryGate(clock);
        using var lane = Create(gate: gate);
        gate.MarkWorkerUncertain(null);
        var since = clock.GetUtcNow();
        lane.Offer(Guid.NewGuid(), "t", new("user"), "body", () => true);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(("worker", since), lane.DeliveryStopped);
    }

    [Fact]
    public void Restart_preserves_body_history_without_quarantining_a_fresh_person_issue()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var receiver = new GrantAudience(new string('a', 32), "profile");
        var issue = JsonSerializer.SerializeToElement(new { principal = "agent", hourly = 1, minutes = 60 });
        using (var first = Create())
        {
            first.Offer(Guid.NewGuid(), "t", new("agent"), "body", () => true);
            first.ChangePriority("priority.issue", issue, () => "person", receiver, () => true);
        }
        using var restarted = Create();
        Assert.Contains("no-capability", restarted.Offer(Guid.NewGuid(), "t", new("agent"), "new body", () => true,
            priority: new("urgent", "stop stale work"), receiver: receiver).Reason);
        Assert.IsType<PriorityCapability>(restarted.ChangePriority("priority.issue", issue, () => "person", receiver, () => true));
    }

    [Fact]
    public void A_person_can_revoke_an_existing_capability_while_lane_delivery_is_off()
    {
        var records = new List<byte[]>();
        open = () => new(new byte[32], records.Add, log.Add);
        using var lane = Create();
        var receiver = new GrantAudience(new string('a', 32), "profile");
        var cap = Assert.IsType<PriorityCapability>(lane.ChangePriority("priority.issue",
            JsonSerializer.SerializeToElement(new { principal = "agent", hourly = 1, minutes = 60 }), () => "person", receiver, () => true));
        flag = false;
        lane.ChangePriority("priority.revoke", JsonSerializer.SerializeToElement(new { id = cap.Id }), () => "person", receiver, () => true);
        Assert.Equal("revoked", JsonSerializer.Deserialize<DeliveryJournalRecord>(records[^1], ProtocolJson.Options)!.Reason);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Without_the_flag_and_liteKill_nothing_is_built_and_nothing_is_written(bool laneFlag, bool liteKillOn)
    {
        (flag, kill) = (laneFlag, liteKillOn);
        using var lane = Create();
        Assert.Equal(LaneStatus.Off, lane.Resolve().Status);
        Assert.Equal(DeliveryOfferState.Refused, lane.Offer(Guid.NewGuid(), "t", new("user"), "body", () => true).State);
        Assert.False(lane.HasPending("t"));
        Assert.Null(lane.Status(Guid.NewGuid(), "t", new("user")));
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public void Queue_reads_never_build_a_lane_and_hide_it_when_disabled()
    {
        var opens = 0;
        open = () => { opens++; return Memory(); };
        using var lane = Create(openPriority: Memory);
        Assert.False(lane.ReadQueue("t").Available);
        Assert.Equal(0, opens);
        lane.Offer(Guid.NewGuid(), "t", new("user"), "body", () => true);
        Assert.Equal(1, opens);
        Assert.Single(lane.ReadQueue("t").Messages);
        flag = false;
        Assert.False(lane.ReadQueue("t").Available);
        Assert.Equal(1, opens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Queue_reads_survive_real_journal_restart_without_opening_or_changing_delivery_state(bool missingPayload)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var saved = new DeliveryQueueItem(Guid.NewGuid(), "t", "t", new("user"), "first line second line",
            "account", new(42, DateTimeOffset.UnixEpoch), clock.GetUtcNow());
        using (var original = Create(recover: true))
        {
            Assert.Equal(DeliveryOfferState.Queued, original.Offer(saved.Request, "t", saved.Sender,
                saved.Body, () => true, preview: "first line", durable: saved).State);
            Assert.True(original.ReadQueue("t").Durable);
            Assert.Equal("first line", Assert.Single(original.ReadQueue("t").Messages).Preview);
        }
        if (missingPayload) { File.Delete(Path.Combine(root, "delivery-queue", saved.Request.ToString("N") + ".bin")); }
        var journal = Path.Combine(root, "delivery.jsonl");
        var before = File.ReadAllBytes(journal);
        using var restarted = Create(recover: true);
        Assert.False(restarted.ReadQueue("t").Available);
        Assert.Equal(LaneStatus.Ready, restarted.Resolve().Status);
        var queue = restarted.ReadQueue("t");
        Assert.Equal(!missingPayload, queue.Durable);
        Assert.Equal(before, File.ReadAllBytes(journal));
        if (missingPayload) { Assert.Empty(queue.Messages); return; }
        Assert.Equal((saved.Request.ToString("D"), saved.Body),
            (Assert.Single(queue.Messages).Request, queue.Messages[0].Preview));
        Assert.Equal(saved.Body, Assert.Single(restarted.ReadQueue("t", request: saved.Request.ToString("D")).Messages).Text);
        Assert.Equal(DeliveryOfferState.Queued, restarted.Status(saved.Request, "t", saved.Sender)!.State);
        Assert.Equal(before, File.ReadAllBytes(journal));
        flag = false;
        Assert.False(restarted.ReadQueue("t").Available);
    }

    [Fact]
    public void A_reoffer_after_host_restart_neither_duplicates_nor_drops_a_queued_message()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        DeliveryQueueItem Item(string body) => new(Guid.NewGuid(), "t", "t", new("user"), body,
            "account", new(42, DateTimeOffset.UnixEpoch), clock.GetUtcNow());
        var first = Item("first"); var second = Item("second");
        using (var original = Create(recover: true))
        {
            foreach (var item in new[] { first, second })
            { Assert.Equal(DeliveryOfferState.Queued, original.Offer(item.Request, "t", item.Sender, item.Body, () => true, durable: item).State); }
        }
        using var restarted = Create(recover: true);
        Assert.Equal(LaneStatus.Ready, restarted.Resolve().Status);
        var journal = Path.Combine(root, "delivery.jsonl");
        var before = File.ReadAllBytes(journal);
        // The relay reoffers an unacknowledged head after the host restarts; the journal binding answers it.
        Assert.Equal(DeliveryOfferState.Queued, restarted.Offer(first.Request, "t", first.Sender, first.Body, () => true, durable: first).State);
        Assert.Equal(DeliveryOfferState.Refused, restarted.Offer(first.Request, "t", first.Sender, "changed", () => true,
            durable: first with { Body = "changed" }).State);
        Assert.Equal(before, File.ReadAllBytes(journal));
        Assert.Equal(new[] { first.Request, second.Request }.Select(r => r.ToString("D")),
            restarted.ReadQueue("t").Messages.Select(m => m.Request));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(root, "delivery-queue")).Length);
        Assert.Equal(DeliveryOfferState.Queued, restarted.Status(second.Request, "t", second.Sender)!.State);
    }

    [Fact]
    public void The_real_journal_opens_once_with_its_private_key_and_observers_never_build_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var lane = Create();
        Assert.False(lane.HasPending("t"));
        Assert.Empty(Directory.GetFileSystemEntries(root));
        var first = lane.Resolve();
        Assert.Equal(LaneStatus.Ready, first.Status);
        Assert.Same(first.Scheduler, lane.Resolve().Scheduler);
        Assert.Single(Directory.GetFiles(root, "delivery.key", SearchOption.TopDirectoryOnly));
    }

    [WindowsFact("restart recovery uses Windows journal custody")]
    public async Task Restart_restores_a_queued_body_but_waits_for_fresh_authority_before_handoff()
    {
        var saved = new DeliveryQueueItem(Guid.NewGuid(), "t", "t", new("user"), "survive restart",
            "account", new(42, DateTimeOffset.UnixEpoch), clock.GetUtcNow());
        using (var original = Create(recover: true))
        {
            Assert.Equal(DeliveryOfferState.Queued, original.Offer(saved.Request, "t", saved.Sender,
                saved.Body, () => true, durable: saved).State);
        }
        var current = false;
        var sent = new List<string>();
        using var restarted = new LaneComposition(
            () => new AgentMessagingSettings { LaneDelivery = true }, () => true, new DeliveryGate(clock),
            new CapturingReplier(sent), new LaneScreens((_, _) => Task.FromResult(screen), clock), root, log.Add, clock,
            recovery: _ => (() => current, () => false));
        var scheduler = Assert.IsType<DeliveryLaneScheduler>(restarted.Resolve().Scheduler);
        Assert.Equal(saved.Body, Assert.Single(restarted.ReadQueue("t", request: saved.Request.ToString("D")).Messages).Text);
        await restarted.Screens.RefreshAsync("t");
        await scheduler.DeliverNextAsync("t");
        Assert.Empty(sent);
        Assert.True(restarted.HasPending("t"));

        current = true;
        await restarted.Screens.RefreshAsync("t");
        await scheduler.DeliverNextAsync("t");

        Assert.Contains(saved.Body, Assert.Single(sent), StringComparison.Ordinal);
        Assert.False(restarted.HasPending("t"));
    }

    // #6403: before, the cut append made every restart refuse lane delivery and stranded the accepted body behind it.
    [WindowsFact("restart recovery uses Windows journal custody")]
    public void A_torn_journal_tail_after_an_accepted_message_does_not_disable_restart_recovery()
    {
        var saved = new DeliveryQueueItem(Guid.NewGuid(), "t", "t", new("user"), "survive a torn tail",
            "account", new(42, DateTimeOffset.UnixEpoch), clock.GetUtcNow());
        using (var original = Create(recover: true))
        {
            Assert.Equal(DeliveryOfferState.Queued, original.Offer(saved.Request, "t", saved.Sender,
                saved.Body, () => true, durable: saved).State);
        }
        var journal = Path.Combine(root, "delivery.jsonl");
        var complete = File.ReadAllBytes(journal);
        File.AppendAllText(journal, "{\"session\":\"t\",\"header\":{\"from\":");
        using var restarted = Create(recover: true);
        Assert.Equal(LaneStatus.Ready, restarted.Resolve().Status);
        Assert.Equal(complete, File.ReadAllBytes(journal));
        Assert.Equal(saved.Body, Assert.Single(restarted.ReadQueue("t", request: saved.Request.ToString("D")).Messages).Text);
        Assert.Equal(DeliveryOfferState.Queued, restarted.Status(saved.Request, "t", saved.Sender)!.State);
    }

    sealed class CapturingReplier(List<string> sent) : ISessionReplier
    {
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
        {
            if (request.StillCurrent?.Invoke() != true) { return Task.FromResult(new ReplyResult(AnswerOutcome.Refused)); }
            sent.Add(request.HandoffText!());
            return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        }
    }

    [Fact]
    public void A_journal_that_cannot_open_refuses_for_the_run_even_after_the_flag_cycles_and_logs_once()
    {
        var attempts = 0;
        open = () => attempts++ == 0 ? throw new InvalidDataException("secret path C:\\x") : Memory();
        using var lane = Create();
        var refused = lane.Resolve();
        Assert.Equal(LaneStatus.Refused, refused.Status);
        flag = false; Assert.Equal(LaneStatus.Off, lane.Resolve().Status);
        flag = true; Assert.Equal(LaneStatus.Refused, lane.Resolve().Status);
        Assert.Equal(1, attempts);
        Assert.Equal(DeliveryOfferState.Refused, lane.Offer(Guid.NewGuid(), "t", new("user"), "body", () => true).State);
        var line = Assert.Single(log);
        Assert.DoesNotContain("secret", line + refused.Reason);
    }

    [Fact]
    public async Task Notices_reach_subscribers_in_order_after_the_scheduler_lock_with_the_journal_state_and_a_failing_subscriber_is_isolated()
    {
        open = Memory;
        using var lane = Create();
        var received = new List<LaneNoticeEvent>();
        var release = new ManualResetEventSlim();
        var done = new TaskCompletionSource();
        lane.Notices += _ => throw new InvalidOperationException("boom");
        lane.Notices += e => { Assert.True(release.Wait(TimeSpan.FromSeconds(10))); lock (received) { received.Add(e); } done.TrySetResult(); };
        var scheduler = lane.Resolve().Scheduler!;
        var revoked = false;
        var id = Guid.NewGuid();
        lane.Offer(id, "t", new("user"), "b", () => true, () => revoked);
        revoked = true;
        await scheduler.DeliverNextAsync("t");
        lock (received) { Assert.Empty(received); }
        release.Set();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var notice = Assert.Single(received);
        Assert.Equal("t", notice.Notice.Target);
        Assert.Equal(DeliveryState.Dropped, notice.State);
        Assert.Equal(DeliveryNoticeCause.RevokedAuthority, notice.Notice.Cause);
        Assert.False(notice.JournalUncertain);
        Assert.Contains(log, l => l.Contains("subscriber failed (InvalidOperationException)") && !l.Contains("boom"));
    }

    [Fact]
    public void An_accepted_offer_raises_Offered_after_the_scheduler_returns_and_observers_see_it_pending()
    {
        open = Memory;
        screen = (false, true);
        using var lane = Create();
        var woken = new List<string>();
        lane.Offered += woken.Add;
        var request = Guid.NewGuid(); var sender = new DeliverySender("user");
        Assert.Equal(DeliveryOfferState.Pending, lane.Offer(request, "t", sender, "body", () => true).State);
        Assert.Equal(["t"], woken);
        Assert.True(lane.HasPending("t"));
        Assert.Equal(DeliveryOfferState.Pending, lane.Status(request, "t", sender)!.State);
        Assert.False(lane.Uncertain);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_offer_made_while_enabled_is_not_handed_off_after_the_flag_or_liteKill_goes_off(bool liteKillOff)
    {
        open = Memory;
        using var lane = Create();
        var scheduler = lane.Resolve().Scheduler!;
        Assert.Equal(DeliveryOfferState.Pending, lane.Offer(Guid.NewGuid(), "t", new("user"), "body", () => true).State);
        if (liteKillOff) { kill = false; } else { flag = false; }
        Assert.Equal(LaneStatus.Off, lane.Resolve().Status);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync("t"));
        Assert.True(lane.HasPending("t"));
    }

    // #8082 review: turning the lane off, or settings that cannot be read, does not deliver the built lane's accepted mail, so a conversion
    // to headless still counts and fences it; with the settings unreadable it refuses.
    [Fact]
    public void A_conversion_to_headless_still_counts_the_built_lane_when_the_lane_is_off_or_its_settings_cannot_be_read()
    {
        open = Memory;
        using var lane = Create();
        Assert.Equal(DeliveryOfferState.Pending, lane.Offer(Guid.NewGuid(), "t", new("user"), "body", () => true).State);
        flag = false;
        Assert.Equal(("the session still has 1 message(s) waiting for its console; try again once they are delivered", null), lane.HoldForHeadless("t"));
        unreadable = true;
        Assert.Equal(("the session's waiting console mail could not be read; try again later", null), lane.HoldForHeadless("t"));
        unreadable = false;
        var (refusal, hold) = lane.HoldForHeadless("idle");
        Assert.Null(refusal);
        hold!.Dispose();
    }

    // #8020 review: after a restart with the lane off nothing is built, but the last run's saved mail may still wait; a conversion that
    // cannot count it refuses, and with nothing saved it goes.
    [Fact]
    public void A_conversion_to_headless_after_a_restart_with_the_lane_off_refuses_while_saved_mail_waits()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var saved = new DeliveryQueueItem(Guid.NewGuid(), "t", "t", new("user"), "body", "account", new(42, DateTimeOffset.UnixEpoch), clock.GetUtcNow());
        using (var original = Create(recover: true))
        {
            Assert.Equal(DeliveryOfferState.Queued, original.Offer(saved.Request, "t", saved.Sender, saved.Body, () => true, durable: saved).State);
        }
        flag = false;
        using (var restarted = Create(recover: true))
        {
            var (refusal, hold) = restarted.HoldForHeadless("t");
            Assert.Equal(("console mail saved before the host restarted still waits while lane delivery is off; turn lane delivery on to deliver it, then try again", null), (refusal, hold));
        }
        File.Delete(Path.Combine(root, "delivery-queue", saved.Request.ToString("N") + ".bin"));
        using var cleared = Create(recover: true);
        var (none, held) = cleared.HoldForHeadless("t");
        Assert.Null(none);
        held?.Dispose();
    }
}
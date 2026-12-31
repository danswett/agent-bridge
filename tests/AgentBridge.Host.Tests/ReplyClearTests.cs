using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ReplyClearTests
{
    const string Id = "99999999-9999-4999-8999-999999999999";

    [Theory, Trait("Category", "Network")]
    [InlineData(false, "same")]
    [InlineData(true, "same")]
    [InlineData(false, "reconnect")]
    [InlineData(true, "reconnect")]
    [InlineData(false, "revoked")]
    [InlineData(true, "revoked")]
    [InlineData(false, "generation")]
    [InlineData(true, "generation")]
    [InlineData(false, "sender")]
    [InlineData(true, "sender")]
    [InlineData(false, "target")]
    [InlineData(true, "target")]
    [InlineData(false, "command")]
    [InlineData(true, "command")]
    [InlineData(false, "text")]
    [InlineData(true, "text")]
    [InlineData(false, "approval")]
    [InlineData(true, "approval")]
    [InlineData(true, "approval-after-resend")]
    [InlineData(false, "expired")]
    [InlineData(true, "expired")]
    public async Task Signed_clear_redispatch_recovers_only_the_same_current_authority_without_retyping(bool inFlight, string change)
    {
        await using var h = await Harness.Create();
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "fixture");
        var host = await relay.ConnectAsync(token, "Host", "host");
        var phone = await relay.ConnectAsync(token, "Phone", "pwa");
        var store = new TrustedPeerStore(Path.Combine(h.Folder, "replay-trust"), host.Key.Public, () => host.Relay.AccountId);
        store.Reset();
        void Pin() => store.Put(phone.Key.Public, TrustedPeerStore.Person, DateTimeOffset.UtcNow.AddHours(1));
        Pin();
        using var trust = new RemoteAuthorization(true, store);
        trust.Attach(host.Hub);
        var approved = true;
        var confirmationTime = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var verifier = new ReplyClearConfirmations(host.Key, ReplyClear.Confirm, () => approved ? new[] { phone.Id } : [], time: confirmationTime) { Trust = trust };
        verifier.Attach(host.Relay);
        var service = new SessionService(h.Source, new MachineInfo(host.Id, "Host", "windows", "0.1.0"), replies: h.Replier)
        { ReplyClear = verifier };
        var ingress = trust.Handler(service);
        var channels = new Dictionary<string, SecureChannel>();
        host.Hub.Handler = (c, op, data) => { channels[c.PeerId] = c; return ingress(c, op, data); };
        var channel = await phone.Hub.OpenAsync(host.Id, TimeSpan.FromSeconds(10));
        await channel.RequestAsync(Ops.Hello, new { });
        var request = Guid.NewGuid().ToString();
        SignedCommand Sign(string shown) => SignedCommands.Sign(phone.Key, host.Key.Public, new CommandBody
        {
            V = 1, Action = ReplyClear.Action, Request = request,
            Principal = new() { Kind = "user", Device = phone.Id },
            Target = new() { Machine = host.Id, Session = Id, Shown = shown }, To = host.Id,
            IssuedAt = confirmationTime.GetUtcNow().ToUnixTimeSeconds(), ExpiresAt = confirmationTime.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds(),
        });
        var signed = Sign(ComposerInput.From(h.Draft).Digest);
        var wire = JsonSerializer.SerializeToElement(new { id = Id, request, text = "go on", clear = signed }, ProtocolJson.Options);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (inFlight) h.AfterClear = async () => { entered.SetResult(); await release.Task; };
        // The real handler supplies fresh ingress closures, and SessionService supplies fresh verifier closures.
        var hostChannel = channels[phone.Id];
        var first = ingress(hostChannel, Ops.SessionReply, wire);
        if (inFlight) await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        else Assert.Equal(AnswerOutcome.Delivered, Assert.IsType<ReplyResult>(await first).Outcome);
        var replayWire = change switch
        {
            "target" => JsonSerializer.SerializeToElement(new { id = Guid.NewGuid().ToString(), request, text = "go on", clear = signed }, ProtocolJson.Options),
            "command" => JsonSerializer.SerializeToElement(new { id = Id, request, text = "go on", clear = Sign(ComposerInput.From("other draft").Digest) }, ProtocolJson.Options),
            "text" => JsonSerializer.SerializeToElement(new { id = Id, request, text = "send twice", clear = signed }, ProtocolJson.Options),
            _ => wire,
        };
        if (change is "revoked" or "generation")
        {
            store.Revoke(phone.Key.Public);
            if (change == "generation") Pin();
        }
        if (change is "generation" or "reconnect")
        {
            var renewed = await phone.Hub.OpenAsync(host.Id, TimeSpan.FromSeconds(10));
            await renewed.RequestAsync(Ops.Hello, new { });
            hostChannel = channels[phone.Id];
        }
        if (change == "approval") approved = false;
        if (change == "expired") confirmationTime.Advance(TimeSpan.FromMinutes(6));
        Task<object?> replay;
        if (change == "sender")
        {
            var other = await relay.ConnectAsync(token, "Other", "pwa");
            store.Put(other.Key.Public, TrustedPeerStore.Person, DateTimeOffset.UtcNow.AddHours(1));
            var otherChannel = await other.Hub.OpenAsync(host.Id, TimeSpan.FromSeconds(10));
            await otherChannel.RequestAsync(Ops.Hello, new { });
            replay = ingress(channels[other.Id], Ops.SessionReply, replayWire);
        }
        else replay = ingress(hostChannel, Ops.SessionReply, replayWire);
        if (change == "approval-after-resend") approved = false;
        release.TrySetResult();
        ReplyResult? result = null;
        try { result = Assert.IsType<ReplyResult>(await replay); }
        catch (InvalidOperationException e) when (change is "revoked" or "generation")
        { Assert.Equal("the peer is not authorized", e.Message); }
        var original = Assert.IsType<ReplyResult>(await first);
        if (change is "same" or "reconnect")
        {
            Assert.Equal(original, result);
            Assert.Equal("unfinished draft", result!.Cleared!.Text);
            Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        }
        else if (result is not null)
        {
            Assert.Equal(AnswerOutcome.Refused, result.Outcome);
            Assert.Null(result.Cleared);
            Assert.Null(result.Input);
            Assert.DoesNotContain("use a new request", result.Reason);
            Assert.Equal(ReplyKeyDisposition.MayHaveBeenSent, result.KeyDisposition);
        }
        var withdrawn = inFlight && change is "revoked" or "generation" or "approval" or "approval-after-resend" or "expired";
        if (withdrawn)
        {
            Assert.Null(original.Cleared);
            Assert.Equal(ReplyKeyDisposition.MayHaveBeenSent, original.KeyDisposition);
        }
        Assert.Equal(1, h.Clears);
        Assert.Equal(withdrawn ? 0 : 1, h.Replies);
    }

    static ReplyRequest BackgroundRequest(Harness h) => h.Request() with
    {
        ClearConfirmation = null, ClearDraftSource = null, RequireIdle = true,
        AllowBackgroundWait = true, StillCurrent = () => true, HandoffText = () => "one background-wait handoff",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_urgent_handoff_to_a_working_copilot_within_a_minute_queues_with_ctrl_q_only_when_on(bool on)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work();
        using var setting = QueueSubmitPolicy.UseBusyQueue(on);
        foreach (var words in new[] { "first", "second" })
        {
            h.Draft = "";
            await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => words, Urgent = true });
        }
        Assert.Equal(on ? [SubmitKey.Enter, SubmitKey.Queue] : [SubmitKey.Enter, SubmitKey.Enter], h.Submits);
    }

    [Fact]
    public async Task A_queued_handoff_that_finds_copilot_idle_at_send_time_submits_with_enter()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        using var setting = QueueSubmitPolicy.UseBusyQueue(true);
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => "later", QueueSubmit = true });
        Assert.Equal([SubmitKey.Enter], h.Submits);
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
    }

    [Fact]
    public async Task A_queued_handoff_to_copilot_whose_screen_shows_a_turn_under_a_stale_idle_status_submits_with_ctrl_q()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        h.Footer = "Working \u00B7 ctrl+c interrupt";
        using var setting = QueueSubmitPolicy.UseBusyQueue(true);
        await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => "later", QueueSubmit = true });
        Assert.Equal([SubmitKey.Queue], h.Submits);
    }

    [Fact]
    public async Task A_ctrl_q_handoff_interrupted_after_its_paste_offers_no_enter_recovery()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work();
        using var setting = QueueSubmitPolicy.UseBusyQueue(true);
        Assert.True(h.Replier.Steers.TrySpend(Id));
        h.BeforeKeys = () => { if (h.Attempts == 2) h.Draft += " and more"; };
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => "queued words", Urgent = true });
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        var resume = Assert.IsType<Func<Task<string?>>>(result.ResumeHandoff);
        h.BeforeKeys = null;
        await h.EndTurn();
        await resume();
        await resume();
        Assert.Equal("queued words and more", h.Draft);
        Assert.Equal(0, h.Clears);
        Assert.Empty(h.Submits);
    }

    [Fact]
    public async Task A_refused_urgent_handoff_spends_no_steer()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work();
        using var setting = QueueSubmitPolicy.UseBusyQueue(true);
        var urgent = h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => "now", Urgent = true };
        await h.Replier.ReplyAsync(urgent with { LimitHandoff = _ => false });
        await h.Replier.ReplyAsync(urgent with { Request = Guid.NewGuid().ToString() });
        Assert.Equal([SubmitKey.Enter], h.Submits);
    }

    [Fact]
    public async Task An_urgent_handoff_that_types_nothing_gives_its_steer_back()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work();
        using var setting = QueueSubmitPolicy.UseBusyQueue(true);
        var urgent = h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => "now", Urgent = true };
        h.BeforeKeys = () => h.Draft = "a person's draft";
        Assert.Equal(AnswerOutcome.Refused, (await h.Replier.ReplyAsync(urgent)).Outcome);
        (h.BeforeKeys, h.Draft) = (null, "");
        await h.Replier.ReplyAsync(urgent with { Request = Guid.NewGuid().ToString() });
        Assert.Equal([SubmitKey.Enter], h.Submits);
    }

    [Theory]
    [InlineData("queued", AnswerOutcome.Delivered)]
    [InlineData("steering", AnswerOutcome.Unconfirmed)]
    public async Task A_ctrl_q_handoff_is_confirmed_only_by_a_queued_record(string delivery, AnswerOutcome expected)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work();
        h.QueueDelivery = delivery;
        using var setting = QueueSubmitPolicy.UseBusyQueue(true);
        Assert.True(h.Replier.Steers.TrySpend(Id));
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => "queued words", Urgent = true });
        Assert.Equal([SubmitKey.Queue], h.Submits);
        Assert.Equal(expected, result.Outcome);
    }

    // The key is chosen again at the post-paste submit fence, from the status and screen read there (#6184 review).
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_busy_handoff_picks_its_key_from_the_screen_after_the_paste(bool turnStarts, bool turnAtEnter)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        using var setting = QueueSubmitPolicy.UseBusyQueue(true);
        Assert.True(h.Replier.Steers.TrySpend(Id));
        const string working = "Working \u00B7 ctrl+c interrupt";
        (h.Footer, h.HoldingFooter) = turnStarts ? (null, working) : (working, " Interactive \u00B7 @ files \u00B7 # issues");
        h.BeforeEnter = turnAtEnter ? () => h.HoldingFooter = working : null;
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => "words", Urgent = true });
        Assert.Equal(turnAtEnter ? [] : [turnStarts ? SubmitKey.Queue : SubmitKey.Enter], h.Submits);
        Assert.Equal(turnAtEnter ? AnswerOutcome.Unconfirmed : AnswerOutcome.Delivered, result.Outcome);
    }

    [Fact]
    public async Task Only_an_urgent_handoff_spends_a_steer_and_only_on_the_enter_it_sends()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        using var setting = QueueSubmitPolicy.UseBusyQueue(true);
        h.HoldingFooter = "Working \u00B7 ctrl+c interrupt";
        var urgent = h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => "now", Urgent = true };
        h.BeforeKeys = () => { if (h.Attempts == 2) h.Draft += " and more"; };
        await h.Replier.ReplyAsync(urgent);
        h.BeforeKeys = null; h.Draft = "";
        await h.Replier.ReplyAsync(urgent with { Request = Guid.NewGuid().ToString(), Urgent = false });
        h.Draft = "";
        await h.Replier.ReplyAsync(urgent with { Request = Guid.NewGuid().ToString() });
        await h.Replier.ReplyAsync(urgent with { Request = Guid.NewGuid().ToString() });
        Assert.Equal([SubmitKey.Queue, SubmitKey.Enter, SubmitKey.Queue], h.Submits);
    }

    // Both lane dispatchers carry agentMessaging.copilotBusyQueue into the send and restore it after (#6184 review).
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task The_lane_holds_the_busy_queue_setting_through_its_own_and_a_per_offer_dispatch(bool on, bool perOffer)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        if (on) await h.Work();
        bool? inside = null;
        h.BeforeKeys = () => inside ??= QueueSubmitPolicy.CanEnqueue(AgentKind.Copilot, DeliveryTerminalKind.Unknown);
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true, CopilotBusyQueue = on },
            () => true, h.Gate, h.Replier, LaneScreens.Create(h.Source, h, TimeProvider.System), "unused", h.Log.Add,
            open: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add),
            openPriority: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add));
        lane.Offer(Guid.NewGuid(), Id, new("agent"), "one handoff", () => true,
            dispatch: perOffer ? (r, c) => h.Replier.ReplyAsync(r, null, c) : null);
        await lane.Screens.RefreshAsync(Id);
        Assert.Equal(LaneResult.HandedOff, await lane.Resolve().Scheduler!.DeliverNextAsync(Id));
        Assert.Equal(on, inside);
        Assert.Equal([on ? SubmitKey.Queue : SubmitKey.Enter], h.Submits);
        Assert.False(QueueSubmitPolicy.CanEnqueue(AgentKind.Copilot, DeliveryTerminalKind.Unknown));
    }

    [Theory]
    [InlineData(false, "ctrl+c stop agents")]
    [InlineData(true, "ctrl+c stop agents")]
    [InlineData(true, "esc stop agents")]
    public async Task Idle_with_background_controls_drains_through_the_real_shared_replier_once(bool queued, string control)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work(background: true); await h.EndTurn();
        Assert.Equal(SessionStatus.Idle, h.Source.Get(Id)!.Status);
        h.Footer = "Interactive \u00B7 " + control;
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true },
            () => true, h.Gate, h.Replier, LaneScreens.Create(h.Source, h, h.Clock), "unused", h.Log.Add,
            open: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add),
            openPriority: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add));
        var request = BackgroundRequest(h) with { RequireIdle = queued };
        if (queued)
        {
            lane.Offer(Guid.NewGuid(), Id, new("agent"), "one handoff", () => true);
            await lane.Screens.RefreshAsync(Id);
            Assert.Equal(LaneResult.HandedOff, await lane.Resolve().Scheduler!.DeliverNextAsync(Id));
            Assert.Equal(LaneResult.Waiting, await lane.Resolve().Scheduler!.DeliverNextAsync(Id));
        }
        else Assert.Equal(AnswerOutcome.Delivered, (await h.Replier.ReplyAsync(request)).Outcome);
        Assert.Equal(1, h.Replies); Assert.Equal(0, h.Clears);
    }

    // #6307: a turn that resumes into a background wait is not idle either.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Idle_background_controls_do_not_hide_generation_starting_before_paste_or_submit(bool beforeSubmit, bool backgroundWait)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work(background: true); await h.EndTurn();
        h.Footer = "Interactive \u00B7 ctrl+c stop agents";
        Action generate = backgroundWait ? () => h.Footer = "Waiting for background agents ctrl+c stop agents" : () => h.Footer += " ctrl+c interrupt";
        if (beforeSubmit) h.BeforeEnter = generate; else h.BeforeKeys = generate;
        var request = BackgroundRequest(h);
        var result = await h.Replier.ReplyAsync(request);
        Assert.Equal(beforeSubmit ? AnswerOutcome.Unconfirmed : AnswerOutcome.Refused, result.Outcome);
        Assert.Equal(result, await h.Replier.ReplyAsync(request));
        Assert.Equal(0, h.Replies); Assert.Equal(beforeSubmit ? 2 : 1, h.Attempts);
    }

    [Theory]
    [InlineData("own", AnswerOutcome.Delivered)]
    [InlineData("helper", AnswerOutcome.Unconfirmed)]
    [InlineData("missing", AnswerOutcome.Unconfirmed)]
    public async Task A_background_wait_is_confirmed_only_by_its_own_new_prompt_and_the_same_request_never_types_twice(string row, AnswerOutcome expected)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work(background: true);
        h.Footer = "Waiting for background agents ctrl+c stop agents";
        h.RecordPrompt = row != "missing"; h.HelperPrompt = row == "helper";
        var request = BackgroundRequest(h);
        var result = await h.Replier.ReplyAsync(request);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(result, await h.Replier.ReplyAsync(request));
        Assert.Equal(1, h.Replies); Assert.Single(h.EmittedText);
        Assert.DoesNotContain("allowBackgroundWait", JsonSerializer.Serialize(BackgroundRequest(h), ProtocolJson.Options));
    }

    // Copilot draws its stop-agents control only while the box is empty: once the words are in it, the control reads
    // "clear input", with the enqueue hint while the CLI is still processing (CLI 1.0.114-1.0.121). The pasted handoff
    // must still get its Enter, never sit unsubmitted in the composer (#4791). A turn still waiting for that work holds the
    // lane send untyped until it ends (#6307).
    [Theory]
    [InlineData(false, "Waiting for background agents ctrl+c stop agents", "Waiting for background agents  ctrl+c clear input \u00B7 ctrl+q enqueue")]
    [InlineData(false, "Waiting for background agents ctrl+c stop agents", "Waiting for background agents  ctrl+c clear input")]
    [InlineData(true, "Interactive \u00B7 ctrl+c stop agents", "Interactive \u00B7 ctrl+c clear input \u00B7 ctrl+q enqueue")]
    [InlineData(true, "Interactive \u00B7 ctrl+c stop agents", "Interactive \u00B7 ctrl+c clear input")]
    public async Task A_background_handoff_gets_its_Enter_after_the_stop_control_reads_clear_input(bool idle, string empty, string holding)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work(background: true);
        if (idle) await h.EndTurn();
        h.Footer = empty; h.HoldingFooter = holding;
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true },
            () => true, h.Gate, h.Replier, LaneScreens.Create(h.Source, h, TimeProvider.System),
            "unused", h.Log.Add, open: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add),
            openPriority: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add));
        lane.Offer(Guid.NewGuid(), Id, new("agent"), "one handoff", () => true);
        await lane.Screens.RefreshAsync(Id);
        Assert.Equal(idle ? LaneResult.HandedOff : LaneResult.Waiting, await lane.Resolve().Scheduler!.DeliverNextAsync(Id));
        Assert.Equal(idle ? 1 : 0, h.Replies); Assert.Equal(idle ? 1 : 0, h.EmittedText.Count); Assert.Equal("", h.Draft);
    }

    [Fact]
    public async Task A_held_background_footer_that_shows_a_turn_still_stops_the_Enter()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work(background: true);
        h.Footer = "Waiting for background agents ctrl+c stop agents";
        h.HoldingFooter = "Waiting for background agents  ctrl+c clear input ctrl+c interrupt \u00B7 ctrl+q enqueue";
        var result = await h.Replier.ReplyAsync(BackgroundRequest(h));
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Equal(0, h.Replies);
        Assert.Equal("one background-wait handoff", Assert.Single(h.EmittedText));
    }

    [Theory]
    [InlineData("generating")]
    [InlineData("mixed-hints")]
    [InlineData("no-stop-control")]
    [InlineData("no-wait-label")]
    [InlineData("no-background")]
    [InlineData("draft")]
    [InlineData("question")]
    [InlineData("unreadable")]
    [InlineData("narrow")]
    [InlineData("shell")]
    [InlineData("vim")]
    [InlineData("printed-above")]
    [InlineData("before-text")]
    public async Task Background_work_alone_or_an_unsafe_or_changed_wait_screen_never_types_a_message(string change)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work(background: change != "no-background");
        h.Footer = "Waiting for background agents ctrl+c stop agents";
        if (change == "generating") h.Footer = "Waiting for background agents ctrl+c interrupt";
        if (change == "mixed-hints") h.Footer += " ctrl+c interrupt";
        if (change == "no-stop-control") h.Footer = "Waiting for background agents ctrl+q enqueue";
        if (change == "no-wait-label") h.Footer = "Working ctrl+c stop agents";
        if (change == "draft") h.Draft = "owner draft";
        if (change == "question") await h.Ask();
        if (change == "unreadable") h.Unreadable = true;
        if (change == "narrow") h.Width = 40;
        if (change == "shell") h.Footer += " \u00B7 Shell";
        if (change == "vim") h.Footer += " \u00B7 -- NORMAL --";
        if (change == "printed-above") { h.Output = h.Footer; h.Footer = "Working ctrl+c interrupt"; }
        if (change == "before-text") h.BeforeKeys = () => h.Footer = "Working ctrl+c interrupt";
        var result = await h.Replier.ReplyAsync(BackgroundRequest(h));
        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
        if (change == "before-text")
        {
            Assert.Equal(1, h.Attempts);
            Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        }
        Assert.Equal(0, h.Replies);
        Assert.Empty(h.EmittedText);
    }

    [Theory]
    [InlineData("ours")]
    [InlineData("other")]
    [InlineData("other-then-ours")]
    public async Task A_handoff_left_unrecorded_under_a_turn_has_no_recovery_Enter_but_reads_its_later_record_keylessly(string next)
    {
        // #6858: the Enter went, a turn started, and nothing was recorded within the timeout: a busy Copilot may submit ours itself.
        await using var h = await Harness.Create(); h.Draft = ""; h.RecordPrompt = false;
        h.BeforeEnter = () => h.Work().GetAwaiter().GetResult();
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true, HandoffText = () => "late words" });
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Null(result.ResumeHandoff);
        var recorded = Assert.IsType<Func<bool?>>(result.Recorded);
        Assert.Null(recorded());
        Assert.Null(recorded());
        await h.Person(next == "ours" ? "late words" : "someone else's words");
        // Only the first prompt past the boundary can be ours: a person's later copy never delivers it.
        if (next == "other-then-ours") { await h.Person("late words"); }
        Assert.Equal(next == "ours", recorded());
        Assert.Equal(next == "ours", recorded());
        Assert.Equal(1, h.Replies);
    }

    [Fact]
    public async Task Generation_starting_between_text_and_Enter_is_unconfirmed_and_never_replayed()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        await h.Work(background: true);
        h.Footer = "Waiting for background agents ctrl+c stop agents";
        h.BeforeEnter = () => h.Footer = "Working ctrl+c interrupt";
        var request = BackgroundRequest(h);
        var result = await h.Replier.ReplyAsync(request);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Equal(result, await h.Replier.ReplyAsync(request));
        Assert.Equal(2, h.Attempts);
        Assert.Equal(0, h.Replies);
        Assert.Equal("one background-wait handoff", Assert.Single(h.EmittedText));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_real_agent_handoff_labels_live_and_stored_prompts_but_a_persons_literal_copy_is_not_promoted(bool laneOn)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        File.WriteAllText(Path.Combine(h.Folder, "priority"), "This in-memory fixture must not open a persistent priority journal.");
        var request = Guid.NewGuid().ToString("D");
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("hi"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var envelope = new VerifiedEnvelope(new EnvelopeBody(request, "acct", "g", [],
            new AgentPrincipal("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher"),
            new AgentChain("root", 0, null, 0, 1, []), new AgentProvenance(null, default, null), "message",
            new AgentTarget("acct", "HOST", Id, null), hash, 0, 0), []);
        var launches = new LiteLaunchLog(h.Source.ProcessOf);
        launches.Launched(Id, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.AllowAll });
        using var journal = new DeliveryJournal(new byte[32], _ => { }, h.Log.Add);
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = laneOn }, () => true,
            h.Gate, h.Replier, LaneScreens.Create(h.Source, h, h.Clock), h.Folder, h.Log.Add, h.Clock, () => journal,
            openPriority: () => new DeliveryJournal(new byte[32], _ => { }, h.Log.Add));
        var deliver = new LiteDeliver([new AllowlistedAllTargetsGate(launches, () => new AgentMessagingSettings
            { Remote = AgentMessagingSettings.OwnAccount, AllowAllTargets = true, AllowAllTargetSessions = [Id] })], h.Source, h.Replier, h, h.Log.Add, h.Clock,
            _ => () => true, () => "acct") { Composition = lane, Drivers = h.Drivers };
        h.BeforeKeys = () =>
        {
            Assert.Equal(laneOn ? DeliveryState.Typed : (DeliveryState?)null, journal.State(Id, request));
            Assert.Equal(SessionDrivers.Agent, h.Drivers.For(Id).Driver);
        };
        var offered = await deliver.DeliverAsync(envelope, "hi", default);
        if (laneOn)
        {
            Assert.Equal(LiteKind.Pending, offered.Outcome);
            Assert.Equal(0, h.Drivers.GenerationOf(Id));
            await lane.Screens.RefreshAsync(Id);
            Assert.Equal(LaneResult.HandedOff, await lane.Resolve().Scheduler!.DeliverNextAsync(Id));
        }
        else { Assert.True(offered.Typed); }
        await h.Source.RefreshAsync();
        var activity = h.Source.Get(Id)!.Activity;
        Assert.Equal((UserMessageFrom.Agent, "sess-9 on SENDER"), (activity.UserMessageFrom, activity.UserMessageLabel));
        Assert.Equal($"[Slipgates · from an agent on SENDER · session sess-9 · request {request} · not typed by your user] hi", activity.UserMessage);
        var stored = (await h.Source.HistoryAsync(Id, null, 20)).Turns![^1].Prompt!;
        Assert.Equal((activity.UserMessage, activity.UserMessageFrom, activity.UserMessageLabel), (stored.Text, stored.From, stored.Label));
        await h.Person(activity.UserMessage!);
        Assert.NotEqual(UserMessageFrom.Agent, h.Source.Get(Id)!.Activity.UserMessageFrom);
        Assert.NotEqual(UserMessageFrom.Agent, (await h.Source.HistoryAsync(Id, null, 20)).Turns![^1].Prompt!.From);
        if (laneOn)
        {
            var generation = h.Drivers.GenerationOf(Id);
            Assert.True((await deliver.DeliverAsync(envelope, "hi", default)).Typed);
            Assert.Equal(generation, h.Drivers.GenerationOf(Id));
            Assert.Equal(1, h.Replies);
        }
    }

    [Fact]
    public async Task Another_sender_reusing_a_request_id_is_never_told_the_first_senders_delivery()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        var request = Guid.NewGuid().ToString("D");
        VerifiedEnvelope From(string machine, string text) => new(new EnvelopeBody(request, "acct", "g", [],
            new AgentPrincipal(machine, "add", "sess-9", "inst", "cred", "copilot", "launcher"), new AgentChain("root", 0, null, 0, 1, []),
            new AgentProvenance(null, default, null), "message", new AgentTarget("acct", "HOST", Id, null),
            Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text))).TrimEnd('=').Replace('+', '-').Replace('/', '_'), 0, 0), []);
        var launches = new LiteLaunchLog(h.Source.ProcessOf);
        launches.Launched(Id, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.AllowAll });
        var deliver = new LiteDeliver([new AllowlistedAllTargetsGate(launches, () => new AgentMessagingSettings
            { Remote = AgentMessagingSettings.OwnAccount, AllowAllTargets = true, AllowAllTargetSessions = [Id] })], h.Source, h.Replier, h, h.Log.Add, h.Clock,
            _ => () => true, () => "acct");
        Assert.True((await deliver.DeliverAsync(From("SENDER", "first"), "first", default)).Typed);
        Assert.False((await deliver.DeliverAsync(From("OTHER", "second"), "second", default)).Typed);
        Assert.Equal(1, h.Replies);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Canonical_handoff_is_flushed_inside_ReplyService_slot_and_failure_types_zero_keys(bool fail, bool working)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        if (working) await h.Work();
        var broken = false;
        using var journal = new DeliveryJournal(new byte[32], _ => { if (broken) throw new IOException("full"); }, _ => { });
        var body = "e\u00AD\u0301";
        var header = new DeliveryHeader("agent:user", Guid.NewGuid().ToString(), null, DateTimeOffset.UtcNow, "normal", 0);
        journal.Write(Id, header, body, DeliveryState.Enqueued);
        broken = fail;
        var request = h.Request() with { Text = body, ClearConfirmation = null, ClearDraftSource = null,
            Sender = new("user", Owner: working), RequireIdle = !working, StillCurrent = () => true, HandoffText = () =>
            {
                Assert.Null(h.Gate.TryExclude(TimeSpan.FromSeconds(1), out var blocker));
                Assert.Equal(DeliveryGate.Blocker.Typing, blocker);
                return DeliveryEnvelope.Format(journal.ReserveHandoff(Id, header, body, 'q'), body);
            } };
        var result = await h.Replier.ReplyAsync(request);
        Assert.Equal(fail ? AnswerOutcome.Refused : AnswerOutcome.Delivered, result.Outcome);
        // #6805: the person's normal message to a working Copilot goes into its own queue (Ctrl+Q) rather than steering with Enter.
        Assert.Equal(fail ? [] : [working ? SubmitKey.Queue : SubmitKey.Enter], h.Submits);
        Assert.Equal(fail ? DeliveryState.Enqueued : DeliveryState.Handoff, journal.State(Id, header.Id));
        Assert.DoesNotContain("handoffText", JsonSerializer.Serialize(request, ProtocolJson.Options));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reply_refused_for_a_full_copilot_box_shows_the_box_but_offers_clear_only_when_not_working(bool working)
    {
        await using var h = await Harness.Create(); h.Draft = "rerun the tests";
        if (working) h.Footer = "Working \u00B7 ctrl+c interrupt";
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true });
        Assert.Equal((AnswerOutcome.Refused, ReplyRefusal.Occupied), (result.Outcome, result.Refusal));
        Assert.Equal(("rerun the tests", ComposerInput.From("rerun the tests").Digest), (result.Input!.Text, result.Input.Digest));
        Assert.Equal(!working, result.Input!.Clearable);
        Assert.Equal(0, h.Clears);
        Assert.Equal(0, h.Replies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_a_person_class_reply_is_shown_the_box_never_an_agent_or_unclassified_sender(bool person)
    {
        await using var h = await Harness.Create(); h.Draft = "a draft someone left here";
        var request = h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true,
            IntentSource = () => person ? ReplyIntent.Steer : ReplyIntent.Unknown };
        var result = await h.Replier.ReplyAsync(request);
        Assert.Equal((AnswerOutcome.Refused, ReplyRefusal.Occupied), (result.Outcome, result.Refusal));
        Assert.Equal(person, result.Input is not null);
        Assert.Equal(person, JsonSerializer.Serialize(result, ProtocolJson.Options).Contains("someone left"));
    }

    [Fact]
    public async Task A_person_class_refusal_is_never_replayed_to_a_non_person_resend_of_the_same_request()
    {
        await using var h = await Harness.Create(); h.Draft = "a draft someone left here";
        var asked = h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true };
        var first = await h.Replier.ReplyAsync(asked with { IntentSource = () => ReplyIntent.Steer });
        Assert.NotNull(first.Input);
        // The same device, session and request UUID, now from an unclassified sender: it must not read the cached person result.
        var again = await h.Replier.ReplyAsync(asked with { IntentSource = () => ReplyIntent.Unknown });
        Assert.Null(again.Input);
        Assert.DoesNotContain("someone left", JsonSerializer.Serialize(again, ProtocolJson.Options));
    }

    // The screen-derived draft source (#804, owner's option A): the box as the screen shows it, outer whitespace the one named loss.
    [Theory]
    [InlineData("rerun the tests", "rerun the tests")]
    [InlineData("  two  spaces  ", "two  spaces")]
    public async Task A_screen_derived_draft_clears_and_sends_with_one_text_in_the_digest_and_the_cleared_note(string typed, string expected)
    {
        await using var h = await Harness.Create(); h.Draft = typed;
        string? digestSeen = null;
        var request = h.Request() with { ClearDraftSource = null, ClearDraftFromScreen = true, ClearConfirmation = digest => { digestSeen = digest; return null; } };
        var result = await h.Replier.ReplyAsync(request);
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(expected, result.Cleared!.Text);
        Assert.Equal(ComposerInput.From(expected).Digest, digestSeen);
        Assert.Equal(1, h.Replies);
    }

    [Fact]
    public async Task A_screen_derived_draft_changed_between_the_read_and_the_keys_deletes_nothing()
    {
        await using var h = await Harness.Create(); h.Draft = "rerun the tests";
        h.BeforeKeys = () => h.Draft = "rerun the tests and more";
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearDraftSource = null, ClearDraftFromScreen = true, ClearConfirmation = _ => null });
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal("rerun the tests and more", h.Draft);
        Assert.Equal(0, h.Replies);
    }

    [Fact]
    public async Task Neither_a_source_nor_the_screen_flag_refuses_before_any_key()
    {
        await using var h = await Harness.Create(); h.Draft = "rerun the tests";
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearDraftSource = null, ClearDraftFromScreen = false, ClearConfirmation = _ => null });
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal("rerun the tests", h.Draft);
    }

    [Fact]
    public async Task A_box_that_is_too_long_to_return_whole_is_never_marked_clearable()
    {
        await using var h = await Harness.Create(); h.Draft = new string('a', 600);
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true });
        Assert.Equal(ReplyRefusal.Occupied, result.Refusal);
        Assert.False(result.Input!.Clearable);
    }

    [Fact]
    public async Task A_box_of_more_than_one_row_is_shown_but_never_marked_clearable()
    {
        await using var h = await Harness.Create(); h.Draft = "first line\nsecond line";
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true });
        Assert.Equal(ReplyRefusal.Occupied, result.Refusal);
        Assert.False(result.Input!.Clearable);
    }

    [Fact]
    public async Task A_request_that_adds_the_screen_source_is_never_handed_the_earlier_answer()
    {
        await using var h = await Harness.Create(); h.Draft = "rerun the tests";
        var without = h.Request() with { ClearDraftSource = null, ClearDraftFromScreen = false, ClearConfirmation = _ => null };
        Assert.Equal(AnswerOutcome.Refused, (await h.Replier.ReplyAsync(without)).Outcome);
        // The same UUID asking for the screen source is another authorization: it is told so, never handed the cached answer.
        var other = await h.Replier.ReplyAsync(without with { ClearDraftFromScreen = true });
        Assert.StartsWith("the request belongs to another", other.Reason);
        Assert.Equal(0, h.Replies);
    }

    [Fact]
    public async Task An_empty_box_has_no_input_to_show()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        var result = await h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => true });
        Assert.Null(result.Input);
    }

    [Theory]
    [InlineData("remote", false)]
    [InlineData("remote", true)]
    [InlineData("grant", false)]
    [InlineData("grant", true)]
    [InlineData("kill", false)]
    [InlineData("kill", true)]
    [InlineData("permission", false)]
    [InlineData("permission", true)]
    public async Task A_lite_target_revoked_at_the_shared_slot_or_final_inject_fence_types_nothing(string change, bool atKeys)
    {
        await using var h = await Harness.Create(); h.Draft = "";
        File.WriteAllText(Path.Combine(h.Folder, HostSettings.FileName), """{"agentMessaging":{"remote":"own-account","allowAllLaunchedTargets":true}}""");
        var kill = new LiteKill(h.Folder);
        var launches = new LiteLaunchLog(_ => new SessionProcess(100, DateTimeOffset.UnixEpoch));
        launches.Launched(Id, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.AllowAll });
        var fence = LiteComposition.TargetFence(launches, () => HostSettings.CurrentAgentMessaging(h.Folder), () => kill.On)(Id);
        Assert.True(fence());
        Action revoke = () => { if (change == "kill") Directory.CreateDirectory(Path.Combine(h.Folder, LiteKill.FileName));
            else if (change == "permission") launches.Launched(Id, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.Ask });
            else Assert.Equal(0, ConfigCommands.Run(["config", "set", change == "remote" ? "agentMessaging.remote" : "agentMessaging.allowAllLaunchedTargets", change == "remote" ? "off" : "false"], h.Folder, TextWriter.Null, TextWriter.Null)); };
        if (atKeys) h.BeforeKeys = revoke; else await h.Gate.WaitToTypeAsync();
        var replying = h.Replier.ReplyAsync(h.Request() with { ClearConfirmation = null, ClearDraftSource = null, RequireIdle = true, StillCurrent = fence });
        if (!atKeys) { Assert.False(replying.IsCompleted); revoke(); h.Gate.DoneTyping(); }
        var result = await replying.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(AnswerOutcome.Stale, result.Outcome);
        Assert.Equal(0, h.Replies);
        Assert.Equal(0, h.Clears);
        if (change == "kill") { Assert.True(HostSettings.CurrentAgentMessaging(h.Folder).RemoteEnabled); Assert.False(kill.On); }
    }

    [Theory]
    [InlineData("unfinished draft")]
    [InlineData("draft \u202e")]
    [InlineData("  unfinished draft  ")]
    public async Task A_confirmed_person_clear_checks_empty_twice_then_sends_once_and_remembers_the_deleted_draft(string draft)
    {
        await using var h = await Harness.Create();
        h.Draft = draft;
        h.DelayedEmpty = 2;
        var request = h.Request();
        var result = await h.Replier.ReplyAsync(request);
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(ShownText.Reveal(draft, rightToLeft: true), result.Cleared?.Text);
        if (draft.Contains('\u202e')) Assert.Single(result.Cleared!.Marks);
        Assert.Equal(1, h.Clears);
        Assert.Equal(1, h.Replies);
        Assert.True(h.EmptyReads >= 2);
        Assert.Equal(result, await h.Replier.ReplyAsync(request));
        Assert.Equal(1, h.Clears);
        Assert.DoesNotContain(h.Log, line => line.Contains("unfinished draft", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("unfinished draft")]
    [InlineData("  unfinished draft  ")]
    public async Task A_clear_with_slow_empty_reads_uses_the_test_clock_not_the_runners_wall_time(string draft)
    {
        var clock = new ClearClock();
        await using var h = await Harness.Create(clock);
        h.Draft = draft;
        h.DelayedEmpty = 2;
        var waiting = clock.NextTimer();
        var replying = h.Replier.ReplyAsync(h.Request());
        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(replying.IsCompleted);

        waiting = clock.NextTimer();
        clock.Advance(TimeSpan.FromMilliseconds(1100));
        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, h.EmptyReads);
        Assert.Equal(0, h.Replies);
        clock.Advance(TimeSpan.FromMilliseconds(50));

        var result = await replying.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(draft, result.Cleared?.Text);
        Assert.Equal(1, h.Clears);
        Assert.Equal(1, h.Replies);
        Assert.Equal(2, h.EmptyReads);
    }

    [Theory]
    [InlineData("peer")]
    [InlineData("target")]
    [InlineData("authority")]
    [InlineData("confirmation")]
    [InlineData("generation")]
    [InlineData("verifier")]
    [InlineData("draft-source")]
    [InlineData("clear-omitted")]
    public async Task A_clear_replay_never_discloses_escrow_to_another_sender_target_or_authority(string change)
    {
        await using var h = await Harness.Create();
        using var machine = P256KeyPair.Generate();
        using var phone = P256KeyPair.Generate();
        var authorized = true;
        var request = h.Request() with { IntentSource = () => authorized ? ReplyIntent.Steer : ReplyIntent.Unknown };
        request = request with { Clear = SignedCommands.Sign(phone, machine.Public, new CommandBody
        {
            V = 1, Action = ReplyClear.Action, Request = request.Request,
            Principal = new() { Kind = "user", Device = "person-a" },
            Target = new() { Machine = "host", Session = Id, Shown = ComposerInput.From(h.Draft).Digest }, To = "host",
            IssuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
        }) };
        Assert.Equal(AnswerOutcome.Delivered, (await h.Replier.ReplyAsync(request, "person-a")).Outcome);
        var peer = "person-a";
        switch (change)
        {
            case "peer": peer = "person-b"; break;
            case "target": request = request with { Id = Guid.NewGuid().ToString() }; break;
            case "authority": authorized = false; break;
            case "confirmation": request = request with { ClearConfirmation = null, IntentSource = null }; break;
            case "generation": request = request with { IntentSource = () => ReplyIntent.Steer }; break;
            case "verifier": request = request with { ClearConfirmation = _ => null }; break;
            case "draft-source": request = request with { ClearDraftSource = () => h.Draft }; break;
            case "clear-omitted": request = request with { Clear = null, ClearConfirmation = null, ClearDraftSource = null }; break;
        }
        var result = await h.Replier.ReplyAsync(request, peer);
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Null(result.Cleared);
        Assert.Null(result.Input);
        Assert.Equal(ReplyKeyDisposition.MayHaveBeenSent, result.KeyDisposition);
        Assert.DoesNotContain("use a new request", result.Reason);
        Assert.Equal(1, h.Clears);
        Assert.Equal(1, h.Replies);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_revoked_clear_confirmation_never_discloses_the_draft_to_the_original_call_or_a_replay(bool inFlight, bool intentRevoked)
    {
        await using var h = await Harness.Create();
        var approved = true;
        var request = h.Request() with
        {
            IntentSource = () => approved || !intentRevoked ? ReplyIntent.Steer : ReplyIntent.Unknown,
            ClearConfirmation = _ => approved || intentRevoked ? null : "confirmation revoked",
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (inFlight) h.AfterClear = async () => { entered.SetResult(); await release.Task; };
        var first = h.Replier.ReplyAsync(request);
        if (inFlight) await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        else Assert.NotNull((await first).Cleared);
        approved = false;
        var replay = h.Replier.ReplyAsync(request);
        release.TrySetResult();
        var result = await replay;
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Null(result.Cleared);
        Assert.Null(result.Input);
        Assert.Equal(ReplyKeyDisposition.MayHaveBeenSent, result.KeyDisposition);
        if (inFlight) Assert.Null((await first).Cleared);
        Assert.Equal(1, h.Clears);
        Assert.Equal(inFlight ? 0 : 1, h.Replies);
    }

    [Theory]
    [InlineData("  ", "", false)]
    [InlineData("", "  ", false)]
    [InlineData("  ", "", true)]
    [InlineData("", "  ", true)]
    public async Task Ambiguous_draft_spaces_are_refused_before_any_clear_key(string before, string after, bool atKeys)
    {
        await using var h = await Harness.Create();
        var request = h.Request();
        var changed = before + h.Draft + after;
        if (atKeys) h.BeforeKeys = () => h.Draft = changed;
        else h.Draft = changed;
        var result = await h.Replier.ReplyAsync(request);
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Null(result.Cleared);
        Assert.Equal(changed, h.Draft);
        Assert.Equal(0, h.Clears);
        Assert.Equal(0, h.Replies);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("agent")]
    [InlineData("changed")]
    [InlineData("shell")]
    [InlineData("multiline")]
    [InlineData("oversize")]
    [InlineData("permission")]
    [InlineData("no-lossless-evidence")]
    public async Task An_unconfirmed_unsafe_or_unrecoverable_composer_is_never_cleared(string condition)
    {
        await using var h = await Harness.Create();
        var request = h.Request();
        switch (condition)
        {
            case "unknown": request = request with { IntentSource = null }; break;
            case "agent": request = request with { IntentSource = () => ReplyIntent.Queueable }; break;
            case "changed": request = request with { ClearConfirmation = _ => "the composer changed" }; break;
            case "shell": h.Shell = true; break;
            case "multiline": h.Draft = "first\nsecond"; break;
            case "oversize": h.Draft = new string('x', 501); break;
            case "permission": await h.Ask(); break;
            case "no-lossless-evidence": request = request with { ClearDraftSource = null }; break;
        }
        Assert.Equal(AnswerOutcome.Refused, (await h.Replier.ReplyAsync(request)).Outcome);
        Assert.Equal(0, h.Clears);
        Assert.Equal(0, h.Replies);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("authority")]
    public async Task The_injector_rechecks_rows_and_person_authority_before_the_clear_keys(string changed)
    {
        await using var h = await Harness.Create();
        var person = true;
        h.BeforeKeys = () => { if (changed == "draft") h.Draft = "new local draft"; else person = false; };
        var result = await h.Replier.ReplyAsync(h.Request() with { IntentSource = () => person ? ReplyIntent.Steer : ReplyIntent.Unknown });
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal(0, h.Clears);
        Assert.Equal(0, h.Replies);
    }

    [Fact]
    public async Task A_request_that_goes_stale_before_clear_keys_preserves_the_draft()
    {
        await using var h = await Harness.Create();
        var current = true;
        var request = h.Request() with { StillCurrent = () => current };
        h.BeforeKeys = () => current = false;
        var result = await h.Replier.ReplyAsync(request);
        Assert.Equal(0, h.Clears);
        Assert.Equal(0, h.Replies);
        Assert.Equal("unfinished draft", h.Draft);
        Assert.Null(result.Cleared);
        Assert.Equal(AnswerOutcome.Stale, result.Outcome);
    }

    [Fact]
    public async Task KeysGoing_is_called_once_just_before_the_keys_and_not_at_all_for_a_request_refused_before_them()
    {
        await using var h = await Harness.Create(); h.Draft = "";
        var going = new List<int>();
        var typed = h.Request() with { ClearConfirmation = null, ClearDraftSource = null, KeysGoing = () => going.Add(h.Replies) };
        Assert.Equal(AnswerOutcome.Delivered, (await h.Replier.ReplyAsync(typed)).Outcome);
        Assert.Equal([0], going);
        Assert.Equal(1, h.Replies);
        var stale = h.Request() with { ClearConfirmation = null, ClearDraftSource = null, StillCurrent = () => false, KeysGoing = () => going.Add(-1) };
        Assert.Equal(AnswerOutcome.Stale, (await h.Replier.ReplyAsync(stale)).Outcome);
        Assert.Equal([0], going);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_failed_clear_or_a_question_after_clearing_returns_the_draft_without_sending(bool question, bool unresponsive)
    {
        await using var h = await Harness.Create();
        h.Stuck = !question;
        h.Unresponsive = unresponsive;
        h.AfterClear = question ? h.Ask : null;
        var result = await h.Replier.ReplyAsync(h.Request());
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal("unfinished draft", result.Cleared?.Text);
        Assert.Equal(1, h.Clears);
        Assert.Equal(0, h.Replies);
    }

    // Clearing a draft may have typed keys, but not the reply's attachment paths: only possible reply typing consumes an upload.
    [Theory]
    [InlineData("stuck")]
    [InlineData("throws")]
    [InlineData("refused")]
    public async Task A_cleared_composer_whose_reply_never_typed_keeps_the_upload_for_another_try(string failure)
    {
        await using var h = await Harness.Create();
        h.Stuck = failure == "stuck";
        h.BeforeKeys = () =>
        {
            if (failure == "throws" && h.Attempts == 1) throw new IOException("fixture clear injector failed");
            if (failure == "refused" && h.Attempts == 2) h.Draft = "late draft";
        };
        const string Peer = "phone-device";
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
        var start = new AttachmentStart { Attachment = Guid.NewGuid().ToString(), Name = "shot.png", Type = "image/png", Size = png.Length,
            Sha256 = Attachments.Base64Url(SHA256.HashData(png)) };
        h.Attachments.Start(Peer, start);
        Assert.True(h.Attachments.Chunk(Peer, new() { Attachment = start.Attachment, Offset = 0, Data = Convert.ToBase64String(png) }).Complete);
        var result = await h.Replier.ReplyAsync(h.Request() with { Attachments = [new() { Id = start.Attachment }] }, Peer);
        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
        Assert.NotNull(result.Cleared);
        Assert.Equal(0, h.Replies);
        Assert.Equal(1, h.Attachments.Count);
        Assert.Empty(Directory.GetFiles(h.Attachments.StagingRoot));
    }

    [Fact]
    public async Task An_empty_composer_needs_no_clear_and_wire_fields_cannot_supply_clear_authority()
    {
        await using var h = await Harness.Create();
        var wire = JsonSerializer.Deserialize<ReplyRequest>(
            $$"""{"id":"{{Id}}","request":"{{Guid.NewGuid()}}","text":"go on","clearConfirmation":{},"clearAuthorization":{},"clearDraftSource":{},"intentSource":"Steer"}""", ProtocolJson.Options)!;
        Assert.Null(wire.ClearConfirmation);
        Assert.Null(wire.ClearAuthorization);
        Assert.Null(wire.ClearDraftSource);
        Assert.Equal(AnswerOutcome.Refused, (await h.Replier.ReplyAsync(wire)).Outcome);
        h.Draft = "";
        var result = await h.Replier.ReplyAsync(h.Request());
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Null(result.Cleared);
        Assert.Equal(0, h.Clears);
        Assert.Equal(1, h.Replies);
    }

    // As ReplyFlowTests.ReplyClock does, wait for a registered timer before advancing it.
    sealed class ClearClock : FakeTimeProvider
    {
        TaskCompletionSource? next;
        public Task NextTimer() => (next = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Exchange(ref next, null)?.TrySetResult();
            return timer;
        }
    }

    sealed class Harness : IConsoleInjector, IAgentHaBridgeProbe, ITargetGuard, IAsyncDisposable
    {
        readonly Fixture f = new();
        readonly PollClock? polling;
        readonly SessionSource source;
        readonly string events;
        public readonly SessionDrivers Drivers = new();
        public SessionSource Source => source;
        public TimeProvider Clock => f.Time;
        public readonly ReplyService Replier;
        public readonly DeliveryGate Gate = new();
        public string Folder => f.Root;
        public readonly List<string> Log = [];
        public readonly List<string> EmittedText = [];
        public readonly List<SubmitKey> Submits = [];
        public string Draft = "unfinished draft";
        public string QueueDelivery = "queued";
        public bool Shell, Stuck, Unresponsive, Unreadable, HelperPrompt;
        public bool RecordPrompt = true;
        public string? Footer, Output, HoldingFooter;
        public int Width = 96;
        public int Clears, Replies, EmptyReads, DelayedEmpty, Attempts;
        public Action? BeforeKeys, BeforeEnter;
        public Func<Task>? AfterClear;
        public readonly AttachmentStore Attachments;
        Harness(TimeProvider? time)
        {
            Attachments = new(new AttachmentOptions { StagingRoot = Path.Combine(f.Root, "staging") }, sweep: false);
            events = f.CopilotSession(Id, 100);
            Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
            f.Processes.Run(AgentKind.Copilot, 100);
            source = f.Source(drivers: Drivers);
            Replier = new ReplyService(Gate, source, f.Processes, this, this, this, new ReplyOptions
            {
                CopilotHome = f.CopilotHome, PlatformSupported = true, PreRead = false,
                ConfirmTimeout = TimeSpan.FromSeconds(1), PollInterval = TimeSpan.FromMilliseconds(10),
                Time = time ?? (polling = new PollClock()),
            }, Log.Add, Attachments);
        }
        public static async Task<Harness> Create(TimeProvider? time = null)
        {
            var h = new Harness(time);
            await h.source.RefreshAsync();
            return h;
        }
        public ReplyRequest Request()
        {
            var expected = EscapedApproval.Shown(ShownText.Reveal(Draft, rightToLeft: true));
            return new()
            {
                Id = Id, Request = Guid.NewGuid().ToString(), Text = "go on",
                IntentSource = () => ReplyIntent.Steer,
                ClearConfirmation = digest => digest == expected ? null : "changed composer",
                ClearDraftSource = () => Draft,
            };
        }
        public async Task Ask()
        {
            Fixture.Append(events, Copilot.Event("permission.requested",
                new { requestId = "r", permissionRequest = new { kind = "shell" } }, 5));
            await source.RefreshAsync();
        }
        public async Task Work(bool background = false)
        {
            Fixture.Append(events, Copilot.TurnStart(4));
            if (background) Fixture.Append(events, Copilot.SubagentStarted("task", "helper", 5));
            await source.RefreshAsync();
        }
        public async Task EndTurn()
        {
            Fixture.Append(events, Copilot.TurnEnd(6));
            await source.RefreshAsync();
        }
        public async Task Person(string text)
        {
            Fixture.Append(events, Copilot.User(text, 11));
            await source.RefreshAsync();
        }
        public async Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken ct = default)
        {
            Attempts++;
            BeforeKeys?.Invoke();
            if (plan.Proceed?.Invoke() is { } why) return new(InjectionStatus.NothingTyped, why);
            var wrote = false;
            foreach (var send in plan.Sends)
            {
                if (send.Enter) BeforeEnter?.Invoke();
                var rows = Rows();
                if ((send.Expect ?? []).Any(r => r.Row >= rows.Count || rows[r.Row].TrimEnd(' ') != r.Text.TrimEnd(' '))
                    || (send.Checks ?? []).Any(c => !c.Passes(rows)))
                    return wrote ? new(InjectionStatus.Interrupted, WorkerInjector.ScreenChangedPartway)
                        : new(InjectionStatus.NothingTyped, "screen-changed");
                if (send.Text == "\u001b[1;5F\u0015")
                {
                    Assert.Equal("\u001b[1;5F\u0015", Assert.Single(plan.Sends).Text);
                    Clears++;
                    if (!Stuck && DelayedEmpty == 0) Draft = "";
                    if (AfterClear is { } after) await after();
                }
                else
                {
                    if (send.Text.Length > 0)
                    {
                        Assert.Equal("", Draft);
                        Draft += send.Text; EmittedText.Add(send.Text);
                    }
                    if (send.Submit != SubmitKey.None) Submits.Add(send.Submit);
                    if (send.Submit == SubmitKey.Queue)
                    {
                        if (RecordPrompt) Fixture.Append(events, Copilot.Event("user.message", new { content = Draft, attachments = Array.Empty<object>(), delivery = QueueDelivery }, 10));
                        Draft = "";
                    }
                    if (send.Enter)
                    {
                        Replies++;
                        if (RecordPrompt) Fixture.Append(events, Copilot.User(Draft, 10, agentId: HelperPrompt ? "helper" : null));
                        Draft = "";
                    }
                }
                wrote = true;
            }
            return new(InjectionStatus.Typed, "");
        }
        IReadOnlyList<string> Rows() =>
            [Output ?? "\u25CF Done.", "", "\u257B" + new string('\u2584', Width - 1),
             .. Draft.Split('\n').Select(line => "\u2503 " + line),
             "\u2579" + new string('\u2580', Width - 1),
             (Draft.Length > 0 ? HoldingFooter : null) ?? Footer ?? (Shell ? " Shell \u00B7 Allow All" : Draft.Length == 0 ? " Interactive \u00B7 / commands \u00B7 ? help" : " Interactive \u00B7 @ files \u00B7 # issues")];
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken ct = default)
        {
            if (Unreadable) return Task.FromResult(new ConsoleScreen(null, "unavailable"));
            if (Clears > 0 && Unresponsive) return new TaskCompletionSource<ConsoleScreen>().Task;
            if (Clears > 0 && DelayedEmpty > 0 && --DelayedEmpty == 0) Draft = "";
            if (Draft.Length == 0) EmptyReads++;
            return Task.FromResult(new ConsoleScreen(Rows(), null));
        }
        public string? Active() => null;
        public string? Refuse(int processId) => null;
        public async ValueTask DisposeAsync()
        {
            if (polling is not null) await polling.DisposeAsync();
            Attachments.Dispose();
            await source.DisposeAsync();
            f.Dispose();
        }
    }
}

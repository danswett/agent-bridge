using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Roster;
using AgentBridge.Transport.Tests;
using Xunit;

// #6952 (§5a): a held send none of whose attempts may have left is resent under the same request id once its host is back; one whose
// attempt may have left is never resent by the host, however later attempts end.
public partial class AgentLiteSenderTests
{
    static LiteSendInput Held(Guid request) => new(Other, "agent-b2", "held words", Priority: "urgent", Reason: "why", Request: request.ToString("D"));

    // A held item as the first send recorded it (its answer lost), then marked idle, as an offline-held item stands after a restart.
    static async Task<(Custody Custody, EnvelopeBody First)> IdleItem(Rig rig, Guid request)
    {
        var first = new Custody();
        object? sent = null;
        // The send, not the receipt lookups that follow its lost channel.
        rig.Link.Reply = (request, _) => { sent ??= request; throw new IOException("channel lost"); };
        await Custodial(rig, first).SendAsync(Caller, Held(request), default);
        var custody = new Custody();
        custody.Held[request] = first.Held[request];
        custody.Idled.Add(request);
        return (custody, Body(sent!));
    }

    [Theory]
    [InlineData("offline", true)]
    [InlineData("lost", false)]
    [InlineData("not-trusted", false)]
    [InlineData("refused-rate", false)]
    public async Task An_idle_item_stays_resendable_only_while_every_attempt_finds_its_host_offline(string retry, bool idle)
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var marked = true;
        rig.Link.Reply = (_, _) =>
        {
            marked = custody.Idled.Contains(request);
            return retry switch
            {
                "offline" => throw new LitePeerOfflineException("gone"),
                "lost" => throw new IOException("channel lost"),
                "not-trusted" => throw new LitePeerNotTrustedException("not a peer"),
                _ => Task.FromResult(new LiteAck("refused", LiteReceiver.Rate, request.ToString("D"), 0)),
            };
        };
        await Custodial(rig, custody).SendAsync(Caller, Held(request), default);
        Assert.Equal((false, true, idle), (marked, custody.Held.ContainsKey(request), custody.Idled.Contains(request)));
    }

    // A lost acknowledgement, then an offline retry, must never wash out the first attempt's possible effect.
    [Fact]
    public async Task An_item_whose_earlier_attempt_may_have_left_never_becomes_resendable()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var request = Guid.NewGuid();
        rig.Link.Reply = (_, _) => throw new IOException("channel lost");
        await Custodial(rig, custody).SendAsync(Caller, Held(request), default);
        rig.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");
        await Custodial(rig, custody).SendAsync(Caller, Held(request), default);
        Assert.Equal((true, false), (custody.Held.ContainsKey(request), custody.Idled.Contains(request)));
    }

    // #6952 slice 2: an agent's send whose host turns out offline is held for resend and answered pending; it goes when the host is back.
    [Fact]
    public async Task A_send_to_an_offline_host_is_held_answered_pending_and_resent_once_the_host_is_back()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var request = Guid.NewGuid();
        var sender = Custodial(rig, custody);
        rig.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");
        var held = await sender.SendAsync(Caller, Held(request), default);
        Assert.Equal((LiteKind.Pending, AgentLiteSender.HeldText, request.ToString("D"), true), (held.Kind, held.Code, held.Request, custody.IsIdle(request)));
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0));
        Assert.Equal(1, await new LiteSenderResend(sender, () => [.. custody.Held.Values]).RunOnceAsync(default));
        Assert.Empty(custody.Held);
    }

    // Absent from presence: held without opening anything if this sender saw the host lately; refused as before if never, or too long ago.
    [Fact]
    public async Task A_send_to_a_host_absent_now_is_held_only_if_this_sender_saw_it_present_lately()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var sender = new AgentLiteSender(rig.Mode, new CustodialLiteLink(rig.Link, custody), _ => rig.Live, () => rig.Signer, OwnStatic, clock,
            TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20));
        rig.Link.Present = false;
        Assert.Equal(LiteKind.Refused, (await sender.SendAsync(Caller, Held(Guid.NewGuid()), default)).Kind); // never seen
        rig.Link.Present = true;
        sender.Observe();
        rig.Link.Present = false;
        clock.Advance(AgentLiteSender.Remembered);
        var request = Guid.NewGuid();
        var held = await sender.SendAsync(Caller, Held(request), default);
        Assert.Equal((LiteKind.Pending, 0, true), (held.Kind, rig.Link.Opened, custody.IsIdle(request)));
        clock.Advance(TimeSpan.FromTicks(1));
        var late = await sender.SendAsync(Caller, Held(Guid.NewGuid()), default);
        Assert.Equal((LiteKind.Refused, 1), (late.Kind, custody.Held.Count));
        Assert.Contains(AgentLiteSender.NoSuchMachine, late.Code);
    }

    // An offline attempt's answer is its custody's fate when it ends: with another attempt still out, or an earlier attempt that may
    // have left, it is unconfirmed (never undeliverable, so no caller falls back); the last clean one says held.
    [Fact]
    public async Task An_offline_answer_is_unconfirmed_while_another_attempt_is_out_and_held_once_the_last_one_ends()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var sender = new AgentLiteSender(rig.Mode, new CustodialLiteLink(rig.Link, custody), _ => rig.Live, () => rig.Signer, OwnStatic, null,
            TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(20));
        var request = Guid.NewGuid();
        var (entered, gate) = (new TaskCompletionSource(), new TaskCompletionSource());
        rig.Link.Reply = async (_, _) => { entered.SetResult(); await gate.Task; throw new LitePeerOfflineException("gone"); };
        var first = sender.SendAsync(Caller, Held(request), default);
        await entered.Task;
        rig.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");
        var second = await sender.SendAsync(Caller, Held(request), default);
        gate.SetResult();
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.OfflineKept), (second.Kind, second.Code));
        Assert.Equal((LiteKind.Pending, true), ((await first).Kind, custody.IsIdle(request)));
    }

    // A delivery that settles the request while an overlapping attempt is out: that attempt's offline end is not "nothing was queued".
    [Fact]
    public async Task An_offline_attempt_overlapping_a_delivery_is_unconfirmed_not_undeliverable()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var sender = new AgentLiteSender(rig.Mode, new CustodialLiteLink(rig.Link, custody), _ => rig.Live, () => rig.Signer, OwnStatic, null,
            TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(20));
        var request = Guid.NewGuid();
        var (entered, gate) = (new TaskCompletionSource(), new TaskCompletionSource());
        rig.Link.Reply = async (_, _) => { entered.SetResult(); await gate.Task; throw new LitePeerOfflineException("gone"); };
        var offline = sender.SendAsync(Caller, Held(request), default);
        await entered.Task;
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0));
        Assert.Equal(LiteKind.Delivered, (await sender.SendAsync(Caller, Held(request), default)).Kind);
        gate.SetResult();
        var late = await offline;
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.OfflineKept, 0), (late.Kind, late.Code, custody.Held.Count));
    }

    [Fact]
    public async Task A_retry_to_an_absent_host_is_unconfirmed_when_an_earlier_attempt_may_have_left_and_held_when_idle()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var sender = Custodial(rig, custody);
        var (dirty, idle) = (Guid.NewGuid(), Guid.NewGuid());
        rig.Link.Reply = (_, _) => throw new IOException("channel lost");
        await sender.SendAsync(Caller, Held(dirty), default);
        rig.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");
        await sender.SendAsync(Caller, Held(idle), default);
        rig.Link.Present = false;
        var opened = rig.Link.Opened;
        var again = await sender.SendAsync(Caller, Held(dirty), default);
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.OfflineKept, true, false), (again.Kind, again.Code, custody.Held.ContainsKey(dirty), custody.IsIdle(dirty)));
        Assert.Equal((LiteKind.Pending, true), ((await sender.SendAsync(Caller, Held(idle), default)).Kind, custody.IsIdle(idle)));
        Assert.Equal(opened, rig.Link.Opened);
    }

    // After a sender restart (no presence memory) a retry of a request custody holds is answered from that custody, never noSuchMachine.
    [Fact]
    public async Task A_retry_after_the_sender_forgot_the_host_is_answered_from_the_custody_it_already_holds()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var (idle, dirty) = (Guid.NewGuid(), Guid.NewGuid());
        rig.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");
        Assert.Equal(LiteKind.Pending, (await Custodial(rig, custody).SendAsync(Caller, Held(idle), default)).Kind);
        rig.Link.Reply = (_, _) => throw new IOException("channel lost");
        await Custodial(rig, custody).SendAsync(Caller, Held(dirty), default);
        rig.Link.Present = false;
        var restarted = Custodial(rig, custody);
        var opened = rig.Link.Opened;
        Assert.Equal(LiteKind.Pending, (await restarted.SendAsync(Caller, Held(idle), default)).Kind);
        var again = await restarted.SendAsync(Caller, Held(dirty), default);
        Assert.Equal((LiteKind.Unconfirmed, false, opened), (again.Kind, again.NothingSent, rig.Link.Opened));
        Assert.Equal(LiteKind.Refused, (await restarted.SendAsync(Caller, Held(Guid.NewGuid()), default)).Kind); // a new request: as before
    }

    // A held reply keeps its marker, so the send command accepts the held pending (exit 6) rather than calling it unconfirmed.
    [Fact]
    public async Task A_held_reply_keeps_its_reply_marker()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var marker = Guid.NewGuid();
        rig.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");
        var held = await Custodial(rig, custody).SendAsync(Caller with { Session = "01234567-89ab-cdef-0123-456789abcdef" },
            new LiteSendInput(Other, "agent-b2", "answer", ReplyTo: marker), default);
        Assert.Equal((LiteKind.Pending, (Guid?)marker, marker), (held.Kind, held.ReplyTo, custody.Held.Values.Single().ReplyTo!.Value));
    }

    [Fact]
    public async Task A_script_send_to_an_offline_host_is_still_undeliverable_and_released()
    {
        using var rig = new Rig();
        var custody = new Custody();
        rig.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");
        var script = AgentCredential.Script("fixture-credential", Self, "collector", DateTimeOffset.UtcNow);
        Assert.Equal(LiteKind.Undeliverable, (await Custodial(rig, custody).SendAsync(script, new LiteSendInput(Other, "agent-b2", "hello"), default)).Kind);
        Assert.Empty(custody.Held);
    }

    [Fact]
    public async Task The_resend_reseals_the_same_request_for_the_same_principal_once_its_host_is_back_and_settles_on_delivery()
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, first) = await IdleItem(rig, request);
        var sender = Custodial(rig, custody);
        var resend = new LiteSenderResend(sender, () => custody.Held.Values.Where(i => custody.Idled.Contains(i.Request)).ToList());

        rig.Link.Present = false;
        var opened = rig.Link.Opened;
        Assert.Equal((0, opened), (await resend.RunOnceAsync(default), rig.Link.Opened)); // still away: nothing is sent
        rig.Link.Present = true;
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0));
        Assert.Equal(1, await resend.RunOnceAsync(default));

        var again = Body(rig.Link.Request!);
        Assert.Equal((first.Request, first.Principal.Session, first.Principal.Credential, first.Principal.Kind, first.Target.Session, first.DataSha256),
            (again.Request, again.Principal.Session, again.Principal.Credential, again.Principal.Kind, again.Target.Session, again.DataSha256));
        var message = JsonSerializer.SerializeToElement(rig.Link.Request);
        Assert.Equal(("held words", "urgent", "why"), (message.GetProperty("text").GetString(), message.GetProperty("priority").GetString(), message.GetProperty("reason").GetString()));
        Assert.Empty(custody.Held);
        Assert.Equal(0, await resend.RunOnceAsync(default));
    }

    // #6854: a resend the receiver refuses before delivery is never stranded silently. A refusal that may pass (rate, off) leaves the item
    // idle for a later round, after a back-off; a lasting one (the session ended, the sender not allowed) releases it, answered undeliverable.
    [Theory]
    [InlineData(LiteReceiver.Rate, true)]
    [InlineData(LiteReceiver.Off, true)]
    [InlineData(LiteDeliver.InboxBusy + "backpressure: session", true)] // #10727 review (2): the inbox took nothing and may take it later
    [InlineData(LiteReceiver.Target, false)]
    [InlineData(LiteReceiver.Sender, false)]
    public async Task A_resend_refused_before_delivery_is_resent_later_or_released_never_kept_silently(string code, bool again)
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var sender = Custodial(rig, custody);
        var resend = new LiteSenderResend(sender, () => custody.Held.Values.Where(i => custody.Idled.Contains(i.Request)).ToList(), time: clock);
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("refused", code, request.ToString("D"), 0));
        Assert.Equal(1, await resend.RunOnceAsync(default));
        Assert.Equal((again, again), (custody.Held.ContainsKey(request), custody.Idled.Contains(request)));
        if (!again) { return; }
        var opened = rig.Link.Opened;
        Assert.Equal((0, opened), (await resend.RunOnceAsync(default), rig.Link.Opened)); // backing off: not sent again at once
        clock.Advance(LiteSenderResend.RefusedBackOff);
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0));
        Assert.Equal(1, await resend.RunOnceAsync(default));
        Assert.Empty(custody.Held);
    }

    // #6854 Done-when 3: a held message the host stops resending, refused for good or ended unconfirmed, is told to its sending session
    // as a host notice (ids and the code, never the text); a notice not filed yet is tried again next round, and once filed never again.
    // Pending, queued (durable or not) and busy are not non-delivery, so they are never told as "not delivered" (#10086 Q23).
    [Theory]
    [InlineData("refused", LiteReceiver.Target, true)]
    [InlineData("refused", LiteReceiver.Rate, false)]
    [InlineData("unconfirmed", "deliveryFailed", true)]
    [InlineData("delivered", null, false)]
    [InlineData("queued", null, false, true)]
    [InlineData("queued", null, false)]
    [InlineData("pending", null, false)]
    [InlineData("refused", LiteReceiver.Busy, false)]
    public async Task A_held_message_the_host_stops_resending_is_told_to_its_sending_session(string status, string? code, bool told, bool durable = false)
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var sender = custody.Held[request].Sender;
        var notices = new List<(string Session, string Key, string Text)>();
        var filed = false;
        var resend = new LiteSenderResend(Custodial(rig, custody), () => custody.Held.Values.Where(i => custody.Idled.Contains(i.Request)).ToList(),
            notify: (s, k, t) => { notices.Add((s, k, t)); return filed; });
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck(status, code, request.ToString("D"), 0, Durable: durable ? true : null));
        await resend.RunOnceAsync(default);
        Assert.Equal(told ? 1 : 0, notices.Count);
        if (!told) { return; }
        Assert.Equal(sender, notices[0].Session);
        Assert.Contains(request.ToString("D"), notices[0].Text);
        Assert.Contains(code!, notices[0].Text);
        Assert.DoesNotContain("held words", notices[0].Text);
        filed = true;
        await resend.RunOnceAsync(default);
        await resend.RunOnceAsync(default);
        Assert.Equal(2, notices.Count);
        Assert.Equal(notices[0], notices[1]);
    }

    // #10086 Q23/Q29: only a before-delivery refusal (proof nothing was typed or delivered) carries "send it again";
    // every other refusal is told as outcome unknown, check before resending.
    [Theory]
    [InlineData(LiteReceiver.DeliveryFailed, false)]
    [InlineData(LiteCodes.ComposerNotEmpty, false)]
    [InlineData(LiteCodes.NotReplyTarget, false)]
    [InlineData(LiteCodes.NoSuchSession, false)]
    [InlineData(LiteReceiver.NotSameAccount, false)]
    [InlineData(LiteReceiver.Target, true)]
    [InlineData(LiteReceiver.Malformed, true)]
    public async Task A_refusal_after_delivery_may_have_started_is_told_as_unknown_never_send_it_again(string code, bool retry)
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var notices = new List<(string Session, string Key, string Text)>();
        var resend = new LiteSenderResend(Custodial(rig, custody), () => custody.Held.Values.Where(i => custody.Idled.Contains(i.Request)).ToList(),
            notify: (s, k, t) => { notices.Add((s, k, t)); return true; });
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("refused", code, request.ToString("D"), 0));
        await resend.RunOnceAsync(default);
        Assert.Single(notices);
        Assert.Contains(code, notices[0].Text);
        Assert.Equal(retry, notices[0].Text.Contains("send it again"));
        if (!retry) { Assert.Contains("outcome is unknown", notices[0].Text); }
    }

    // #10218: an agent retry that overlaps the host's resend may have delivered (r5060637361) or be unsettled (r5060470372), so even a
    // before-delivery refusal of the resend itself is told as outcome unknown, never "send it again".
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_agent_retry_overlapping_a_resend_is_told_as_unknown_never_send_it_again(bool delivered)
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var s = Custodial(rig, custody);
        var notices = new List<(string Session, string Key, string Text)>();
        var resend = new LiteSenderResend(s, () => custody.Held.Values.Where(i => custody.Idled.Contains(i.Request)).ToList(),
            notify: (a, k, t) => { notices.Add((a, k, t)); return true; });
        var (entered, gate) = (new TaskCompletionSource(), new TaskCompletionSource());
        rig.Link.Reply = async (_, _) => { entered.SetResult(); await gate.Task; return new LiteAck("refused", LiteReceiver.Target, request.ToString("D"), 0); };
        var run = resend.RunOnceAsync(default);
        await entered.Task;
        rig.Link.Reply = delivered
            ? (_, _) => Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0))
            : (_, _) => throw new IOException("channel lost");
        try { await s.SendAsync(Caller, Held(request), default); } catch (IOException) { }
        gate.SetResult();
        await run;
        Assert.NotEmpty(notices);
        Assert.All(notices, n => Assert.DoesNotContain("send it again", n.Text));
        Assert.All(notices, n => Assert.Contains("outcome is unknown", n.Text));
    }

    // #10228: an agent attempt that starts after the resend's flight ended but before its notice is built may have delivered, so the
    // notice is still told as outcome unknown. A later resend of the same id, with no other attempt, gets the plain notice again.
    [Fact]
    public async Task An_agent_attempt_after_the_resend_ends_but_before_its_notice_is_told_as_unknown()
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var s = Custodial(rig, custody);
        var notices = new List<(string Session, string Key, string Text)>();
        var calls = 0;
        var resend = new LiteSenderResend(s, () =>
        {
            if (++calls == 2)
            {
                rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0));
                s.SendAsync(Caller, Held(request), default).GetAwaiter().GetResult();
            }
            return custody.Held.Values.Where(i => custody.Idled.Contains(i.Request)).ToList();
        }, notify: (a, k, t) => { notices.Add((a, k, t)); return true; });
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("refused", LiteReceiver.Target, request.ToString("D"), 0));
        await resend.RunOnceAsync(default);
        Assert.Single(notices);
        Assert.DoesNotContain("send it again", notices[0].Text);
        Assert.Contains("outcome is unknown", notices[0].Text);
        Assert.False(s.Overlapped(request));
    }

    // #6854: the refusal code comes from the peer, so the log line names it only when it is one of the host's known refusal codes; anything
    // else (a newline, a forged log line, a plain but unknown token that may carry private text) is logged as "other".
    [Theory]
    [InlineData("rate\nlite resend 00000000-0000-0000-0000-000000000000 to forged: Delivered", "other")]
    [InlineData("rate\u001b[2J", "other")]
    [InlineData("private_token_123", "other")]
    [InlineData(LiteReceiver.Rate, LiteReceiver.Rate)]
    [InlineData(LiteCodes.QueueHeld, LiteCodes.QueueHeld)]
    public async Task A_refused_resends_logged_code_is_never_the_peers_raw_text(string code, string logged)
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var lines = new List<string>();
        var resend = new LiteSenderResend(Custodial(rig, custody), () => custody.Held.Values.Where(i => custody.Idled.Contains(i.Request)).ToList(), lines.Add);
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("refused", code, request.ToString("D"), 0));
        Assert.Equal(1, await resend.RunOnceAsync(default));
        var line = Assert.Single(lines);
        Assert.EndsWith($"({logged})", line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\u001b', line);
    }

    // #6854: the back-off runs from the refusal, not the start of the round, so a slow earlier send never brings the retry inside the
    // receiver's replay memory.
    [Fact]
    public async Task A_refused_resends_back_off_runs_from_the_refusal_not_the_rounds_start()
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var resend = new LiteSenderResend(Custodial(rig, custody), () => custody.Held.Values.Where(i => custody.Idled.Contains(i.Request)).ToList(), time: clock);
        var slow = TimeSpan.FromSeconds(40);
        rig.Link.Reply = (_, _) => { clock.Advance(slow); return Task.FromResult(new LiteAck("refused", LiteReceiver.Rate, request.ToString("D"), 0)); };
        Assert.Equal(1, await resend.RunOnceAsync(default));
        clock.Advance(LiteSenderResend.RefusedBackOff - slow);
        var opened = rig.Link.Opened;
        Assert.Equal((0, opened), (await resend.RunOnceAsync(default), rig.Link.Opened));
        clock.Advance(slow);
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0));
        Assert.Equal(1, await resend.RunOnceAsync(default));
    }

    // #6854: the back-off is not kept across a restart, but the idle marker's time is: an item marked within the back-off waits out the
    // rest of it, and one marked longer ago (held while its host was away) goes at once.
    [Theory]
    [InlineData(60, false)]
    [InlineData(600, true)]
    public async Task After_a_restart_an_item_marked_idle_within_the_back_off_waits_out_the_rest(int markedSecondsAgo, bool atOnce)
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var marked = clock.GetUtcNow() - TimeSpan.FromSeconds(markedSecondsAgo);
        var resend = new LiteSenderResend(Custodial(rig, custody), () => custody.Held.Values.Where(i => custody.Idled.Contains(i.Request)).ToList(),
            time: clock, idleSince: _ => marked);
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0));
        Assert.Equal(atOnce ? 1 : 0, await resend.RunOnceAsync(default));
        if (atOnce) { return; }
        clock.Advance(LiteSenderResend.RefusedBackOff - TimeSpan.FromSeconds(markedSecondsAgo));
        Assert.Equal(1, await resend.RunOnceAsync(default));
    }

    // A snapshot that went stale (an agent attempt in flight, or the item since released) is refused under the attempt lock, not sent.
    [Fact]
    public async Task A_stale_resend_neither_joins_an_attempt_in_flight_nor_recreates_released_custody()
    {
        using var rig = new Rig();
        var request = Guid.NewGuid();
        var (custody, _) = await IdleItem(rig, request);
        var item = custody.Held[request];
        // A long acknowledgement window, so the agent's attempt is still in flight whatever the machine's load.
        var sender = new AgentLiteSender(rig.Mode, new CustodialLiteLink(rig.Link, custody), _ => rig.Live, () => rig.Signer, OwnStatic, null,
            TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(20));
        var answer = new TaskCompletionSource<LiteAck>();
        rig.Link.Reply = (_, _) => answer.Task;
        var agent = sender.SendAsync(Caller, Held(request), default); // the agent retries; its answer is pending
        var opened = rig.Link.Opened;
        Assert.Equal(0, await new LiteSenderResend(sender, () => [item]).RunOnceAsync(default).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(opened, rig.Link.Opened);
        answer.SetResult(new LiteAck("delivered", null, request.ToString("D"), 0));
        await agent;
        Assert.Empty(custody.Held);
        Assert.Equal(0, await new LiteSenderResend(sender, () => [item]).RunOnceAsync(default));
        Assert.Equal((opened, 0), (rig.Link.Opened, custody.Held.Count));
    }

    [Fact]
    public async Task An_item_held_before_it_carried_its_principal_or_a_script_item_is_never_resent()
    {
        using var rig = new Rig();
        var old = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1", "old words", "normal", null, null, DateTimeOffset.UnixEpoch);
        var script = old with { Request = Guid.NewGuid(), Credential = "c", Kind = "script" };
        Assert.Equal(0, await new LiteSenderResend(Custodial(rig, new Custody()), () => [old, script]).RunOnceAsync(default));
        Assert.Equal(0, rig.Link.Opened);
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void The_outbox_marks_idle_only_held_items_and_an_older_item_still_takes_its_unchanged_retry()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var outbox = new LiteSenderOutbox(profile);
            var item = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1", "words", "normal", null, null, DateTimeOffset.UnixEpoch, "c", "agent");
            outbox.Idle(item.Request); // nothing held: nothing marked
            Assert.True(outbox.Hold(item));
            Assert.Equal((false, 0, null), (outbox.IsIdle(item.Request), outbox.Resendable().Length, outbox.IdleSince(item.Request)));
            var before = DateTimeOffset.UtcNow.AddSeconds(-2); // file times are coarse
            outbox.Idle(item.Request);
            Assert.Equal((true, item), (outbox.IsIdle(item.Request), Assert.Single(outbox.Resendable())));
            Assert.InRange(outbox.IdleSince(item.Request)!.Value, before, DateTimeOffset.UtcNow.AddSeconds(2)); // #6854: the marker's time
            outbox.Attempting(item.Request);
            Assert.Equal((false, 0), (outbox.IsIdle(item.Request), outbox.Resendable().Length));
            outbox.Idle(item.Request);
            var marker = Path.Combine(profile, "lite-outbox", item.Request.ToString("N") + ".idle");
            outbox.Release(item.Request);
            Assert.Equal((0, false), (outbox.ReadUsage().Count, File.Exists(marker)));
            File.WriteAllBytes(marker, []); // a crash between the two deletes leaves an orphan marker: the next open removes it
            Assert.Empty(new LiteSenderOutbox(profile).Resendable());
            Assert.False(File.Exists(marker));

            var older = item with { Request = Guid.NewGuid(), Credential = null, Kind = null };
            Assert.True(outbox.Hold(older));
            Assert.False(outbox.Hold(older with { Credential = "c", Kind = "agent", At = DateTimeOffset.UtcNow })); // the same message: not requestReused
            Assert.Equal(LiteSenderOutbox.Reused, Assert.Throws<LiteCustodyException>(() => outbox.Hold(older with { Text = "other", Credential = "c", Kind = "agent" })).Code);
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    static EnvelopeBody Body(object request)
    {
        Assert.True(Codec.TryBase64Url(JsonSerializer.SerializeToElement(request).GetProperty("envelope").GetString()!, out var bytes));
        return Envelope.Parse(bytes).Body;
    }
}

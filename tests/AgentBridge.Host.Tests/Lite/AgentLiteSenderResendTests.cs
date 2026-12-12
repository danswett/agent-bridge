using System.Text.Json;
using AgentBridge.AgentEnvelope;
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
        rig.Link.Reply = (_, _) => throw new IOException("channel lost");
        await Custodial(rig, first).SendAsync(Caller, Held(request), default);
        var custody = new Custody();
        custody.Held[request] = first.Held[request];
        custody.Idled.Add(request);
        return (custody, Body(rig.Link.Request!));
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

    [Fact]
    public async Task A_fresh_send_to_an_offline_host_still_releases_its_custody_and_is_not_resendable()
    {
        using var rig = new Rig();
        var custody = new Custody();
        rig.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");
        Assert.Equal(LiteKind.Undeliverable, (await Custodial(rig, custody).SendAsync(Caller, Held(Guid.NewGuid()), default)).Kind);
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
            Assert.Equal((false, 0), (outbox.IsIdle(item.Request), outbox.Resendable().Length));
            outbox.Idle(item.Request);
            Assert.Equal((true, item), (outbox.IsIdle(item.Request), Assert.Single(outbox.Resendable())));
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

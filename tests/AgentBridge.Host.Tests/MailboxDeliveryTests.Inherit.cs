using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

// #6760 / #8824: mail a resumed session inherits, judged on the new incarnation's fences.
public sealed partial class MailboxDeliveryTests
{
    // #8824 Q17 P1: with restrictions on, the offer's target fence pins its launch capture, so the retained trust must not
    // carry it; recovery judges the relaunched target on its own new capture. Through a real LiteDeliver offer.
    [Fact]
    public async Task A_real_offer_filed_under_restrictions_stays_readable_after_an_authenticated_same_session_relaunch()
    {
        var sessions = new NoSessions(new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)));
        var launches = new LiteLaunchLog(sessions.ProcessOf);
        launches.Launched(S, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.AllowAll });
        var settings = new AgentMessagingSettings { Remote = AgentMessagingSettings.OwnAccount, RemoteSet = true, LaneDelivery = true, AllowAllLaunchedTargets = true };
        var fence = LiteComposition.TargetFence(launches, () => settings, () => true);
        Rig rig = null!;
        inherit = (e, _) => rig.Blobs.GetValueOrDefault(e.Id) is { } item && sessions.Process is { } live && live != item.Process
            ? LiteComposition.RecoveryFence(sessions, fence, () => "acct")(item with { Process = live }) : null;
        rig = Open();
        var deliver = new LiteDeliver([new AllowlistedAllTargetsGate(launches, () => settings)], sessions, new NoReplies(), new NoReplies(),
            _ => { }, time, fence, () => "acct") { Lane = rig.Lane };
        const string text = "words for the relaunch";
        var request = Guid.NewGuid();
        await deliver.DeliverAsync(new VerifiedEnvelope(new EnvelopeBody(request.ToString("D"), "acct", "g", [],
            new AgentPrincipal("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher"), new AgentChain("root", 0, null, 0, 1, []),
            new AgentProvenance(null, default, null), "message", new AgentTarget("acct", "HOST", S, null),
            EnvelopeBody.HashOf(Encoding.UTF8.GetBytes(text)), 0, 0), []), text, default);
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        var item = rig.Blobs[request];

        sessions.Process = new(43, new DateTimeOffset(target.StartedAt + 1, TimeSpan.Zero));
        launches.Launched(S, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.AllowAll });
        Assert.True(rig.Mail!.Readable(item, () => false));
        settings = settings with { AllowAllLaunchedTargets = false }; // recovery still judges the new target's grant
        Assert.False(rig.Mail.Readable(item, () => false));
    }

    // #8824 Q17 P1: an account change seen while inherited mail is held stays seen; restoring the account never revives it,
    // though the incarnation that filed it is gone (the resume inherited it, so that mismatch alone never latches).
    [Fact]
    public void Inherited_mail_keeps_an_observed_account_revocation_after_the_account_returns()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1);
        var signedIn = "account";
        inherit = (_, _) => (() => signedIn == "account", () => signedIn != "account");
        var rig = Open();
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account",
            new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, durable: item).State);
        current = false; doors.Close(target); doors.Advertise(resumed);
        Assert.True(rig.Mail!.Readable(item, () => false));
        signedIn = "other";
        Assert.False(rig.Mail.Readable(item, () => false));
        signedIn = "account";
        Assert.False(rig.Mail.Readable(item, () => false));
    }

    // #8824 review: a resumed session's reliable mail whose payload is briefly unreadable (a sharing lock) cannot rebuild its
    // inherited authority; it is held, never judged on the dead incarnation's retained fence and dropped as revoked.
    [Fact]
    public void Inherited_mail_whose_payload_is_briefly_unreadable_is_held_not_dropped_as_revoked()
    {
        var (readable, resumed) = (true, new DoorbellTarget(S, 43, target.StartedAt + 1)); DoorbellTarget? now = target;
        inherit = (_, _) => readable ? (() => true, () => false) : null;
        bound = _ => now;
        var rig = Open();
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, () => revoked, durable: item).State);
        current = false; doors.Close(target); doors.Advertise(resumed); now = resumed;
        (readable, revoked) = (false, true); // the retained fence pins the replaced incarnation
                Assert.False(rig.Mail!.Authorized(S));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        readable = true;
        Assert.True(rig.Mail.Readable(item, () => false));
    }

    // #8824 review: a resume is any change of the bound incarnation that does not start earlier (a PID-only change included, as
    // Inherit judges it). While its payload is unreadable the read is held even though the filing fence still says readable,
    // and once rebuilt the doorbell is owed to the live incarnation, not the closed one that filed it.
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void Inherited_mail_is_never_judged_on_the_filing_fence_and_is_owed_to_the_resume(int startedLater)
    {
        var (readable, resumed) = (true, new DoorbellTarget(S, 43, target.StartedAt + startedLater)); DoorbellTarget? now = target;
        inherit = (_, _) => readable ? (() => true, () => false) : null;
        bound = _ => now;
        var rig = Open();
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, () => revoked, durable: item).State);
        doors.Close(target); doors.Advertise(resumed); now = resumed;
        readable = false;
        Assert.False(rig.Mail!.Readable(item, () => true));
        revoked = true;
        Assert.False(rig.Mail.Authorized(S));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        readable = true;
        Assert.True(rig.Mail.Readable(item, () => false));
        Assert.Equal(resumed, rig.Mail.Owed(S));
    }

    // #8824 review: an inherited revocation latches for the incarnation that saw it; a later relaunch is judged anew on its own fence.
    [Fact]
    public void An_inherited_revocation_stays_with_its_incarnation_and_a_later_relaunch_is_judged_anew()
    {
        var (first, second) = (new DoorbellTarget(S, 43, target.StartedAt + 1), new DoorbellTarget(S, 44, target.StartedAt + 2));
        DoorbellTarget? now = target; var revoked = false;
        inherit = (_, _) => (() => true, () => revoked);
        bound = _ => now;
        var rig = Open();
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, durable: item).State);
        current = false; doors.Close(target); doors.Advertise(first); now = first;
        revoked = true;
        Assert.False(rig.Mail!.Readable(item, () => false));
        revoked = false;
        Assert.False(rig.Mail.Readable(item, () => false));
        doors.Close(first); doors.Advertise(second); now = second;
        Assert.True(rig.Mail.Readable(item, () => false));
    }

    // #8824: a read whose probe sampled no revocation still sees one another read latched meanwhile (RevocationLatch.Probe's rule).
    [Fact]
    public void An_inherited_read_that_sampled_no_revocation_honours_one_a_racing_read_latched()
    {
        Rig rig = null!; DeliveryQueueItem item = null!; var (race, revoked) = (false, false);
        inherit = (_, _) => (() => true, () =>
        {
            if (!race) { return revoked; }
            (race, revoked) = (false, true); Assert.False(rig.Mail!.Readable(item, () => false)); revoked = false; // the racing read latches
            return false;
        });
        rig = Open();
        item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, durable: item).State);
        current = false; doors.Close(target); doors.Advertise(new DoorbellTarget(S, 43, target.StartedAt + 1));
        Assert.True(rig.Mail!.Readable(item, () => false));
        race = true;
        Assert.False(rig.Mail.Readable(item, () => false));
    }

    // #8824 Q19 P1: a late probe of an older incarnation that saw a revocation never erases the one a newer incarnation latched meanwhile.
    [Fact]
    public void A_late_older_incarnation_probe_never_erases_a_newer_incarnations_revocation()
    {
        var (first, second) = (new DoorbellTarget(S, 43, target.StartedAt + 1), new DoorbellTarget(S, 44, target.StartedAt + 2));
        Rig rig = null!; DeliveryQueueItem item = null!; DoorbellTarget? now = target; var (race, revoked) = (false, false);
        inherit = (_, _) => (() => true, () =>
        {
            if (!race) { return revoked; }
            race = false; // the old probe pauses having sampled `first`; a relaunch's read latches `second`
            doors.Close(first); doors.Advertise(second); now = second;
            revoked = true; Assert.False(rig.Mail!.Readable(item, () => false));
            return true;
        });
        bound = _ => now;
        rig = Open();
        item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, durable: item).State);
        current = false; doors.Close(target); doors.Advertise(first); now = first;
        race = true;
        Assert.False(rig.Mail!.Readable(item, () => false));
        revoked = false; // the account came back; `second` is unchanged
        Assert.False(rig.Mail.Readable(item, () => false));
    }

    // #8824 review: the session source can rebuild inherited authority before the new incarnation is advertised; until it is,
    // the mail is held (never readable, never latched on an unknown incarnation), then judged on the advertised one.
    [Fact]
    public void Inherited_mail_is_held_while_the_live_incarnation_is_not_yet_known()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1); DoorbellTarget? now = target; var revoked = false;
        inherit = (_, _) => (() => true, () => revoked);
        bound = _ => now;
        var rig = Open();
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, durable: item).State);
        current = false; doors.Close(target); now = null;
        Assert.False(rig.Mail!.Readable(item, () => true));
        revoked = true;
        Assert.False(rig.Mail.Readable(item, () => true));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        revoked = false; doors.Advertise(resumed); now = resumed;
        Assert.True(rig.Mail.Readable(item, () => false));
    }

    // #8824 review: when a resume's inherited authority cannot be rebuilt, no doorbell is owed, not even to the filing
    // incarnation whose proof is still retained (Known holds the mail meanwhile).
    [Fact]
    public void No_doorbell_is_owed_to_the_filing_incarnation_while_a_resumes_authority_is_unavailable()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1); DoorbellTarget? now = target; var readable = true;
        inherit = (_, _) => readable ? (() => true, () => false) : null;
        bound = _ => now;
        var rig = Open();
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, durable: item).State);
        Assert.Equal(target, rig.Mail!.Owed(S));
        now = resumed; readable = false; // the filing incarnation's proof is still retained
        Assert.Null(rig.Mail.Owed(S));
    }

    // #8824 review: a relaunch racing the inherit rebuild never lets the new incarnation's revocation latch against the old one,
    // and no doorbell is owed to the incarnation sampled before it.
    [Fact]
    public void A_relaunch_during_the_inherit_rebuild_is_held_not_latched_or_owed()
    {
        var (first, second) = (new DoorbellTarget(S, 43, target.StartedAt + 1), new DoorbellTarget(S, 44, target.StartedAt + 2));
        DoorbellTarget? now = target; var (race, revoked) = (false, false);
        inherit = (_, _) =>
        {
            if (race) { race = false; doors.Advertise(second); now = second; revoked = true; } // `first` is replaced mid-rebuild
            return (() => true, () => revoked);
        };
        bound = _ => now;
        var rig = Open();
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, durable: item).State);
        current = false; doors.Close(target); doors.Advertise(first); now = first;
        race = true;
        Assert.Null(rig.Mail!.Owed(S));
        (race, revoked) = (false, false);
        doors.Close(second); doors.Advertise(first); now = first;
        race = true;
        Assert.False(rig.Mail.Readable(item, () => false));
        (revoked, now) = (false, first); // judged on `first` again: nothing latched against it
        Assert.True(rig.Mail.Readable(item, () => false));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
    }

    // #9890 review: a resume landing after the authority was chosen on the filing incarnation (here, during the filing fence's own probe)
    // holds the reliable mail; it is never read or dropped as revoked on that fence, and the next judgement inherits it.
    [Fact]
    public void A_resume_during_the_filing_fences_probe_holds_the_mail_and_the_next_judgement_inherits_it()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1); DoorbellTarget? now = target;
        var resumeOnProbe = false;
        inherit = (_, _) => now != target ? (() => true, () => false) : null; // a rebuild exists only for a newer incarnation
        bound = _ => now;
        var rig = Open();
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        bool Probe(bool seen) { if (resumeOnProbe) { now = resumed; return true; } return seen; }
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => Probe(current), () => Probe(revoked), durable: item).State);
        resumeOnProbe = true;
        Assert.False(rig.Mail!.Authorized(S));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        resumeOnProbe = false;
        Assert.True(rig.Mail.Readable(item, () => false));
    }

    // #9890 review: the inherited authority cannot be rebuilt and discovery changes before the mail is judged (the session briefly
    // unadvertised): one sample of the live incarnation holds it, never judged on the filing fence that pins the replaced one.
    [Fact]
    public void A_failed_rebuild_racing_a_discovery_change_holds_the_mail_on_one_sample_of_the_live_incarnation()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1); DoorbellTarget? now = target;
        var rebuilt = true;
        inherit = (_, _) => { if (rebuilt) { return (() => true, () => false); } now = null; return null; };
        bound = _ => now;
        var rig = Open();
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, () => revoked, durable: item).State);
        doors.Close(target); doors.Advertise(resumed);
        (now, rebuilt) = (resumed, false);
        Assert.False(rig.Mail!.Readable(item, () => true)); // the filing fence still says readable
        (now, revoked) = (resumed, true); // the filing fence pins the replaced incarnation
        Assert.False(rig.Mail.Authorized(S));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        (now, rebuilt) = (resumed, true);
        Assert.True(rig.Mail.Readable(item, () => false));
    }
}

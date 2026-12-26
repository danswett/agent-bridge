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
    // #8824 Q17 P1: under restrictions the retained trust never carries the offer's launch-pinned target fence (real LiteDeliver offer).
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

    // #8824 Q17 P1: an account change seen while inherited mail is held stays seen; restoring the account never revives it.
    [Fact]
    public void Inherited_mail_keeps_an_observed_account_revocation_after_the_account_returns()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1);
        var signedIn = "account";
        inherit = (_, _) => (() => signedIn == "account", () => signedIn != "account");
        var rig = Open(); var item = Filed(rig);
        current = false; doors.Close(target); doors.Advertise(resumed);
        Assert.True(rig.Mail!.Readable(item, () => false));
        signedIn = "other";
        Assert.False(rig.Mail.Readable(item, () => false));
        signedIn = "account";
        Assert.False(rig.Mail.Readable(item, () => false));
    }

    // #8824 review: any non-earlier change of the bound incarnation is a resume; an unreadable payload is held, then the doorbell goes to the live one.
    [Theory]
    [InlineData(1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void Inherited_mail_is_never_judged_on_the_filing_fence_and_is_owed_to_the_resume(int startedLater, bool filingClosed)
    {
        var (readable, resumed) = (true, new DoorbellTarget(S, 43, target.StartedAt + startedLater)); DoorbellTarget? now = target;
        inherit = (_, _) => readable ? (() => true, () => false) : null; bound = _ => now;
        var rig = Open(); var item = Filed(rig, () => current, () => revoked);
        current = !filingClosed; doors.Close(target); doors.Advertise(resumed); now = resumed;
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
        inherit = (_, _) => (() => true, () => revoked); bound = _ => now;
        var rig = Open(); var item = Filed(rig);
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
        rig = Open(); item = Filed(rig);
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
        }); bound = _ => now;
        rig = Open(); item = Filed(rig);
        current = false; doors.Close(target); doors.Advertise(first); now = first;
        race = true;
        Assert.False(rig.Mail!.Readable(item, () => false));
        revoked = false; // the account came back; `second` is unchanged
        Assert.False(rig.Mail.Readable(item, () => false));
    }

    // #8824 review: inherited mail is held until the new incarnation is advertised, then judged on it.
    [Fact]
    public void Inherited_mail_is_held_while_the_live_incarnation_is_not_yet_known()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1); DoorbellTarget? now = target; var revoked = false;
        inherit = (_, _) => (() => true, () => revoked); bound = _ => now;
        var rig = Open(); var item = Filed(rig);
        current = false; doors.Close(target); now = null;
        Assert.False(rig.Mail!.Readable(item, () => true));
        revoked = true;
        Assert.False(rig.Mail.Readable(item, () => true));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        revoked = false; doors.Advertise(resumed); now = resumed;
        Assert.True(rig.Mail.Readable(item, () => false));
    }

    // #8824 review: when inherited authority cannot be rebuilt, no doorbell is owed, even to the filing incarnation.
    [Fact]
    public void No_doorbell_is_owed_to_the_filing_incarnation_while_a_resumes_authority_is_unavailable()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1); DoorbellTarget? now = target; var readable = true;
        inherit = (_, _) => readable ? (() => true, () => false) : null; bound = _ => now;
        var rig = Open(); var item = Filed(rig);
        Assert.Equal(target, rig.Mail!.Owed(S));
        now = resumed; readable = false; // the filing incarnation's proof is still retained
        Assert.Null(rig.Mail.Owed(S));
    }

    // #8824 review: a relaunch racing the inherit rebuild never latches against the old incarnation nor owes it a doorbell.
    [Fact]
    public void A_relaunch_during_the_inherit_rebuild_is_held_not_latched_or_owed()
    {
        var (first, second) = (new DoorbellTarget(S, 43, target.StartedAt + 1), new DoorbellTarget(S, 44, target.StartedAt + 2));
        DoorbellTarget? now = target; var (race, revoked) = (false, false);
        inherit = (_, _) =>
        {
            if (race) { race = false; doors.Advertise(second); now = second; revoked = true; } // `first` is replaced mid-rebuild
            return (() => true, () => revoked);
        }; bound = _ => now;
        var rig = Open(); var item = Filed(rig);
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

    // #9890 review: a resume after the authority was chosen on the filing incarnation holds the mail; the next judgement inherits it.
    [Fact]
    public void A_resume_during_the_filing_fences_probe_holds_the_mail_and_the_next_judgement_inherits_it()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1); DoorbellTarget? now = target;
        var resumeOnProbe = false;
        inherit = (_, _) => now != target ? (() => true, () => false) : null; // a rebuild exists only for a newer incarnation
        bound = _ => now;
        var rig = Open();
        bool Probe(bool seen) { if (resumeOnProbe) { now = resumed; return true; } return seen; }
        var item = Filed(rig, () => Probe(current), () => Probe(revoked));
        resumeOnProbe = true;
        Assert.False(rig.Mail!.Authorized(S));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        resumeOnProbe = false;
        Assert.True(rig.Mail.Readable(item, () => false));
    }

    // #9890 review: unrebuildable authority plus a discovery change holds the mail on one live sample, never the filing fence.
    [Fact]
    public void A_failed_rebuild_racing_a_discovery_change_holds_the_mail_on_one_sample_of_the_live_incarnation()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1); DoorbellTarget? now = target;
        var rebuilt = true;
        inherit = (_, _) => { if (rebuilt) { return (() => true, () => false); } now = null; return null; }; bound = _ => now;
        var rig = Open(); var item = Filed(rig, () => current, () => revoked);
        doors.Close(target); doors.Advertise(resumed);
        (now, rebuilt) = (resumed, false);
        Assert.False(rig.Mail!.Readable(item, () => true)); // the filing fence still says readable
        (now, revoked) = (resumed, true); // the filing fence pins the replaced incarnation
        Assert.False(rig.Mail.Authorized(S));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        (now, rebuilt) = (resumed, true);
        Assert.True(rig.Mail.Readable(item, () => false));
    }

    // #9890 Q24 P1: no live incarnation after a resume (discovery null) holds inheritable mail; the filing fence's revocation never drops it.
    [Fact]
    public void A_retained_filing_revocation_never_drops_inheritable_mail_while_discovery_is_null()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1); DoorbellTarget? now = target; var rebuilt = false;
        inherit = (_, _) => rebuilt ? (() => true, () => false) : null; bound = _ => now;
        var rig = Open(); var item = Filed(rig, () => current, () => revoked);
        doors.Close(target); now = null;
        Assert.False(rig.Mail!.Readable(item, () => true));
        revoked = true;
        Assert.False(rig.Mail.Authorized(S));
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        (revoked, rebuilt) = (false, true); doors.Advertise(resumed); now = resumed;
        Assert.True(rig.Mail.Readable(item, () => false));
    }

    // #9890 Q24 P1: callbacks inherited for B, judged after a second resume to C, never drop the mail on B's latch.
    [Fact]
    public void Callbacks_inherited_for_one_resume_never_drop_mail_after_a_second_resume()
    {
        var (b, c) = (new DoorbellTarget(S, 43, target.StartedAt + 1), new DoorbellTarget(S, 44, target.StartedAt + 2));
        DoorbellTarget? now = target; var (revoked, flip) = (false, Guid.Empty);
        inherit = (e, _) => { if (e.Id == flip) { now = c; } return (() => true, () => revoked); }; // C lands after `item` was judged on B
        bound = _ => now;
        var rig = Open(); var (item, later) = (Filed(rig), Filed(rig));
        current = false; doors.Close(target); doors.Advertise(b); now = b;
        revoked = true; Assert.False(rig.Mail!.Readable(item, () => false)); revoked = false; // B latched
        flip = later.Request;
        Assert.False(rig.Mail.Authorized(S));
        Assert.All(rig.Journal.Mailbox(S), e => Assert.Equal("mailboxed", e.State));
        Assert.True(rig.Mail.Readable(item, () => false));
    }

    // #10203 P1: `item` is judged revoked on B, then C resumes while `later` is judged; the drop is skipped, so C inherits both.
    [Fact]
    public void A_resume_between_judging_and_the_drop_drops_nothing()
    {
        var (b, c) = (new DoorbellTarget(S, 43, target.StartedAt + 1), new DoorbellTarget(S, 44, target.StartedAt + 2));
        DoorbellTarget? now = target; var flip = Guid.Empty;
        inherit = (e, _) => (() => true, () => { if (e.Id == flip) { now = c; return false; } return true; });
        bound = _ => now;
        var rig = Open(); var (item, later) = (Filed(rig), Filed(rig));
        current = false; doors.Close(target); doors.Advertise(b); now = b;
        flip = later.Request;
        Assert.False(rig.Mail!.Authorized(S));
        Assert.All(rig.Journal.Mailbox(S), e => Assert.Equal("mailboxed", e.State));
    }

    DeliveryQueueItem Filed(Rig rig, Func<bool>? isCurrent = null, Func<bool>? isRevoked = null)
    {
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, isCurrent ?? (() => current), isRevoked, durable: item).State);
        return item;
    }
}

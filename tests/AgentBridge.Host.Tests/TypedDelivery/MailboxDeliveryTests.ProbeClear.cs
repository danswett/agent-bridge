using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class MailboxDeliveryTests
{
    // TypedDelivery contract, Chief S54 P0 (Dec 16, leads idle behind "submit deferred reason=composerNotEmpty idle=true"): a probe
    // cut short with nothing of ours to enter, or one whose Enter went but the CLI never took, sat in an idle box, and every typed
    // delivery after it deferred on a box that was not empty. Its own words are cleared, with no Enter. Owner HOLD (Dec 13): the held
    // mail is never typed; the cleared probe is tried again at the next Reprobe. A clear that never reads empty is retried at most twice.
    [Fact]
    public async Task A_probe_cut_short_is_cleared_and_the_held_mail_stays_held_until_the_next_probe()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        composer.RefuseEnter = true;
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        (composer.RefuseEnter, composer.Clears) = (false, true); // Proof false: nothing of ours to enter
        await rig.Lane.DeliverNextAsync(S);
        Assert.Equal((1, 0, false), (composer.Wiped, composer.Entered, composer.Holding));
        Assert.Empty(typed); Assert.Single(composer.Typed);
        Offer(rig, "later words");
        await rig.Lane.DeliverNextAsync(S);
        Assert.Empty(typed); Assert.Single(composer.Typed); Assert.Equal(1, composer.Wiped);
        time.Advance(DeliveryLaneScheduler.Reprobe);
        await rig.Lane.DeliverNextAsync(S);
        Assert.Empty(typed); Assert.Equal(2, composer.Typed.Count);
    }

    [Theory, InlineData(true), InlineData(null)]
    public async Task A_probe_still_in_an_idle_box_after_its_window_is_cleared_at_most_twice(bool? clears)
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        (composer.Holding, composer.Clears) = (true, clears); // its Enter went, but the CLI never took the line
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(0, composer.Wiped); // inside the window: no key
        for (var sweep = 1; sweep <= 3; sweep++)
        {
            time.Advance(TimeSpan.FromMinutes(3));
            await rig.Lane.DeliverNextAsync(S);
            Assert.Equal(clears == true ? 1 : Math.Min(sweep, 2), composer.Wiped);
        }
        Assert.Empty(typed); // Owner HOLD: a cleared probe never releases the held mail as typed
        Assert.Single(composer.Typed); Assert.Equal(0, composer.Entered);
    }

    // #7243 review P1: the hold's ten-minute wake must not suppress the two-minute recovery. Driven only as the dispatch pump drives
    // the lane (a pass while HasPending, else the clock jumps to WakeAt), a probe left in an idle box is cleared after its window, and the
    // next Reprobe probes fresh instead of an owed fresh probe shadowing the recovery forever.
    [Fact]
    public async Task A_probe_left_in_an_idle_box_is_recovered_at_its_window_under_the_pump_not_shadowed_by_the_next_probe()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        (composer.Holding, composer.Clears) = (true, true); // its Enter went, but the CLI never took the line
        var start = time.GetUtcNow();
        await Pump(rig, TimeSpan.FromMinutes(3));
        Assert.Equal((1, 0, 1), (composer.Wiped, composer.Entered, composer.Typed.Count));
        await Pump(rig, DeliveryLaneScheduler.Reprobe);
        Assert.Equal(2, composer.Typed.Count); Assert.Empty(typed); // probed again, never typed (owner HOLD)
        Assert.True(time.GetUtcNow() - start < TimeSpan.FromMinutes(14));
    }

    // #8543 review: Claude has no own-text clear, so a probe whose Enter it never took is entered once more on an exact read (bounded
    // like a clear), and a recovery that keys nothing still spends one of its tries: it never retries every pass, shadowing fresh probes.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_Claude_probe_left_in_an_idle_box_is_entered_again_or_its_keyless_recovery_is_bounded(bool reenters)
    {
        agent = AgentKind.Claude;
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        (composer.Holding, composer.Reenters) = (true, reenters); // its Enter went, but Claude never took the line; Clears false
        await Pump(rig, DeliveryLaneScheduler.Reprobe - TimeSpan.FromMinutes(1));
        Assert.Equal((reenters ? 1 : 2, !reenters), (composer.Reentered, composer.Holding));
        Assert.Empty(typed); Assert.Single(composer.Typed); Assert.Equal(0, composer.Entered);
    }

    // #8543 review: a Claude probe interrupted before its Enter, with nothing of ours to enter, clear or enter again, stays a leftover.
    // Each recovery keys nothing yet still spends a try, so the lane is not selected every pass: after MaxSweeps it waits for Reprobe.
    [Fact]
    public async Task An_interrupted_Claude_probe_with_no_ownership_spends_its_tries_and_then_waits_for_the_next_probe()
    {
        agent = AgentKind.Claude;
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        composer.RefuseEnter = true;
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        composer.RefuseEnter = false; // Proof, Clears and Reenters all false: the words are not provably ours
        await Pump(rig, DeliveryLaneScheduler.Reprobe - TimeSpan.FromMinutes(1));
        Assert.Equal((3, 2, 2, 0), (composer.Prefixed, composer.Wiped, composer.Reentered, composer.Entered)); // the fresh probe, then two recoveries
        Assert.False(rig.Lane.HasPending(S));
        Assert.True(rig.Lane.WakeAt(S) > time.GetUtcNow());
        Assert.Empty(typed); Assert.Single(composer.Typed); Assert.True(composer.Holding); // no partial text submitted
        // #8543 review Gz5ry: past Reprobe the owed fresh probe is refused by the words still in the box; each refusal renews the
        // cooldown, so the lane is not retried every pass, and nothing is typed.
        var passes = await Pump(rig, 3 * DeliveryLaneScheduler.Reprobe);
        Assert.InRange(passes, 1, 6);
        Assert.False(rig.Lane.HasPending(S)); Assert.True(rig.Lane.WakeAt(S) > time.GetUtcNow());
        Assert.Empty(typed); Assert.Single(composer.Typed); Assert.Equal(0, composer.Entered); Assert.True(composer.Holding);
    }

    // The dispatch pump's contract, without its timers: a pass while work is pending (retried on its backoff), else sleep until WakeAt.
    // Returns the passes that delivered.
    async Task<int> Pump(Rig rig, TimeSpan span)
    {
        var end = time.GetUtcNow() + span; var delivered = 0;
        for (var pass = 0; pass < 2000 && time.GetUtcNow() < end; pass++)
        {
            if (rig.Lane.HasPending(S)) { delivered++; await rig.Lane.DeliverNextAsync(S); time.Advance(TimeSpan.FromSeconds(2)); continue; }
            var wake = rig.Lane.WakeAt(S) is { } at && at < end ? at : end;
            time.Advance(wake > time.GetUtcNow() ? wake - time.GetUtcNow() : TimeSpan.FromSeconds(1));
        }
        return delivered;
    }

    [Fact]
    public async Task A_probe_cut_short_whose_words_the_person_cleared_is_probed_fresh_and_never_strands_the_lane()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        composer.RefuseEnter = true;
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        (composer.RefuseEnter, composer.Holding) = (false, false); // the person emptied the box: nothing of ours to enter or clear
        await rig.Lane.DeliverNextAsync(S);
        Assert.Single(composer.Typed);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(2, composer.Typed.Count); Assert.False(composer.Holding);
    }
}

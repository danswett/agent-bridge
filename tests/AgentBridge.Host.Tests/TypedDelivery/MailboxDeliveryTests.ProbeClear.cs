using AgentBridge.Host;
using Xunit;

public sealed partial class MailboxDeliveryTests
{
    // TypedDelivery contract, Chief S54 P0 (Dec 16, leads idle behind "submit deferred reason=composerNotEmpty idle=true"): a probe
    // cut short with nothing of ours to enter, or one whose Enter went but the CLI never took, sat in an idle box, and every typed
    // delivery after it deferred on a box that was not empty. Its own words are cleared, with no Enter; probing then ends for the
    // incarnation and the held mail is typed in the same pass. A clear that never reads empty is retried at most twice.
    [Fact]
    public async Task A_probe_cut_short_is_cleared_and_the_held_mail_is_typed_with_no_second_probe()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        composer.RefuseEnter = true;
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        (composer.RefuseEnter, composer.Clears) = (false, true); // Proof false: nothing of ours to enter
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal((1, 0, false), (composer.Wiped, composer.Entered, composer.Holding));
        Assert.Contains("private words", Assert.Single(typed)); Assert.Single(composer.Typed);
        Offer(rig, "later words");
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(2, typed.Count); Assert.Single(composer.Typed); Assert.Equal(1, composer.Wiped);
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
        Assert.Equal(clears == true ? 1 : 0, typed.Count);
        Assert.Single(composer.Typed); Assert.Equal(0, composer.Entered);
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

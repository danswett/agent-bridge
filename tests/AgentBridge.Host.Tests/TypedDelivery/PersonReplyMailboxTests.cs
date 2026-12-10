using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class PersonReplyMailboxTests
{
    [Theory, InlineData("pin"), InlineData("restart"), InlineData("closed")]
    public async Task A_second_choice_typed_route_keeps_its_original_person_authority(string changed)
    {
        var (intent, channel) = (ReplyIntent.Steer, new Channel("phone"));
        onDisk = () => mode = MessageDeliverySettings.Off; // The probe chose mail; the scheduler chooses again.
        var result = Assert.IsType<ReplyResult>(await Reply(Service(), "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" }, live: () => intent, channel: channel));
        Assert.Equal((AnswerOutcome.Unconfirmed, (ReplyStage?)null), (result.Outcome, result.Stage));
        Assert.Empty(Mail());
        if (changed == "restart") { lane.Dispose(); lane = Lane(); }
        var scheduler = lane.Resolve().Scheduler!;
        await lane.Screens.RefreshAsync(S);
        if (changed == "pin") { intent = ReplyIntent.Unknown; } else if (changed == "closed") { channel.Open = false; intent = ReplyIntent.Unknown; }
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(S));
        Assert.Empty(replier.Typed);
        if (changed != "pin") { Assert.Empty(scheduler.PendingTargets()); return; }
        intent = ReplyIntent.Steer;
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(S));
        Assert.Single(replier.Typed);
    }
}

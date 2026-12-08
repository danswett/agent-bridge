using AgentBridge.Host;
using Xunit;

// outcome_guard (#4791) for #6191: typed delivery to a session whose mail rang a doorbell waits at each lane safe point
// (DeliveryLaneScheduler's Settle) until that ring settles or retires on positive evidence. Unknown evidence holds it with no
// key and no 120 s timeout; a replacement process retires the ring at once, keyless, and the typed words go.
public sealed partial class MailboxActivationTests
{
    [Theory, InlineData("no-message"), InlineData("replaced")]
    public async Task Typed_delivery_behind_a_doorbell_holds_on_unknown_evidence_and_goes_once_the_ring_retires(string then)
    {
        if (!OperatingSystem.IsWindows()) { return; } // the queue store keeps items under DPAPI
        var (lane, pump) = Open(reader: true);
        using var owned = lane;
        await using var pumping = pump;
        await Send(lane, pump, "private words");
        Assert.Equal((0, 2), (typed.Sent.Count, console.Sent.Count)); // mailed: one doorbell and its Enter
        mode = MessageDeliverySettings.Off;
        if (then == "replaced") { source.Process = new(43, Started.AddMinutes(1)); source.Change(); }
        source.Activity = new() { UserMessage = then == "replaced" ? "a person's words" : null, TurnCount = 1 };
        await Send(lane, pump, "typed words");
        if (then == "no-message") { Assert.Empty(typed.Sent); time.Advance(TimeSpan.FromSeconds(121)); await Send(lane, pump, "more typed words"); }
        Assert.Equal(then == "replaced" ? [S] : [], typed.Sent);
        Assert.Equal(2, console.Sent.Count);
    }
}

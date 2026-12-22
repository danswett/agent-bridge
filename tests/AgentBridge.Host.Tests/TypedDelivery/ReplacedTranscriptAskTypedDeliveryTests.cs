using AgentBridge.Host.Delivery.Copilot;
using Xunit;

// #6682: the transcript read that holds a Copilot send while an ask_user is open (ReplyService's last check before typing)
// forgets that ask when the file is replaced by another of the same or greater length, rather than reading on from the old
// offset and keeping it. The source's session refresh drops the read altogether; this is the window before it does.
public sealed class ReplacedTranscriptAskTypedDeliveryTests : IDisposable
{
    const string Id = "99999999-9999-4999-8999-999999999999";
    readonly Fixture fixture = new();

    public void Dispose() => fixture.Dispose();

    [Fact]
    public void A_send_held_by_an_open_question_is_admitted_once_the_transcript_is_replaced_without_it()
    {
        var events = fixture.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3),
            Copilot.ToolStart("q", "ask_user", new { message = "Which?" }, 4, "helper"));
        var input = new CopilotInput(events);
        Assert.Equal((true, true), (input.Read().Readable, input.Read().Asking));

        File.Move(events, events + ".old");
        Fixture.Append(events, Copilot.User("go again after the restart", 1), Copilot.TurnStart(2),
            Copilot.Assistant("done with a longer answer than the question was", 3), Copilot.TurnEnd(4));
        Assert.True(new FileInfo(events).Length >= new FileInfo(events + ".old").Length);

        // The read that notices the new file says nothing about it, which still holds a send; the next reads it whole.
        var noticed = input.Read();
        Assert.Equal((false, true), (noticed.Readable, noticed.Asking));
        var after = input.Read();
        Assert.Equal((true, false, new FileInfo(events).Length), (after.Readable, after.Asking, after.ScannedTo));
    }
}

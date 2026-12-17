using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// Owner P0 (Dec 14): session.input.clear clears a parked ring at once, anything else only with the digest of the box it read.
public sealed partial class MailboxActivationTests
{
    const string Clear = "\u001b[1;5F\u0015";
    ClearInputResult Cleared(string? confirm = null, DeliveryGate? gate = null) =>
        new SessionInputClear(Composer(), gate ?? new DeliveryGate(), _ => { }).ClearAsync(new(S, confirm)).GetAwaiter().GetResult();

    [Theory, InlineData("ring"), InlineData("probe")]
    public void A_parked_doorbell_is_cleared_without_a_confirmation(string parked)
    {
        console.Rows = Box(parked == "ring" ? Ring : Doorbell.Probe(S)!);
        Assert.Equal(ClearInputOutcome.Cleared, Cleared().Outcome);
        Assert.Equal([Clear], console.Sent.Select(s => s.Text));
        Assert.Equal(Box(), console.Rows);
    }

    [Fact]
    public void Other_words_answer_a_digest_and_clear_only_with_it_for_the_same_box()
    {
        console.Rows = Box("a person's half-typed draft");
        var asked = Cleared();
        Assert.Equal((ClearInputOutcome.Confirm, 27), (asked.Outcome, asked.Chars));
        Assert.DoesNotContain("draft", asked.Confirm);
        console.Rows = Box("a person's half-typed draft, longer");
        Assert.Equal(ClearInputOutcome.Confirm, Cleared(asked.Confirm).Outcome);
        Assert.Empty(console.Sent);
        console.Rows = Box("a person's half-typed draft");
        Assert.Equal(ClearInputOutcome.Cleared, Cleared(asked.Confirm).Outcome);
        Assert.Equal([Clear], console.Sent.Select(s => s.Text));
    }

    [Theory, InlineData("other-session"), InlineData("busy"), InlineData("asking"), InlineData("claimed"), InlineData("empty"), InlineData("two-lines")]
    public void Nothing_is_typed_into_a_box_that_is_not_ours_to_clear_now(string why)
    {
        console.Rows = Box(why == "other-session" ? Doorbell.Format(new(1, 1, 1, 1, "1f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b"))! : Ring);
        if (why == "busy") { source.Status = SessionStatus.Working; }
        if (why == "asking") { source.DeliveryQuestion = new() { Id = "q", Kind = QuestionKind.Approval, Message = "Allow?", AskedAt = Started }; }
        if (why == "empty") { console.Rows = Box(); }
        if (why == "two-lines") { console.Rows = [.. Box().Take(3), "\u2503 a person's first line", "\u2503 and a second", .. Box("x").TakeLast(2)]; }
        var gate = new DeliveryGate();
        if (why == "claimed") { Assert.True(gate.TryClaim(S, Guid.NewGuid())); }
        var outcome = Cleared(gate: gate).Outcome;
        Assert.Equal(why switch { "other-session" => ClearInputOutcome.Confirm, "empty" => ClearInputOutcome.Empty, _ => ClearInputOutcome.Refused }, outcome);
        Assert.Empty(console.Sent);
    }
}

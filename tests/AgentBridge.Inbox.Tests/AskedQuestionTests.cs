using AgentBridge.Inbox.Contract;
using Xunit;

// §6: the one shape an adapter says an open question in, for a host that has to show it to a person.
public sealed class AskedQuestionTests
{
    static AskedField Choice(string name, params string[] options) => new(name, null, null, AskedType.Choice, [.. options.Select(o => new AskedOption(o))]);
    static AskedQuestion Approval(string? input = """{"command":"git status"}""", params AskedField[] fields) =>
        new("call_1", AskedKind.Approval, "Run a command", fields.Length == 0 ? [Choice(AskedQuestion.Decision, AskedQuestion.Allow, AskedQuestion.Deny)] : fields, input);

    [Fact]
    public void A_form_with_named_fields_and_an_approval_that_is_allow_or_deny_with_its_input_can_be_shown()
    {
        Assert.Null(new AskedQuestion("item_1", AskedKind.Form, "Pick", [Choice("size", "Small", "Large"), new("name", "Name", null, AskedType.Text, []),
            new("toppings", null, null, AskedType.Multi, [new("Cheese"), new("Basil", "Fresh")])]).Invalid());
        Assert.Null(Approval().Invalid());
    }

    [Theory]
    [InlineData("native", "asked:no-native-id")]
    [InlineData("none", "asked:no-fields")]
    [InlineData("unnamed", "asked:field-without-a-name")]
    [InlineData("repeat", "asked:field-names-repeat")]
    [InlineData("option", "asked:option-without-a-value")]
    [InlineData("multi", "asked:multi-without-options")]
    [InlineData("input", "asked:input-on-a-form")]
    public void A_form_that_cannot_be_shown_whole_says_why(string what, string why)
    {
        var form = new AskedQuestion(what == "native" ? " " : "item_1", AskedKind.Form, "Pick", what switch
        {
            "none" => [],
            "unnamed" => [Choice("", "a")],
            "repeat" => [Choice("size", "a"), Choice("size", "b")],
            "option" => [Choice("size", "a", "")],
            "multi" => [new("toppings", null, null, AskedType.Multi, [])],
            _ => [Choice("size", "a")],
        }, what == "input" ? "{}" : null);
        Assert.Equal(why, form.Invalid());
    }

    // An approval that could be shown without what it would let run, or answered with anything but Allow or Deny, is not one.
    [Fact]
    public void An_approval_must_carry_its_input_and_offer_exactly_allow_and_deny()
    {
        Assert.Equal("asked:approval-without-input", Approval(input: null).Invalid());
        Assert.Equal("asked:approval-without-input", Approval(input: "").Invalid());
        foreach (var fields in new AskedField[][]
        {
            [Choice(AskedQuestion.Decision, AskedQuestion.Allow)],
            [Choice(AskedQuestion.Decision, AskedQuestion.Deny, AskedQuestion.Allow)],
            [Choice(AskedQuestion.Decision, AskedQuestion.Allow, AskedQuestion.Deny, "Always")],
            [Choice("answer", AskedQuestion.Allow, AskedQuestion.Deny)],
            [Choice(AskedQuestion.Decision, AskedQuestion.Allow, AskedQuestion.Deny) with { AllowOther = true }],
            [Choice(AskedQuestion.Decision, AskedQuestion.Allow, AskedQuestion.Deny) with { Type = AskedType.Multi }],
            [Choice(AskedQuestion.Decision, AskedQuestion.Allow, AskedQuestion.Deny), Choice("scope", "once", "session")],
        })
        { Assert.Equal("asked:approval-is-allow-or-deny", Approval(fields: fields).Invalid()); }
    }
}

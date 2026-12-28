using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// #6806: the Windows app's Clear input box, the owner's way to free a parked lane from afar, in the PWA's words (#7484).
public sealed class ClearInputViewModelTests
{
    static Task<JsonElement> Answer(object result) => Task.FromResult(JsonSerializer.SerializeToElement(result, ProtocolJson.Options));
    static Task<bool> Never(string _) => throw new InvalidOperationException("no confirmation expected");

    [Theory]
    [InlineData("cleared", null, "Input box cleared on Test PC.", Tone.Ok)]
    [InlineData("empty", null, "The input box is already empty.", Tone.Ok)]
    [InlineData("refused", "a message is being delivered to this session; try again in a moment", "Not cleared: a message is being delivered to this session; try again in a moment.", Tone.Warn)]
    [InlineData("failed", "the host could not clear the input box", "Not confirmed: the host could not clear the input box; the input box may have been cleared.", Tone.Bad)]
    [InlineData("later", null, "Not confirmed: the machine returned no recognised outcome; the input box may have been cleared.", Tone.Bad)]
    public async Task Each_outcome_reads_as_the_phone_says_it(string outcome, string? reason, string words, Tone tone)
    {
        using var model = new ClearInputViewModel(_ => Answer(new { outcome, reason }), () => true, () => "Test PC");
        Assert.Equal(words, await model.PressAsync(Never));
        Assert.Equal((tone, words), (model.StatusTone, model.Announcement));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Words_that_may_be_a_person_are_cleared_only_after_the_owner_confirms_their_count(bool yes)
    {
        var asked = new List<string?>();
        var shown = new List<string>();
        using var model = new ClearInputViewModel(confirm =>
        {
            asked.Add(confirm);
            return confirm is null ? Answer(new { outcome = "confirm", confirm = "digest-1", chars = 12 }) : Answer(new { outcome = "cleared" });
        }, () => true, () => "Test PC");
        // The pressing session's own words, so a view rebound to another session can't describe the wrong machine.
        var text = await model.PressAsync(words => { shown.Add(words); return Task.FromResult(yes); });
        Assert.Equal([ClearInputViewModel.ConfirmWords(12, "Test PC")], shown);
        Assert.Equal(yes ? [null, "digest-1"] : [null], asked);
        Assert.Equal(yes ? "Input box cleared on Test PC." : "Not cleared.", text);
        Assert.Equal("This session's input box on Test PC holds 12 characters that may be someone's typing. Clearing deletes them; they can't be recovered.",
            ClearInputViewModel.ConfirmWords(12, "Test PC"));
        Assert.Contains("holds 1 character that", ClearInputViewModel.ConfirmWords(1, "Test PC"));
    }

    // A confirmation that can't open (another dialog already is) is Cancel: nothing is cleared, and the status says so.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_confirmation_that_cannot_open_clears_nothing(bool com)
    {
        var asked = new List<string?>();
        using var model = new ClearInputViewModel(confirm =>
        {
            asked.Add(confirm);
            return Answer(new { outcome = "confirm", confirm = "digest-1", chars = 12 });
        }, () => true, () => "Test PC");
        Exception busy = com ? new System.Runtime.InteropServices.COMException("only one dialog can be open") : new InvalidOperationException("only one dialog can be open");
        Assert.Equal("Not cleared.", await model.PressAsync(_ => Task.FromException<bool>(busy)));
        Assert.Equal([null], asked);
        Assert.Equal(Tone.Ok, model.StatusTone);
        Assert.True(model.CanPress);
    }

    [Fact]
    public async Task A_lost_answer_may_have_cleared_the_box_and_a_host_refusal_did_not()
    {
        using var lost = new ClearInputViewModel(_ => Task.FromException<JsonElement>(new IOException("connection lost")), () => true, () => "Test PC");
        Assert.Equal("Not confirmed: connection lost; the input box may have been cleared.", await lost.PressAsync(Never));
        Assert.Equal(Tone.Warn, lost.StatusTone);
        Assert.True(lost.CanPress);
        using var refused = new ClearInputViewModel(_ => Task.FromException<JsonElement>(new HostErrorException("requires a current person pin")), () => true, () => "Test PC");
        Assert.Equal("Not cleared: requires a current person pin.", await refused.PressAsync(Never));
        Assert.Equal(Tone.Bad, refused.StatusTone);
    }

    [Fact]
    public async Task A_stale_session_never_sends_and_two_pending_presses_send_once()
    {
        var calls = 0;
        var current = false;
        var pending = new TaskCompletionSource<JsonElement>();
        using var model = new ClearInputViewModel(_ => { calls++; return pending.Task; }, () => current, () => "Test PC");
        Assert.StartsWith("Not cleared", await model.PressAsync(Never));
        Assert.Equal(0, calls);
        current = true;
        var first = model.PressAsync(Never);
        await model.PressAsync(Never);
        Assert.Equal((1, false), (calls, model.CanPress));
        pending.SetResult(JsonSerializer.SerializeToElement(new { outcome = "empty" }));
        await first;
        model.Dispose();
        await model.PressAsync(Never);
        Assert.Equal(1, calls);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_copilot_session_on_a_host_that_clears_offers_the_button_and_sends_the_session_id()
    {
        await using var host = new FakeHost();
        host.Capabilities.Add(SessionInput.Capability);
        host.Sessions.Add(Make.Session("s1"));
        host.Sessions.Add(Make.Session("claude") with { Agent = AgentKind.Claude });
        host.OnAsync(SessionInput.Clear, _ => Task.FromResult<object?>(new ClearInputResult(ClearInputOutcome.Cleared)));
        host.Start();
        var ui = new LockedDispatcher();
        await using var connection = host.Connect(ui, start: false);
        var cards = new CardContext { Host = connection, Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities };
        var main = new MainViewModel(connection, cards, new UsageViewModel());
        connection.Start();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the local snapshot");
        try
        {
            Assert.Null(main.Sessions.Single(c => c.Id == "claude").ClearInput);
            var clear = Assert.IsType<ClearInputViewModel>(main.Sessions.Single(c => c.Id == "s1").ClearInput);
            Assert.Equal("Input box cleared on this machine.", await clear.PressAsync(Never));
            Assert.Equal("s1", Assert.Single(host.Sent(SessionInput.Clear)).GetProperty("id").GetString());
        }
        finally { foreach (var c in main.AllCards) { c.Detach(); } }
    }
}

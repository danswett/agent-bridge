using System.Text.Json;
using AgentBridge.App.Core;
using Xunit;

public sealed class SessionHeadlessViewModelTests
{
    [Theory]
    [InlineData("converted", null, Tone.Ok, "Converted to headless on Test PC.")]
    [InlineData("refused", "in-turn", Tone.Warn, "Not converted: it is in a turn; try again once it is between turns.")]
    [InlineData("refused", "other-holder", Tone.Warn, "Not converted: another Copilot on that machine has it open too; close that one first.")]
    [InlineData("refused", "its console exited but it was not adopted (x); resume it at the machine", Tone.Warn,
        "Not converted: its console exited but it was not adopted (x); resume it at the machine.")]
    [InlineData("future", null, Tone.Warn, "Not converted: the machine refused.")]
    public async Task Outcomes_are_said_in_words_and_only_converted_claims_success(string outcome, string? reason, Tone tone, string said)
    {
        using var model = new SessionHeadlessViewModel(() => Task.FromResult(JsonSerializer.SerializeToElement(new { outcome, reason })), () => true, () => "Test PC");
        Assert.Equal(said, await model.PressAsync());
        Assert.Equal((tone, said), (model.StatusTone, model.Announcement));
    }

    // Like the PWA's: once converted, the card never offers a second conversion.
    [Fact]
    public async Task A_converted_session_cannot_be_pressed_again()
    {
        var calls = 0;
        using var model = new SessionHeadlessViewModel(() => { calls++; return Task.FromResult(JsonSerializer.SerializeToElement(new { outcome = "converted" })); }, () => true, () => "Test PC");
        await model.PressAsync();
        Assert.False(model.CanPress);
        Assert.Equal("Converted to headless on Test PC.", await model.PressAsync());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_lost_answer_says_to_look_and_a_stale_or_disposed_card_sends_nothing()
    {
        var calls = 0;
        var current = true;
        using var model = new SessionHeadlessViewModel(() => { calls++; return Task.FromException<JsonElement>(new TimeoutException("timed out")); }, () => current, () => "Test PC");
        Assert.Equal("Not confirmed: timed out; look at the session on Test PC.", await model.PressAsync());
        Assert.True(model.CanPress);
        current = false;
        Assert.StartsWith("Not converted: the session is no longer current", await model.PressAsync());
        current = true;
        model.Dispose();
        await model.PressAsync();
        Assert.Equal(1, calls);
    }

    // Converting ends the console, which removes the card before the machine replies: what the reply says goes to the
    // app's session notice, named; while the card stays, the card says it and the notice is not used.
    [Theory]
    [InlineData(true, null, Tone.Ok, "Fix the build: Converted to headless on Test PC.")]
    [InlineData(true, "lost", Tone.Warn, "Fix the build: Not confirmed: timed out; look at the session on Test PC.")]
    [InlineData(false, null, Tone.None, null)]
    public async Task What_the_reply_says_after_the_card_went_goes_to_the_session_notice(bool removed, string? failure, Tone tone, string? notice)
    {
        var reply = new TaskCompletionSource<JsonElement>();
        (string Text, Tone Tone)? said = null;
        using var model = new SessionHeadlessViewModel(() => reply.Task, () => true, () => "Test PC", () => "Fix the build", (t, k) => said = (t, k));
        var press = model.PressAsync();
        if (removed) { model.Removed(); } else { model.Dispose(); }
        if (failure is null) { reply.SetResult(JsonSerializer.SerializeToElement(new { outcome = "converted" })); }
        else { reply.SetException(new TimeoutException("timed out")); }
        await press;
        Assert.Equal(notice is null ? null : (notice, tone), said);
    }

    // The reply can beat the removal (the console exits as the host answers): a result asking for recovery after the console exited follows
    // the card into the notice once; a success, a refusal that left the console, a card never removed or one that only lost the capability
    // leaves the notice alone.
    [Theory]
    [InlineData("refused", "its console exited but it was not adopted (x); resume it at the machine", "removed",
        "Fix the build: Not converted: its console exited but it was not adopted (x); resume it at the machine.")]
    [InlineData("refused", "its console exited but it was not adopted (x); resume it at the machine", "stays", null)]
    [InlineData("refused", "in-turn", "capability-lost", null)]
    [InlineData("refused", "in-turn", "removed", null)]
    [InlineData("converted", null, "removed", null)]
    public async Task A_reply_that_comes_before_the_card_goes_is_moved_to_the_notice_when_it_asks_for_something(string outcome, string? reason, string card, string? notice)
    {
        var said = new List<(string, Tone)>();
        var model = new SessionHeadlessViewModel(() => Task.FromResult(JsonSerializer.SerializeToElement(new { outcome, reason })), () => true, () => "Test PC",
            () => "Fix the build", (t, k) => said.Add((t, k)));
        await model.PressAsync();
        Assert.Empty(said);
        if (card == "removed") { model.Removed(); model.Removed(); }
        if (card == "capability-lost") { model.Dispose(); model.Removed(); }
        Assert.Equal(notice is null ? [] : [(notice, Tone.Warn)], said);
    }

    // A later press refused at once does not replace the recovery the card is holding for the notice.
    [Fact]
    public async Task A_refused_retry_keeps_the_recovery_that_follows_the_card()
    {
        var said = new List<(string, Tone)>();
        var current = true;
        var model = new SessionHeadlessViewModel(() => Task.FromException<JsonElement>(new TimeoutException("timed out")), () => current, () => "Test PC",
            () => "Fix the build", (t, k) => said.Add((t, k)));
        await model.PressAsync();
        current = false;
        await model.PressAsync();
        model.Removed();
        Assert.Equal([("Fix the build: Not confirmed: timed out; look at the session on Test PC.", Tone.Warn)], said);
    }

    // As it happens: the host ends the console, so the session is removed before the reply, which then shows over every page.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_conversion_whose_card_was_removed_first_says_its_result_in_the_app_notice()
    {
        await using var host = new FakeHost();
        host.Capabilities.Add(SessionHeadlessViewModel.Capability);
        host.Sessions.Add(Make.Session("s1", title: "Fix the build"));
        MainViewModel? main = null;
        host.OnAsync(SessionHeadlessViewModel.Op, async _ =>
        {
            await host.SendAsync(AgentBridge.Protocol.Events.SessionRemove, new AgentBridge.Protocol.SessionRemoved("s1"));
            await Wait.UntilAsync(() => main!.Sessions.All(c => c.Id != "s1"), "the card removed before the reply");
            return new { outcome = "refused", reason = "its console exited but it was not adopted (x); resume it at the machine" };
        });
        host.Start();
        var ui = new LockedDispatcher();
        await using var connection = host.Connect(ui, start: false);
        main = new MainViewModel(connection, new CardContext { Host = connection, Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities }, new UsageViewModel());
        connection.Start();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the local snapshot");
        var headless = Assert.IsType<SessionHeadlessViewModel>(main.Sessions.Single(c => c.Id == "s1").Headless);

        await headless.PressAsync();

        Assert.DoesNotContain(main.Sessions, c => c.Id == "s1");
        Assert.True(main.HasNotice);
        Assert.Equal((Tone.Warn, "Fix the build: Not converted: its console exited but it was not adopted (x); resume it at the machine."), (main.NoticeTone, main.Notice));
        main.DismissNotice();
        Assert.False(main.HasNotice);
    }
}

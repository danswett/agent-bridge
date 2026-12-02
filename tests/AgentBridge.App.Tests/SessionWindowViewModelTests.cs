using System.Text.Json;
using AgentBridge.App.Core;
using Xunit;

public sealed class SessionWindowViewModelTests
{
    [Theory]
    [InlineData("shown", null, Tone.Ok)]
    [InlineData("shown", "Windows kept foreground focus", Tone.Warn)]
    [InlineData("refused", "the process changed", Tone.Bad)]
    [InlineData("unknown", null, Tone.Bad)]
    public async Task Window_outcomes_show_partial_focus_and_refusal_without_claiming_success(string outcome, string? reason, Tone tone)
    {
        using var model = new SessionWindowViewModel(() => Task.FromResult(JsonSerializer.SerializeToElement(new { outcome, reason })),
            () => true, () => "Session", () => "Test PC");
        var text = await model.PressAsync();
        Assert.Equal(tone, model.StatusTone);
        Assert.Equal(reason is not null && outcome == "shown" ? reason : outcome == "shown" ? "Window shown on Test PC."
            : $"Window not shown: {reason ?? "the machine returned no recognised outcome"}.", text);
    }

    [Fact]
    public async Task A_connection_failure_is_visible_and_leaves_show_window_available_for_a_new_press()
    {
        using var model = new SessionWindowViewModel(() => Task.FromException<JsonElement>(new IOException("connection lost")),
            () => true, () => "Session", () => "Test PC");
        Assert.Contains("connection lost", await model.PressAsync());
        Assert.Equal(Tone.Bad, model.StatusTone);
        Assert.True(model.CanPress);
    }

    [Fact]
    public async Task A_stale_or_detached_session_never_sends_and_two_pending_presses_send_only_once()
    {
        var calls = 0;
        var current = false;
        var pending = new TaskCompletionSource<JsonElement>();
        using var model = new SessionWindowViewModel(() => { calls++; return pending.Task; }, () => current, () => "Session", () => "Test PC");
        Assert.Contains("not shown", await model.PressAsync());
        Assert.Equal(0, calls);
        current = true;
        var first = model.PressAsync();
        await model.PressAsync();
        Assert.Equal(1, calls);
        Assert.False(model.CanPress);
        pending.SetResult(JsonSerializer.SerializeToElement(new { outcome = "shown" }));
        await first;
        model.Dispose();
        await model.PressAsync();
        Assert.Equal(1, calls);
    }
}

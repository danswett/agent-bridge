using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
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
        var announced = new List<(string Text, bool Urgent)>();
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.Announcement) && model.Announcement.Length > 0) { announced.Add((model.Announcement, model.AnnouncementUrgent)); }
        };
        var text = await model.PressAsync();
        Assert.Equal(tone, model.StatusTone);
        Assert.Equal(reason is not null && outcome == "shown" ? reason : outcome == "shown" ? "Window shown on Test PC."
            : $"Window not shown: {reason ?? "the machine returned no recognised outcome"}.", text);
        Assert.Equal((text, tone == Tone.Bad), announced[^1]);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("disposed")]
    [InlineData("invalid")]
    [InlineData("json")]
    public async Task A_connection_failure_is_visible_and_announced_and_leaves_show_window_available_for_a_new_press(string failure)
    {
        Exception error = failure switch
        {
            "io" => new IOException("connection lost"),
            "disposed" => new ObjectDisposedException("channel"),
            "invalid" => new InvalidOperationException("channel closed"),
            "json" => new JsonException("invalid response"),
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };
        using var model = new SessionWindowViewModel(() => Task.FromException<JsonElement>(error),
            () => true, () => "Session", () => "Test PC");
        Assert.Contains(error.Message, await model.PressAsync());
        Assert.Equal(Tone.Bad, model.StatusTone);
        Assert.Equal(model.StatusText, model.Announcement);
        Assert.True(model.AnnouncementUrgent);
        Assert.True(model.CanPress);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_connected_local_snapshot_gap_disables_show_window_and_notifies_until_the_replacement_is_complete()
    {
        await using var host = new FakeHost();
        host.Capabilities.Add(SessionWindowViewModel.Capability);
        host.Sessions.Add(Make.Session("s1", question: Make.Choice()));
        host.Sessions.Add(Make.Session("reply"));
        host.Start();
        var ui = new LockedDispatcher();
        await using var connection = host.Connect(ui, start: false);
        var cards = new CardContext { Host = connection, Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities };
        var main = new MainViewModel(connection, cards, new UsageViewModel());
        connection.Start();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the local snapshot");
        var card = main.Sessions.Single(c => c.Id == "s1");
        var reply = main.Sessions.Single(c => c.Id == "reply").Reply!;
        reply.Text = "A draft to keep";
        var window = Assert.IsType<SessionWindowViewModel>(card.Window);
        Assert.True(window.CanPress);
        var eligibility = new List<bool>();
        window.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(window.CanPress)) { eligibility.Add(window.CanPress); } };
        var usage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(UsageProtocol.Get, async _ => { await usage.Task; return UsageReport.Empty; });
        host.HoldSynced = synced;
        try
        {
            foreach (var ch in host.Channels.OfType<LocalChannel>().Where(c => c.IsOpen).Distinct()) { ch.SkipEventSeq(3); }
            await host.SendAsync(UsageProtocol.Update, UsageReport.Empty);
            await Wait.UntilAsync(() => host.Sent(UsageProtocol.Get).Count > 0, "recovery before the new snapshot");
            Assert.Equal(LinkState.Connected, connection.State);
            Assert.True(connection.Sessions.Complete);
            Assert.False(window.CanPress);
            Assert.Contains(false, eligibility);
            Assert.True(card.Question!.CanAnswer);
            Assert.True(reply.CanSend);
            Assert.True(card.End!.CanPress);
            Assert.Contains("not shown", await window.PressAsync());
            Assert.Empty(host.Sent(SessionWindowViewModel.Op));
            usage.SetResult();
            await Wait.UntilAsync(() => connection.Sessions.Snapshots == 2, "the replacement snapshot begun");
            Assert.False(window.CanPress);
            eligibility.Clear();
            synced.SetResult();
            await Wait.UntilAsync(() => connection.Sessions.Complete, "the replacement snapshot complete");
            Assert.True(window.CanPress);
            Assert.Contains(true, eligibility);
        }
        finally { usage.TrySetResult(); synced.TrySetResult(); foreach (var c in main.AllCards) { c.Detach(); } }
    }

    [Fact]
    public async Task A_stale_or_detached_session_never_sends_and_two_pending_presses_send_only_once()
    {
        var calls = 0;
        var current = false;
        var pending = new TaskCompletionSource<JsonElement>();
        using var model = new SessionWindowViewModel(() => { calls++; return pending.Task; }, () => current, () => "Session", () => "Test PC");
        var announcements = 0;
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(model.Announcement) && model.Announcement.Length > 0) { announcements++; } };
        Assert.Contains("not shown", await model.PressAsync());
        Assert.Contains("not shown", await model.PressAsync());
        Assert.Equal(2, announcements);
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

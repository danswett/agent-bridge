using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using Xunit;

public sealed class FeedbackFailureTests
{
    sealed class FakeSender : IFeedbackSender
    {
        public Queue<Func<CancellationToken, Task<FeedbackSendResult>>> Script = new();
        public List<FeedbackBundle> Sent = new();
        public int Calls => Sent.Count;
        public Task<FeedbackSendResult> SendAsync(FeedbackBundle bundle, CancellationToken cancel) { Sent.Add(bundle); return Script.Dequeue()(cancel); }
        public FakeSender Then(FeedbackSendResult r) { Script.Enqueue(_ => Task.FromResult(r)); return this; }
    }

    static readonly DateTimeOffset T0 = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
    static FeedbackBundle Bundle() => new(new byte[] { 1, 2, 3 }, new byte[16], T0, Array.Empty<FeedbackItem>());
    static FeedbackSendResult.Failed Fail(FeedbackRetry retry, TimeSpan? after = null, FeedbackFailureReason reason = FeedbackFailureReason.Offline) => new(reason, retry, after);

    // A test's clock is both the wall clock and, from T0, the monotonic one, unless it gives the monotonic one apart.
    static FeedbackSendViewModel Ready(FakeSender sender, Func<DateTimeOffset>? now = null, Action<string, bool>? announce = null, Func<TimeSpan>? elapsed = null)
    {
        var vm = new FeedbackSendViewModel(sender, null, now, announce, elapsed ?? (now is null ? null : () => now() - T0));
        vm.Ready(Bundle());
        return vm;
    }

    [Fact]
    public async Task Nothing_sends_while_gathering()
    {
        var sender = new FakeSender();
        var vm = new FeedbackSendViewModel(sender);
        Assert.Equal(FeedbackSendState.Gathering, vm.State);
        Assert.False(vm.CanSend);
        await vm.SendAsync();
        Assert.Equal(0, sender.Calls);
        vm.Ready(Bundle());
        Assert.True(vm.CanSend);
    }

    [Fact]
    public async Task A_sent_report_says_thanks_with_the_time_and_cannot_be_sent_twice()
    {
        var sender = new FakeSender().Then(new FeedbackSendResult.Sent(T0));
        var spoken = new List<(string, bool)>();
        var vm = Ready(sender, announce: (s, u) => spoken.Add((s, u)));
        await vm.SendAsync();
        Assert.Equal(FeedbackSendState.Sent, vm.State);
        Assert.StartsWith("Thanks. Sent at ", vm.Message);
        Assert.Equal(vm.Message, vm.Speech);
        Assert.Equal(new[] { ("Sending…", false), (vm.Message, false) }, spoken);
        await vm.SendAsync();
        Assert.Equal(1, sender.Calls);
    }

    [Fact]
    public async Task A_failed_send_says_the_words_assertively_and_Try_again_resends_the_same_bundle()
    {
        var sender = new FakeSender().Then(Fail(FeedbackRetry.WhenOnline)).Then(new FeedbackSendResult.Sent(T0));
        var spoken = new List<(string, bool)>();
        var vm = Ready(sender, announce: (s, u) => spoken.Add((s, u)));
        await vm.SendAsync();
        Assert.Equal(FeedbackSendState.Failed, vm.State);
        Assert.True(vm.CanRetry);
        Assert.Equal(Tone.Bad, vm.Tone);
        Assert.Equal("Couldn't send. Try again when you're online.", vm.Message);
        Assert.Contains(("Couldn't send. Try again when you're online.", true), spoken);
        await vm.RetryAsync();
        Assert.Equal(FeedbackSendState.Sent, vm.State);
        Assert.Equal(2, sender.Calls);
        Assert.Same(sender.Sent[0], sender.Sent[1]);
    }

    [Fact]
    public async Task Ordinary_failure_reasons_show_the_same_words()
    {
        foreach (var reason in Enum.GetValues<FeedbackFailureReason>().Where(r => r is not (FeedbackFailureReason.Cancelled or FeedbackFailureReason.Unconfirmed)))
        {
            var vm = Ready(new FakeSender().Then(Fail(FeedbackRetry.Now, reason: reason)));
            await vm.SendAsync();
            Assert.Equal(FeedbackSendState.Failed, vm.State);
            Assert.Equal(reason, vm.FailureReason);
            Assert.Equal("Couldn't send. Try again when you're online.", vm.Message);
        }
    }

    [Fact]
    public async Task An_unconfirmed_upload_says_it_is_retained_and_cannot_be_retried()
    {
        var sender = new FakeSender().Then(Fail(FeedbackRetry.Never, reason: FeedbackFailureReason.Unconfirmed));
        var spoken = new List<(string, bool)>();
        var vm = Ready(sender, announce: (s, u) => spoken.Add((s, u)));
        await vm.SendAsync();
        Assert.Equal(FeedbackSendState.Failed, vm.State);
        Assert.Equal(FeedbackFailureReason.Unconfirmed, vm.FailureReason);
        Assert.Equal("The upload could not be confirmed. The report is retained and will not be sent again automatically.", vm.Message);
        Assert.Contains((vm.Message, true), spoken);
        Assert.False(vm.CanRetry);
        Assert.False(vm.CanSend);
        await vm.RetryAsync();
        await vm.SendAsync();
        Assert.Equal(1, sender.Calls);
    }

    [Theory]
    [InlineData(FeedbackRetry.Now, true)]
    [InlineData(FeedbackRetry.WhenOnline, true)]
    [InlineData(FeedbackRetry.Never, false)]
    public async Task Try_again_follows_what_the_sender_says(FeedbackRetry retry, bool allowed)
    {
        var sender = new FakeSender().Then(Fail(retry, reason: FeedbackFailureReason.Disabled));
        var vm = Ready(sender);
        await vm.SendAsync();
        Assert.Equal(allowed, vm.CanRetry);
        sender.Then(new FeedbackSendResult.Sent(T0));
        await vm.RetryAsync();
        Assert.Equal(allowed ? 2 : 1, sender.Calls);
    }

    [Fact]
    public async Task After_a_delay_Try_again_shows_when_and_waits_without_retrying_by_itself()
    {
        var clock = T0;
        var sender = new FakeSender().Then(Fail(FeedbackRetry.AfterDelay, TimeSpan.FromSeconds(30), FeedbackFailureReason.RateLimited));
        var vm = Ready(sender, () => clock);
        await vm.SendAsync();
        Assert.Equal(T0.AddSeconds(30), vm.RetryAt);
        Assert.StartsWith("You can try again at ", vm.RetryHint);
        Assert.False(vm.CanRetry);
        await vm.RetryAsync();
        Assert.Equal(1, sender.Calls);
        clock = T0.AddSeconds(31);
        vm.RefreshRetry();
        Assert.True(vm.CanRetry);
        Assert.Equal("", vm.RetryHint);
        Assert.Equal(1, sender.Calls);
    }

    // #7700 (Battery B5): the screen's only timed change is Try again opening at RetryAt, so it wakes once then, not every second.
    [Fact]
    public async Task The_next_timed_change_is_due_at_RetryAt_and_none_otherwise()
    {
        var clock = T0;
        var sender = new FakeSender().Then(Fail(FeedbackRetry.AfterDelay, TimeSpan.FromSeconds(30), FeedbackFailureReason.RateLimited)).Then(Fail(FeedbackRetry.WhenOnline));
        var vm = Ready(sender, () => clock);
        Assert.Null(vm.RetryDueIn);
        await vm.SendAsync();
        Assert.Equal(TimeSpan.FromSeconds(30), vm.RetryDueIn);
        clock = T0.AddSeconds(20);
        Assert.Equal(TimeSpan.FromSeconds(10), vm.RetryDueIn);
        clock = T0.AddSeconds(30);
        Assert.Null(vm.RetryDueIn);
        Assert.True(vm.CanRetry);
        await vm.RetryAsync();
        Assert.Null(vm.RetryDueIn);
    }

    // The wait is timed on a monotonic clock: the wall clock moved either way, at any moment, neither opens Try again early nor
    // shuts it again, and the one wake stays due when the wait ends.
    [Fact]
    public async Task A_wall_clock_moved_either_way_does_not_move_the_wait()
    {
        var wall = T0;
        var mono = TimeSpan.Zero;
        var vm = Ready(new FakeSender().Then(Fail(FeedbackRetry.AfterDelay, TimeSpan.FromMinutes(10), FeedbackFailureReason.RateLimited)), () => wall, elapsed: () => mono);
        await vm.SendAsync();
        wall = T0.AddMinutes(11);
        Assert.False(vm.CanRetry);
        Assert.Equal(TimeSpan.FromMinutes(10), vm.RetryDueIn);
        mono = TimeSpan.FromMinutes(10);
        wall = T0.AddHours(-1);
        Assert.True(vm.CanRetry);
        Assert.Null(vm.RetryDueIn);
        Assert.Equal("", vm.RetryHint);
    }

    // The draw and the next wake read the clock apart: a change that falls between them is drawn now,
    // or woken for, never neither (Try again left disabled with nothing due).
    [Fact]
    public async Task A_retry_opening_between_the_wake_and_the_draw_is_never_missed()
    {
        var clock = T0;
        var vm = Ready(new FakeSender().Then(Fail(FeedbackRetry.AfterDelay, TimeSpan.FromSeconds(1), FeedbackFailureReason.RateLimited)), () => clock);
        await vm.SendAsync();
        clock = T0.AddMilliseconds(999);
        bool? drawn = null;
        TimeSpan? armed = null;
        var reads = 0;
        var wake = new DueWake(() => { var d = vm.RetryDueIn; if (++reads == 1) { clock = T0.AddSeconds(1); } return d; }, a => armed = a,
            () => { drawn = vm.CanRetry; if (++reads == 1) { clock = T0.AddSeconds(1); } });
        wake.Changed();
        Assert.True(drawn == true || armed is not null, $"drawn {drawn}, armed {armed}");
    }

    // #7700: a window minimised or hidden in the tray arms no wake, whatever changes meanwhile; shown
    // again, it draws the state at once and arms only the wait that is left.
    [Fact]
    public async Task A_hidden_window_arms_no_wake_and_shown_again_draws_now_and_arms_what_is_left()
    {
        var mono = TimeSpan.Zero;
        var vm = Ready(new FakeSender().Then(Fail(FeedbackRetry.AfterDelay, TimeSpan.FromSeconds(10), FeedbackFailureReason.RateLimited)), () => T0, elapsed: () => mono);
        await vm.SendAsync();
        TimeSpan? armed = null;
        bool? drawn = null;
        var wake = new DueWake(() => vm.RetryDueIn, a => armed = a, () => drawn = vm.CanRetry);
        wake.Changed();
        Assert.Equal(TimeSpan.FromSeconds(10), armed);
        wake.Shown = false;
        Assert.Null(armed);
        mono = TimeSpan.FromSeconds(4);
        wake.Changed();
        Assert.Null(armed);
        wake.Shown = true;
        Assert.Equal(TimeSpan.FromSeconds(6), armed);
        wake.Shown = false;
        mono = TimeSpan.FromSeconds(11);
        drawn = null;
        wake.Shown = true;
        Assert.Null(armed);
        Assert.True(drawn);
    }

    [Fact]
    public async Task Typed_words_and_the_preview_survive_a_failure()
    {
        var vm = Ready(new FakeSender().Then(Fail(FeedbackRetry.WhenOnline)));
        vm.Draft.TypedText = "it broke";
        vm.Draft.ReviewedPreview = "preview";
        await vm.SendAsync();
        Assert.Equal("it broke", vm.Draft.TypedText);
        Assert.Equal("preview", vm.Draft.ReviewedPreview);
    }

    [Fact]
    public async Task Close_after_a_failure_clears_everything_and_nothing_can_be_sent()
    {
        var sender = new FakeSender().Then(Fail(FeedbackRetry.WhenOnline));
        var vm = Ready(sender);
        vm.Draft.TypedText = "it broke";
        vm.Draft.ReviewedPreview = "preview";
        await vm.SendAsync();
        vm.Close();
        Assert.Equal("", vm.Draft.TypedText);
        Assert.Equal("", vm.Draft.ReviewedPreview);
        Assert.Equal("", vm.Message);
        Assert.Equal(FeedbackSendState.Ready, vm.State);
        Assert.Null(vm.FailureReason);
        Assert.False(vm.CanRetry);
        Assert.False(vm.Failed);
        sender.Then(new FeedbackSendResult.Sent(T0));
        await vm.RetryAsync();
        await vm.SendAsync();
        Assert.Equal(1, sender.Calls);
        vm.Cancel();
        vm.Close();
    }

    [Fact]
    public async Task A_result_that_arrives_after_Close_is_dropped()
    {
        var sender = new FakeSender();
        var gate = new TaskCompletionSource<FeedbackSendResult>();
        sender.Script.Enqueue(_ => gate.Task);
        var spoken = new List<string>();
        var vm = Ready(sender, announce: (s, _) => spoken.Add(s));
        var run = vm.SendAsync();
        vm.Close();
        spoken.Clear();
        gate.SetResult(Fail(FeedbackRetry.WhenOnline));
        await run;
        Assert.Equal(FeedbackSendState.Ready, vm.State);
        Assert.Equal("", vm.Message);
        Assert.False(vm.CanRetry);
        Assert.Empty(spoken);
    }

    [Fact]
    public async Task Too_large_offers_no_retry_and_sending_again_needs_a_regathered_bundle()
    {
        var sender = new FakeSender().Then(new FeedbackSendResult.TooLarge(3_000_000, 2_000_000)).Then(new FeedbackSendResult.Sent(T0));
        var vm = Ready(sender);
        await vm.SendAsync();
        Assert.Equal(FeedbackSendState.TooLarge, vm.State);
        Assert.False(vm.CanRetry);
        Assert.False(vm.CanSend);
        await vm.SendAsync();
        Assert.Equal(1, sender.Calls);
        vm.BeginGathering();
        Assert.Equal(FeedbackSendState.Gathering, vm.State);
        Assert.False(vm.CanSend);
        var edited = Bundle();
        vm.Ready(edited);
        Assert.True(vm.CanSend);
        await vm.SendAsync();
        Assert.Same(edited, sender.Sent[1]);
        Assert.Equal(FeedbackSendState.Sent, vm.State);
    }

    [Fact]
    public async Task Refused_offers_no_retry_and_no_send_and_never_shows_the_reason()
    {
        var sender = new FakeSender().Then(new FeedbackSendResult.Refused(FeedbackSendRefusal.NotSignedIn));
        var vm = Ready(sender);
        await vm.SendAsync();
        Assert.Equal(FeedbackSendState.Refused, vm.State);
        Assert.False(vm.CanRetry);
        Assert.False(vm.CanSend);
        Assert.DoesNotContain("NotSignedIn", vm.Message);
        await vm.SendAsync();
        await vm.RetryAsync();
        Assert.Equal(1, sender.Calls);
    }

    [Fact]
    public async Task A_throwing_sender_never_puts_its_message_on_screen()
    {
        var sender = new FakeSender();
        sender.Script.Enqueue(_ => throw new InvalidOperationException("ghp_secret Bearer abc user@example.com"));
        var vm = Ready(sender);
        await vm.SendAsync();
        Assert.Equal(FeedbackSendState.Failed, vm.State);
        Assert.Equal(FeedbackSendViewModel.FailedText, vm.Message);
        Assert.DoesNotContain("ghp_", vm.Message);
        Assert.DoesNotContain("example.com", vm.Speech);
    }

    [Fact]
    public async Task Cancelling_a_send_returns_to_ready_without_an_error()
    {
        var sender = new FakeSender();
        var gate = new TaskCompletionSource<FeedbackSendResult>();
        sender.Script.Enqueue(c => { c.Register(() => gate.TrySetCanceled(c)); return gate.Task; });
        var vm = Ready(sender);
        var run = vm.SendAsync();
        Assert.True(vm.IsSending);
        vm.Cancel();
        await run;
        Assert.Equal(FeedbackSendState.Ready, vm.State);
        Assert.Equal("", vm.Message);
        Assert.True(vm.CanSend);
    }

    [Fact]
    public async Task A_cancelled_send_that_returns_a_result_instead_of_throwing_is_not_an_error()
    {
        var sender = new FakeSender();
        var gate = new TaskCompletionSource<FeedbackSendResult>();
        sender.Script.Enqueue(c => { c.Register(() => gate.TrySetResult(Fail(FeedbackRetry.Never, reason: FeedbackFailureReason.Cancelled))); return gate.Task; });
        var vm = Ready(sender);
        var run = vm.SendAsync();
        vm.Cancel();
        await run;
        Assert.Equal(FeedbackSendState.Ready, vm.State);
        Assert.Equal("", vm.Message);
        Assert.False(vm.Failed);
    }

    [Fact]
    public async Task A_second_press_while_sending_does_not_start_a_second_send()
    {
        var sender = new FakeSender();
        var gate = new TaskCompletionSource<FeedbackSendResult>();
        sender.Script.Enqueue(_ => gate.Task);
        var vm = Ready(sender);
        var first = vm.SendAsync();
        await vm.SendAsync();
        gate.SetResult(new FeedbackSendResult.Sent(T0));
        await first;
        Assert.Equal(1, sender.Calls);
    }

    [Fact]
    public async Task Sending_and_failing_write_nothing_to_disk()
    {
        static string[] Files(string dir) => Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories).Order().ToArray();
        var dir = Path.Combine(Path.GetTempPath(), "fb738-s4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var saved = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = dir;
            var vm = Ready(new FakeSender().Then(Fail(FeedbackRetry.WhenOnline)));
            vm.Draft.TypedText = "words";
            await vm.SendAsync();
            vm.Close();
            Assert.Empty(Files(dir));
        }
        finally { Environment.CurrentDirectory = saved; Directory.Delete(dir, true); }
    }

    [Fact]
    public void Report_this_shows_beside_an_error_line_and_hands_over_only_the_action_and_key()
    {
        var line = new ReceiptLine("failed", "Couldn't send it: the machine said no.", null, Tone.Bad, ReceiptMark.None, null);
        var offer = ReportThisOffer.For("reply", line);
        Assert.True(offer.Visible);
        Assert.StartsWith("Report this: ", offer.Speech);
        ReportThisContext? got = null;
        Assert.True(offer.Press(c => got = c));
        Assert.Equal(new ReportThisContext("reply", "failed"), got);
    }

    [Theory]
    [InlineData(Tone.Ok)]
    [InlineData(Tone.Warn)]
    [InlineData(Tone.Progress)]
    [InlineData(Tone.None)]
    public void Report_this_is_not_offered_beside_a_line_that_is_not_an_error(Tone tone)
    {
        var offer = ReportThisOffer.For("answer", new ReceiptLine("x", "Sent", null, tone, ReceiptMark.None, null));
        Assert.False(offer.Visible);
        Assert.False(offer.Press(_ => Assert.Fail("opened")));
    }
}
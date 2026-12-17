using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using Xunit;

public sealed class FeedbackReviewTests
{
    sealed class FakeSender : IFeedbackSender
    {
        public int Calls;
        public List<FeedbackBundle> Sent = new();
        public TaskCompletionSource<FeedbackSendResult>? Hold;
        public Task<FeedbackSendResult> SendAsync(FeedbackBundle bundle, CancellationToken cancel) { Calls++; Sent.Add(bundle); if (Hold is { } hold) { cancel.Register(() => hold.TrySetCanceled(cancel)); return hold.Task; } return Task.FromResult<FeedbackSendResult>(new FeedbackSendResult.Sent(DateTimeOffset.UnixEpoch)); }
    }

    sealed class Completion(Source source) : TaskCompletionSource<FeedbackGatherResult> { public Source Source { get; } = source; }

    sealed class Source : IFeedbackBundleSource, IUiDispatcher
    {
        public TaskCompletionSource Applied = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly IUiDispatcher ui = new LockedDispatcher();
        public void Post(Action action) { ui.Post(action); var applied = Applied; Applied = new(TaskCreationOptions.RunContinuationsAsynchronously); applied.SetResult(); }
        public List<(FeedbackRequest Request, Completion Done)> Calls = new();
        public Task<FeedbackGatherResult> GatherAsync(FeedbackRequest request, IProgress<FeedbackGatherStage>? progress, CancellationToken cancel)
        {
            var done = new Completion(this);
            Calls.Add((request, done));
            return done.Task;
        }
    }

    static FeedbackBundle Bundle(params string[] labels) => new(new byte[] { 1 }, new byte[16], DateTimeOffset.UnixEpoch,
        labels.Select((l, i) => new FeedbackItem("i" + i, l, "summary " + l, 1, i > 0)).ToList());
    static async Task Finish(Completion done, Action<Completion> set)
    {
        var applied = done.Source.Applied.Task;
        set(done);
        await applied.WaitAsync(TimeSpan.FromSeconds(5));
    }

    static (FeedbackReviewViewModel Vm, FeedbackSendViewModel Send, Source Source, FakeSender Sender) Make()
    {
        var sender = new FakeSender();
        var send = new FeedbackSendViewModel(sender);
        var source = new Source();
        return (new FeedbackReviewViewModel(source, send, "s1", "Build fix", source) { NoteSettle = TimeSpan.Zero }, send, source, sender);
    }

    [Fact]
    public async Task Typing_a_note_gathers_once_it_settles_not_per_keystroke()
    {
        var source = new Source();
        var vm = new FeedbackReviewViewModel(source, new FeedbackSendViewModel(new FakeSender()), "s1", "Build fix", source) { NoteSettle = TimeSpan.FromMilliseconds(200) };
        vm.Start();
        foreach (var typed in new[] { "T", "Te", "Tes", "Test", "Testing feedbac" }) { vm.Note = typed; }
        Assert.Single(source.Calls);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (source.Calls.Count < 2 && DateTime.UtcNow < deadline) { await Task.Delay(20); }
        await Task.Delay(400);
        Assert.Equal(2, source.Calls.Count);
        Assert.Equal("Testing feedbac", source.Calls[1].Request.Note);
    }

    [Fact]
    public async Task Recovery_reviews_the_previous_run_without_optional_content_and_sends_it_once_with_no_click()
    {
        var sender = new FakeSender();
        var send = new FeedbackSendViewModel(sender);
        var source = new Source();
        var previous = new PreviousRun(true, "1.2.3", DateTimeOffset.UnixEpoch);
        var vm = new FeedbackReviewViewModel(source, send, "s1", "Build fix", source, recovery: previous);
        vm.Start();
        var request = Assert.Single(source.Calls).Request;
        Assert.Same(previous, Assert.IsType<FeedbackRecovery>(request.Recovery).Run);
        Assert.True(vm.RowsExpanded);
        Assert.False(vm.HasSession);
        Assert.Null(request.SessionTurnsFor);
        Assert.Empty(request.Note);
        Assert.Null(request.ScreenshotPng);
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Previous app run"))));
        Assert.Equal("Previous app run", Assert.Single(vm.Rows).Label);
        Assert.Single(sender.Sent);
        Assert.Equal(FeedbackSendState.Sent, send.State);
        await send.SendAsync();
        await send.RetryAsync();
        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task With_automatic_crash_reports_off_recovery_waits_for_send_and_closing_unsent_declines_it()
    {
        foreach (var press in new[] { false, true })
        {
            var sender = new FakeSender();
            var send = new FeedbackSendViewModel(sender);
            var source = new Source();
            var declined = new List<FeedbackBundle>();
            var vm = new FeedbackReviewViewModel(source, send, ui: source, recovery: new PreviousRun(true), autoSend: false, declined: declined.Add);
            vm.Start();
            var bundle = Bundle("Previous app run");
            await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(bundle)));
            Assert.Empty(sender.Sent);
            Assert.Equal(FeedbackSendState.Ready, send.State);
            Assert.True(send.CanSend);
            if (press) { await send.SendAsync(); Assert.Same(bundle, Assert.Single(sender.Sent)); }
            vm.Close();
            Assert.Equal(press ? [] : [bundle], declined);
        }
    }

    [Fact]
    public async Task Closing_an_automatic_recovery_report_never_declines_it()
    {
        var sender = new FakeSender { Hold = new() };
        var send = new FeedbackSendViewModel(sender);
        var source = new Source();
        var declined = new List<FeedbackBundle>();
        var vm = new FeedbackReviewViewModel(source, send, ui: source, recovery: new PreviousRun(true), declined: declined.Add);
        vm.Start();
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Previous app run"))));
        vm.Close();
        Assert.Empty(declined);
        sender.Hold.TrySetResult(new FeedbackSendResult.Sent(DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task Closing_recovery_during_its_automatic_upload_lets_the_upload_finish()
    {
        var sender = new FakeSender { Hold = new() };
        var send = new FeedbackSendViewModel(sender);
        var source = new Source();
        var vm = new FeedbackReviewViewModel(source, send, ui: source, recovery: new PreviousRun(true));
        vm.Start();
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Previous app run"))));
        Assert.Equal(FeedbackSendState.Sending, send.State);
        var sent = Assert.Single(sender.Sent);
        vm.Close();
        Assert.False(send.IsClosed);
        Assert.True(sender.Hold.TrySetResult(new FeedbackSendResult.Sent(DateTimeOffset.UnixEpoch)));
        Assert.Same(sent, Assert.Single(sender.Sent));
    }

    [Fact]
    public async Task Dismissing_recovery_sends_nothing_and_a_late_gather_cannot_restore_the_preview()
    {
        var sender = new FakeSender();
        var send = new FeedbackSendViewModel(sender);
        var source = new Source();
        var vm = new FeedbackReviewViewModel(source, send, ui: source, recovery: new PreviousRun(true));
        vm.Start();
        vm.Close();
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Previous app run"))));
        await send.SendAsync();
        Assert.Empty(sender.Sent);
        Assert.Empty(vm.PreviewText);
        Assert.False(send.CanSend);
    }

    [Fact]
    public void Recovery_cannot_fall_back_to_free_text_even_if_optional_fields_are_changed()
    {
        var source = new Source();
        var vm = new FeedbackReviewViewModel(source, new FeedbackSendViewModel(new FakeSender()),
            "s1", "Build fix", source, recovery: new PreviousRun(true));
        vm.Start();
        vm.Note = "private note";
        vm.ScreenshotPng = [1, 2, 3];
        vm.IncludeSessionTurns = true;
        vm.IncludeAdditional = true;
        Assert.All(source.Calls, call =>
        {
            Assert.False(call.Request.IncludeAdditional);
            Assert.NotNull(call.Request.Recovery);
            Assert.Empty(call.Request.Note);
            Assert.Null(call.Request.ScreenshotPng);
            Assert.Null(call.Request.SessionTurnsFor);
        });
        vm.Close();
    }

    [Fact]
    public async Task The_exact_preview_cannot_outlive_its_gather_or_return_after_close()
    {
        var (vm, send, source, _) = Make();
        vm.Start();
        vm.Note = "new request";
        var bundle = new FeedbackBundle(System.Text.Encoding.UTF8.GetBytes("{\"note\":\"[redacted]\"}"),
            new byte[16], DateTimeOffset.UnixEpoch, []);
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(bundle)));
        Assert.Empty(vm.PreviewText);
        Assert.False(send.CanSend);
        await Finish(source.Calls[1].Done, t => t.SetResult(new FeedbackGatherResult.Ready(bundle)));
        Assert.Equal(bundle.Text, vm.PreviewText);
        Assert.True(send.CanSend);
        vm.Note = "another request";
        Assert.Empty(vm.PreviewText);
        Assert.False(send.CanSend);
        await Finish(source.Calls[2].Done, t => t.SetResult(new FeedbackGatherResult.Refused(FeedbackRefusalReason.NoteTooLong)));
        Assert.Empty(vm.PreviewText);
        vm.Note = "last request";
        vm.Close();
        await Finish(source.Calls[3].Done, t => t.SetResult(new FeedbackGatherResult.Ready(bundle)));
        Assert.Empty(vm.PreviewText);
        Assert.False(send.CanSend);
    }

    [Fact]
    public async Task Rows_come_from_the_gathered_bundle_and_start_collapsed_with_turns_off()
    {
        var (vm, send, source, _) = Make();
        vm.Start();
        Assert.Equal(FeedbackSendState.Gathering, send.State);
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Versions", "Screenshot"))));
        Assert.Equal(new[] { "Versions", "Screenshot" }, vm.Rows.Select(r => r.Label));
        Assert.False(vm.Rows[0].Optional);
        Assert.True(vm.Rows[1].Optional);
        Assert.False(vm.RowsExpanded);
        Assert.False(vm.IncludeSessionTurns);
        Assert.Null(source.Calls[0].Request.SessionTurnsFor);
        Assert.Equal("Include the last turns of \"Build fix\"", vm.TurnsLabel);
        Assert.Equal(FeedbackSendState.Ready, send.State);
    }

    [Fact]
    public async Task Turning_on_turns_or_editing_the_note_gathers_again_with_the_new_request()
    {
        var (vm, _, source, _) = Make();
        vm.Start();
        vm.IncludeSessionTurns = true;
        vm.Note = "it broke";
        vm.IncludeAdditional = true;
        Assert.Equal(4, source.Calls.Count);
        Assert.False(source.Calls[0].Request.IncludeAdditional);
        Assert.Equal("s1", source.Calls[1].Request.SessionTurnsFor);
        Assert.Equal("it broke", source.Calls[2].Request.Note);
        Assert.Equal("s1", source.Calls[2].Request.SessionTurnsFor);
        Assert.True(source.Calls[3].Request.IncludeAdditional);
    }

    [Fact]
    public async Task A_gather_that_finishes_after_a_newer_request_is_discarded()
    {
        var (vm, send, source, _) = Make();
        vm.Start();
        vm.Note = "newer";
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Old"))));
        Assert.Empty(vm.Rows);
        Assert.Equal(FeedbackSendState.Gathering, send.State);
        await Finish(source.Calls[1].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("New"))));
        Assert.Equal("New", Assert.Single(vm.Rows).Label);
        Assert.Equal(FeedbackSendState.Ready, send.State);
    }

    [Fact]
    public async Task A_gather_that_finishes_after_close_changes_nothing()
    {
        var (vm, send, source, _) = Make();
        vm.Start();
        vm.Close();
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Late"))));
        Assert.Empty(vm.Rows);
        Assert.False(send.CanSend);
        Assert.True(send.IsClosed);
    }

    [Fact]
    public async Task Edits_after_the_report_is_sent_do_not_gather_or_change_the_rows()
    {
        var (vm, send, source, _) = Make();
        vm.Start();
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Versions"))));
        await send.SendAsync();
        vm.Note = "too late";
        Assert.Single(source.Calls);
        Assert.Equal("Versions", Assert.Single(vm.Rows).Label);
    }

    [Theory]
    [InlineData(FeedbackRefusalReason.BundleTooLarge, FeedbackSendState.TooLarge)]
    [InlineData(FeedbackRefusalReason.NoteTooLong, FeedbackSendState.Refused)]
    [InlineData(FeedbackRefusalReason.SessionUnavailable, FeedbackSendState.Refused)]
    public async Task A_refused_gather_shows_through_the_send_states_and_cannot_send(FeedbackRefusalReason reason, FeedbackSendState state)
    {
        var (vm, send, source, sender) = Make();
        vm.Start();
        await Finish(source.Calls[0].Done, t => t.SetResult(new FeedbackGatherResult.Refused(reason)));
        Assert.Equal(state, send.State);
        Assert.NotEmpty(send.Message);
        Assert.False(send.CanSend);
        Assert.Equal(0, sender.Calls);
    }

    [Fact]
    public async Task A_failed_gather_fails_the_send_view_model_and_nothing_sends_until_asked()
    {
        var (vm, send, source, sender) = Make();
        vm.Start();
        await Finish(source.Calls[0].Done, t => t.SetException(new InvalidOperationException("boom")));
        Assert.Equal(FeedbackSendState.Failed, send.State);
        Assert.DoesNotContain("boom", send.Message);
        Assert.Equal(0, sender.Calls);

        vm.Note = "again";
        await Finish(source.Calls[1].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Versions"))));
        Assert.Equal(0, sender.Calls);
        await send.SendAsync();
        Assert.Equal(1, sender.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_during_sending_gathers_again_after_cancel_or_failure_so_the_old_bundle_cannot_be_sent(bool fail)
    {
        var (vm, send, source, sender) = Make();
        vm.IncludeSessionTurns = true;
        vm.Start();
        await Finish(source.Calls[^1].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Versions", "Session turns"))));
        sender.Hold = new TaskCompletionSource<FeedbackSendResult>();
        var sending = send.SendAsync();
        Assert.Equal(FeedbackSendState.Sending, send.State);
        var gathers = source.Calls.Count;

        vm.IncludeSessionTurns = false;
        Assert.Equal(gathers, source.Calls.Count);

        if (fail) { sender.Hold.SetResult(new FeedbackSendResult.Failed(FeedbackFailureReason.UploadRejected, FeedbackRetry.Now)); }
        else { send.Cancel(); }
        await sending;

        Assert.Equal(gathers + 1, source.Calls.Count);
        Assert.Null(source.Calls[^1].Request.SessionTurnsFor);
        Assert.Equal(FeedbackSendState.Gathering, send.State);
        Assert.False(send.CanSend);
        Assert.False(send.CanRetry);

        await Finish(source.Calls[^1].Done, t => t.SetResult(new FeedbackGatherResult.Ready(Bundle("Versions"))));
        sender.Hold = null;
        await send.SendAsync();
        Assert.Equal("Versions", Assert.Single(sender.Sent[^1].Items).Label);
    }
}
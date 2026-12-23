using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class OwnerUpdateDispatchTests
{
    [Fact]
    public async Task The_existing_install_control_shows_the_authorized_hosts_returned_update_state()
    {
        await using var fixture = await Fixture.OpenAsync();
        fixture.Dispatch.Install = (_, _) => Task.FromResult(new UpdateCommandResult(UpdateAck.Accepted)
        {
            State = fixture.Dispatch.State with { Phase = UpdatePhase.Downloading, Progress = 40, RequestNow = true, CanUpdateNow = false, UpdateNowWhy = UpdateNowWhy.Busy },
        });
        await fixture.PressAsync();
        Assert.Equal("Downloading 0.2.0 (40%)\u2026", fixture.Row.StatusText);
        Assert.False(fixture.Row.CanUpdateNow);
        Assert.Null(fixture.Row.Note);
        var press = Assert.Single(fixture.Dispatch.Presses);
        Assert.Null(press.Request);
        Assert.Same(fixture.Signed, press.Now);
        Assert.Equal("0.2.0", Assert.Single(fixture.Choices).Release);
        await fixture.PublishAsync(fixture.Dispatch.State with { Current = "0.2.0", Available = null });
        Assert.StartsWith("Running 0.2.0", fixture.Row.StatusText);
    }
    [Theory]
    [InlineData(UpdateAck.Refused, ManageReason.Disabled, "blocked by instruction", "Not updated: Update now is off on this machine.")]
    [InlineData(UpdateAck.Refused, ManageReason.NotPerson, "not authorized", "Not updated: this device can't update that machine.")]
    [InlineData(UpdateAck.Refused, UpdateCode.RestartCap, "", "Not updated: Update now has used its restarts for the last 6 hours; try again later.")]
    [InlineData(UpdateAck.Refused, null, "", "Not updated: the machine refused it.")]
    public async Task A_host_refusal_is_shown_to_the_person_without_retry_or_bypass(UpdateAck outcome, string? code, string reason, string expected)
    {
        await using var fixture = await Fixture.OpenAsync();
        fixture.Dispatch.Install = (_, _) => Task.FromResult(new UpdateCommandResult(outcome, reason) { Code = code });
        await fixture.PressAsync();
        Assert.Equal(expected, fixture.Row.Note);
        Assert.Equal("0.2.0 is available (running 0.1.0).", fixture.Row.StatusText);
        Assert.True(fixture.Row.CanInstall);
        Assert.Single(fixture.Dispatch.Presses);
    }
    [Theory]
    [InlineData(UpdateAck.Accepted, "under way")]
    [InlineData(UpdateAck.Refused, "not updated")]
    [InlineData(UpdateAck.Confirm, "not sent")]
    public async Task Update_all_machines_reads_how_each_press_ended_from_the_hosts_answer(UpdateAck outcome, string expected)
    {
        await using var fixture = await Fixture.OpenAsync();
        Assert.Equal(AgentBridge.App.Core.FleetView.UpdateAll.NotSent, AgentBridge.App.Core.FleetView.UpdateAll.Ended(fixture.Row));
        fixture.Dispatch.Install = (_, _) => Task.FromResult(new UpdateCommandResult(outcome));
        await fixture.Row.InstallNowAsync(_ => Task.FromResult(outcome != UpdateAck.Confirm));
        Assert.Equal(expected, AgentBridge.App.Core.FleetView.UpdateAll.Ended(fixture.Row));
    }
    // The host accepts a Check before its app takes it, so that answer is no sign the check ran: a turn waits until the machine is seen
    // to finish it (a newer checkedAt, a last naming it, or its request seen and then gone).
    [Fact]
    public async Task A_check_is_under_way_until_the_machine_is_seen_to_finish_it_not_from_its_queued_answer()
    {
        await using var fixture = await Fixture.OpenAsync();
        fixture.Connection.Changed += fixture.Row.Changed;
        var idle = fixture.Dispatch.State with { CheckedAt = Make.T0 };
        await fixture.PublishAsync(idle);
        fixture.Dispatch.Check = _ => new UpdateCommandResult(UpdateAck.Accepted) { State = fixture.Connection.Update };
        async Task<string> AskAsync()
        {
            await fixture.Row.AskAsync(UpdateProtocol.Check);
            Assert.True(fixture.Row.Checking);
            return fixture.Dispatch.Checks[^1].Request!;
        }

        await AskAsync();
        await fixture.PublishAsync(idle = idle with { CheckedAt = Make.T0.AddMinutes(1) });
        Assert.False(fixture.Row.Checking);

        var second = await AskAsync();
        await fixture.PublishAsync(idle with { Progress = 1 });
        Assert.True(fixture.Row.Checking);
        await fixture.PublishAsync(idle = idle with { Last = new UpdateResult { Request = second, Outcome = UpdateOutcome.Current, At = Make.T0 } });
        Assert.False(fixture.Row.Checking);

        var third = await AskAsync();
        await fixture.PublishAsync(idle with { Request = third, Phase = UpdatePhase.Checking });
        Assert.True(fixture.Row.Checking);
        await fixture.PublishAsync(idle with { Progress = 2 });
        Assert.False(fixture.Row.Checking);
    }
    // #7774: a run takes only a row that can update now (or is checking), holds its Check, keeps the request from when it is sent,
    // and a reply after the machine's result does not undo the phase that result gave.
    [Fact]
    public async Task Update_all_machines_holds_checks_and_keeps_the_request_from_when_it_is_sent()
    {
        await using var fixture = await Fixture.OpenAsync(quiet: true);
        Assert.True(AgentBridge.App.Core.FleetView.UpdateAll.Eligible(fixture.Row));
        fixture.Row.Held = true;
        Assert.False(fixture.Row.CanCheck);
        fixture.Row.Held = false;
        Assert.True(fixture.Row.CanCheck);
        var answer = new TaskCompletionSource<UpdateCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Dispatch.Install = (_, _) => answer.Task;
        var turn = new AgentBridge.App.Core.FleetView.UpdateAllTurn("card") { Phase = AgentBridge.App.Core.FleetView.UpdateAll.UnderWay };
        fixture.Row.PropertyChanged += (_, _) => turn.Request ??= fixture.Row.NowRequest;
        var press = fixture.Row.InstallNowAsync(_ => Task.FromResult(true));
        await Wait.UntilAsync(() => fixture.Dispatch.Presses.Count == 1, "press");
        Assert.NotNull(turn.Request);
        Assert.Equal(fixture.Row.NowRequest, turn.Request);
        AgentBridge.App.Core.FleetView.UpdateAll.Follow(turn, new UpdateState { Last = new UpdateResult { Request = turn.Request, Outcome = UpdateOutcome.Updated, At = Make.T0 } });
        answer.SetResult(new UpdateCommandResult(UpdateAck.Accepted));
        await press;
        AgentBridge.App.Core.FleetView.UpdateAll.Settle(turn, fixture.Row);
        Assert.Equal(AgentBridge.App.Core.FleetView.UpdateAll.Updated, turn.Phase);
        await fixture.PublishAsync(fixture.Dispatch.State with { CanUpdateNow = false });
        Assert.False(AgentBridge.App.Core.FleetView.UpdateAll.Eligible(fixture.Row));
    }
    [Fact]
    public async Task Unanswered_confirmation_is_reported_before_60_seconds_without_duplicate_dispatch()
    {
        await using var fixture = await Fixture.OpenAsync();
        MachineUpdateNowPrompt? shown = null;
        var press = fixture.Row.InstallNowAsync(prompt =>
        {
            shown = prompt;
            return new TaskCompletionSource<bool>().Task;
        });
        var duplicate = fixture.PressAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(40));
        await Task.WhenAll(press, duplicate).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("Desk PC did not take it:", fixture.Row.Note);
        Assert.True(fixture.Row.CanInstall);
        Assert.True(Assert.IsType<MachineUpdateNowPrompt>(shown).Cancelled);
        Assert.Empty(fixture.Dispatch.Presses);
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_stalled_send_is_cancelled_before_the_response_timer_even_after_reconfirmation(bool cooperative, bool reconfirm)
    {
        await using var fixture = await Fixture.OpenAsync(quiet: reconfirm);
        var answer = new TaskCompletionSource<UpdateCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Dispatch.Install = (_, _) =>
        {
            if (!reconfirm || fixture.Dispatch.Presses.Count > 1) { return cooperative ? answer.Task.WaitAsync(fixture.Dispatch.DispatchToken) : answer.Task; }
            fixture.Clock.Advance(TimeSpan.FromSeconds(14));
            return Task.FromResult(new UpdateCommandResult(UpdateAck.Confirm) { State = fixture.Dispatch.State });
        };
        var clickedAt = fixture.Clock.GetUtcNow();
        var press = fixture.Row.InstallNowAsync(_ => { if (reconfirm) { fixture.Clock.Advance(TimeSpan.FromSeconds(39)); } return Task.FromResult(true); });
        fixture.Clock.Advance(TimeSpan.FromSeconds(reconfirm ? 2 : 15));
        await press.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fixture.Clock.GetUtcNow() - clickedAt < TimeSpan.FromSeconds(60));
        Assert.True(fixture.Dispatch.DispatchToken.IsCancellationRequested);
        Assert.StartsWith("Update not confirmed:", fixture.Row.Note);
        Assert.Contains("may have reached", fixture.Row.Note);
        Assert.True(fixture.Row.CanUpdateNow);
        Assert.Equal(reconfirm ? 2 : 1, fixture.Dispatch.Presses.Count);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_confirmation_shows_the_new_busy_sessions_and_only_sends_after_fresh_consent(bool accept)
    {
        await using var fixture = await Fixture.OpenAsync(quiet: true);
        var state = fixture.Dispatch.State with { Busy = new UpdateBusy { Working = 1, Waiting = 0, Sessions = [new("new-turn", UpdateBusyState.Working)] } };
        fixture.Dispatch.Install = (_, _) => Task.FromResult(fixture.Dispatch.Presses.Count == 1
            ? new UpdateCommandResult(UpdateAck.Confirm) { State = state } : new UpdateCommandResult(UpdateAck.Accepted));
        var confirmations = 0;
        await fixture.Row.InstallNowAsync(prompt =>
        {
            confirmations++;
            Assert.Equal("Mid-turn", Assert.Single(Assert.IsType<UpdateNowSheet>(prompt.Sheet).Sessions).State);
            return Task.FromResult(accept);
        });
        Assert.Equal(1, confirmations);
        Assert.Equal(accept ? 2 : 1, fixture.Dispatch.Presses.Count);
        Assert.Equal(accept ? "Update requested." : null, fixture.Row.Note);
        if (accept) { Assert.Equal("new-turn", Assert.Single(fixture.Choices[1].Accept!.Sessions!).Id); }
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_dispatch_exception_does_not_leave_the_control_busy(bool unexpected, bool malformed)
    {
        await using var fixture = await Fixture.OpenAsync();
        fixture.Dispatch.Install = (_, _) => throw (unexpected ? new ArithmeticException("fake unexpected failure")
            : malformed ? new JsonException("fake unreadable reply") : new MessageTooLargeException(65536));
        if (unexpected) { await Assert.ThrowsAsync<ArithmeticException>(() => fixture.PressAsync()); }
        else { await fixture.PressAsync(); Assert.Contains(malformed ? "may have reached" : "does not fit", fixture.Row.Note); }
        Assert.True(fixture.Row.CanUpdateNow);
    }
    [Theory]
    [InlineData(UpdateAck.Accepted)]
    [InlineData(UpdateAck.Confirm)]
    public async Task A_newer_host_event_wins_over_the_dispatch_reply(UpdateAck outcome)
    {
        await using var fixture = await Fixture.OpenAsync();
        var answer = new TaskCompletionSource<UpdateCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Dispatch.Install = (_, _) => fixture.Dispatch.Presses.Count == 1 ? answer.Task : Task.FromResult(new UpdateCommandResult(UpdateAck.Accepted));
        var press = fixture.PressAsync();
        await fixture.PublishAsync(fixture.Dispatch.State with { Phase = UpdatePhase.Installing });
        answer.SetResult(new UpdateCommandResult(outcome) { State = fixture.Dispatch.State });
        await press.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("Installing 0.2.0", fixture.Row.StatusText);
        Assert.Single(fixture.Dispatch.Presses);
    }
    [Fact]
    public async Task A_host_state_changed_during_confirmation_is_never_signed_or_dispatched()
    {
        await using var fixture = await Fixture.OpenAsync();
        await fixture.Row.InstallNowAsync(async _ =>
        {
            await fixture.PublishAsync(fixture.Dispatch.State with { Available = "0.3.0" });
            return true;
        });
        Assert.Equal(UpdateNowWords.NotSent, fixture.Row.Note);
        Assert.Empty(fixture.Choices);
        Assert.Empty(fixture.Dispatch.Presses);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_or_withdrawn_interruption_confirmation_never_dispatches(bool withdrawn)
    {
        await using var fixture = await Fixture.OpenAsync();
        await fixture.Row.InstallNowAsync(prompt =>
        {
            if (withdrawn) { fixture.Row.CancelNow(); Assert.True(prompt.Cancelled); }
            return Task.FromResult(false);
        });
        if (withdrawn) { Assert.Equal(UpdateNowWords.NotSent, fixture.Row.Note); }
        Assert.Empty(fixture.Dispatch.Presses);
        Assert.Empty(fixture.Choices);
    }
    [Fact]
    public async Task A_quiet_machine_dispatches_on_one_press_without_a_confirmation()
    {
        await using var fixture = await Fixture.OpenAsync(quiet: true);
        fixture.Dispatch.Install = (_, _) => Task.FromResult(new UpdateCommandResult(UpdateAck.Accepted));
        await fixture.Row.InstallNowAsync(_ => throw new InvalidOperationException("Quiet machines do not ask."));
        Assert.Single(fixture.Dispatch.Presses);
        Assert.Null(Assert.Single(fixture.Choices).Accept);
        Assert.Equal("Update requested.", fixture.Row.Note);
        await fixture.PublishAsync(fixture.Dispatch.State with { CanUpdateNow = false, UpdateNowWhy = UpdateNowWhy.RestartCap });
        Assert.Equal("Update now is available again later", fixture.Row.Note);
    }
    [Fact]
    public async Task A_missing_person_signature_is_shown_without_falling_back_to_plain_install()
    {
        await using var fixture = await Fixture.OpenAsync();
        fixture.CanSign = false;
        await fixture.PressAsync();
        Assert.Equal(UpdateNowWords.NotSent, fixture.Row.Note);
        Assert.Empty(fixture.Dispatch.Presses);
    }
    [Theory]
    [InlineData(UpdateNowWhy.OldApp, UpdatePhase.Idle, "Update now needs a newer app there.")]
    [InlineData(UpdateNowWhy.SignIn, UpdatePhase.Idle, "An agent sign-in is under way there")]
    [InlineData(UpdateNowWhy.Disabled, UpdatePhase.Waiting, "Update now is off on this machine")]
    [InlineData(UpdateNowWhy.SignIn, UpdatePhase.Waiting, "An agent sign-in is under way there")]
    [InlineData(null, UpdatePhase.Idle, "Update now isn't available on this machine.")]
    [InlineData("unknown", UpdatePhase.Idle, "Update now isn't available on this machine.")]
    public async Task A_disabled_control_explains_the_hosts_reason_without_promising_plain_install(string? why, UpdatePhase phase, string expected)
    {
        await using var fixture = await Fixture.OpenAsync();
        await fixture.PublishAsync(fixture.Dispatch.State with { CanUpdateNow = false, UpdateNowWhy = why, Phase = phase });
        Assert.False(fixture.Row.CanUpdateNow);
        Assert.Equal(expected, fixture.Row.Note);
    }
    [Fact]
    public async Task Disconnecting_during_confirmation_leaves_failure_on_the_surviving_page()
    {
        await using var fixture = await Fixture.OpenAsync();
        var main = new MainViewModel(fixture.Machine, new UsageViewModel(fixture.Clock)) { Time = fixture.Clock };
        var update = Assert.Single(main.MachineUpdates);
        await main.InstallMachineUpdateNowAsync(update, async prompt =>
        {
            var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            main.MachineUpdates.CollectionChanged += (_, _) => { if (main.MachineUpdates.Count == 0) { gone.TrySetResult(); } };
            await fixture.Dispatch.DisposeAsync();
            await gone.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(prompt.Cancelled);
            return false;
        });
        Assert.Null(Assert.Single(main.MachineRows).Update);
        Assert.Contains(UpdateNowWords.NotSent, main.UpdateAnnouncement);
        Assert.True(main.HasFleetNote);
        Assert.Empty(fixture.Dispatch.Presses);
        main.Remove(fixture.Machine.Key);
        Assert.False(main.HasFleetNote);
    }
    [Fact]
    public async Task Remote_update_announcements_only_report_phase_changes_and_current_press_results()
    {
        await using var fixture = await Fixture.OpenAsync();
        var downloading = fixture.Dispatch.State with { Phase = UpdatePhase.Downloading, Progress = 10, RequestNow = true };
        await fixture.PublishAsync(downloading);
        Assert.Contains("Downloading", fixture.Row.StatusAnnouncement);
        var started = fixture.Row.StatusAnnouncement;
        await fixture.PublishAsync(downloading with { Progress = 40 });
        Assert.Equal(started, fixture.Row.StatusAnnouncement);
        await fixture.PublishAsync(downloading with { Progress = 100 });
        Assert.Contains("Download finished", fixture.Row.StatusAnnouncement);
        await fixture.PublishAsync(downloading with { Phase = UpdatePhase.Installing });
        Assert.Contains(UpdateNowWords.Restarting, fixture.Row.StatusAnnouncement);
        await fixture.PublishAsync(fixture.Dispatch.State with { Last = new UpdateResult { Request = "now", Outcome = UpdateOutcome.Updated, To = "0.2.0", At = Make.T0 } });
        Assert.Null(fixture.Row.LastAnnouncement);
        fixture.Machine.NowPresses.Add("now");
        Assert.Equal("Updated to 0.2.0.", fixture.Row.LastAnnouncement);
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("Updated to 0.2.0.", fixture.Row.LastAnnouncement);
    }
    [Theory]
    [InlineData(UpdateOutcome.Updated, "Updated to 0.2.0.")]
    [InlineData(UpdateOutcome.Refused, "Not updated: the machine refused it.")]
    public async Task Identical_async_results_are_announced_once_for_each_actual_press(UpdateOutcome outcome, string expected)
    {
        await using var fixture = await Fixture.OpenAsync();
        fixture.Dispatch.Install = (_, _) => Task.FromResult(new UpdateCommandResult(UpdateAck.Accepted));
        fixture.Connection.Changed += fixture.Row.Changed;
        var announcements = new List<string?>();
        fixture.Row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(fixture.Row.LastAnnouncement)
                && (announcements.Count == 0 || announcements[^1] != fixture.Row.LastAnnouncement))
            { announcements.Add(fixture.Row.LastAnnouncement); }
        };
        await fixture.PressAsync();
        await fixture.PublishAsync(fixture.Dispatch.State with { Last = new UpdateResult { Request = fixture.Requests[0], Outcome = outcome, To = "0.2.0", At = Make.T0 } });
        Assert.Equal(expected, fixture.Row.LastAnnouncement);
        await fixture.PressAsync();
        Assert.Null(fixture.Row.LastAnnouncement);
        await fixture.PublishAsync(fixture.Dispatch.State with { Last = new UpdateResult { Request = fixture.Requests[1], Outcome = outcome, To = "0.2.0", At = Make.T0 } });
        Assert.Equal(new string?[] { null, expected, null, expected }, announcements);
        Assert.Equal(2, fixture.Dispatch.Presses.Count);
    }
    [Fact]
    public async Task Presence_loss_keeps_failure_visible_until_the_connected_machine_returns()
    {
        await using var fixture = await Fixture.OpenAsync();
        var main = new MainViewModel(fixture.Machine, new UsageViewModel(fixture.Clock)) { Time = fixture.Clock };
        var update = Assert.Single(main.MachineUpdates);
        await main.InstallMachineUpdateNowAsync(update, prompt =>
        {
            fixture.Machine.GoOffline(fixture.Clock.GetUtcNow());
            main.SetOffline([new(fixture.Machine.Key, "Desk PC", "host", Make.T0)], (_, _) => Task.FromResult<string?>(null), fixture.Clock);
            main.Restale(fixture.Machine);
            return Task.FromResult(true);
        });
        Assert.Equal(LinkState.Connected, fixture.Connection.State);
        Assert.Null(Assert.Single(main.MachineRows).Update);
        Assert.Contains(UpdateNowWords.NotSent, main.UpdateAnnouncement);
        await fixture.PublishAsync(fixture.Dispatch.State with { Progress = 1 });
        Assert.Contains(UpdateNowWords.NotSent, main.FleetNote);
        Assert.Empty(fixture.Dispatch.Presses);
        fixture.Machine.BackOnline();
        main.SetOffline([], (_, _) => Task.FromResult<string?>(null), fixture.Clock);
        main.Restale(fixture.Machine);
        await fixture.PublishAsync(fixture.Dispatch.State);
        Assert.NotNull(Assert.Single(main.MachineRows).Update);
        Assert.Null(main.UpdateAnnouncement);
    }
    [Fact]
    public async Task Connection_events_reach_the_view_models_on_the_test_UI_turn()
    {
        // As on the app's UI thread: run inline on the pipe's thread, a SyncMachineRows from an
        // update event ran beside the test's own SetOffline ("Collection was modified").
        await using var fixture = await Fixture.OpenAsync();
        var ui = TestUi.ForTest;
        var turns = new List<bool>();
        fixture.Connection.Changed += () => turns.Add(ui.OnIt);
        await fixture.PublishAsync(fixture.Dispatch.State with { Progress = 1 });
        Assert.NotEmpty(turns);
        Assert.All(turns, Assert.True);
    }
    sealed class Fixture : IAsyncDisposable
    {
        public FakeTimeProvider Clock { get; } = new(Make.T0);
        public FakeDispatch Dispatch { get; } = new();
        public HostConnection Connection { get; }
        public MachineUpdateViewModel Row { get; }
        public Machine Machine { get; }
        public bool CanSign { get; set; } = true;
        public SignedCommand Signed { get; } = new() { Body = "fake", By = "fake", Mac = "fake" };
        public List<MachineUpdateNowChoice> Choices { get; } = [];
        public List<string> Requests { get; } = [];
        Fixture()
        {
            var ui = new LockedDispatcher();
            Connection = new HostConnection(_ => Task.FromResult<IClientChannel>(Dispatch), ui);
            Machine = new Machine("desk", Connection, new CardContext
            {
                Host = Connection,
                Time = Clock,
                Folds = new FoldStore(null),
                Deliveries = new Deliveries(Connection, ui, Clock),
                Capabilities = () => Connection.Capabilities,
            });
            Row = new MachineUpdateViewModel(Machine, Clock)
            {
                SignNow = (choice, request) =>
                {
                    Assert.True(Guid.TryParse(request, out _));
                    Choices.Add(choice);
                    Requests.Add(request);
                    if (CanSign) { Machine.NowPresses.Add(request); }
                    return CanSign ? Signed : null;
                },
            };
        }
        public Task PressAsync() => Row.InstallNowAsync(prompt =>
        {
            Assert.True(Assert.IsType<UpdateNowSheet>(prompt.Sheet).Busy.Unknown);
            return Task.FromResult(true);
        });
        public async Task PublishAsync(UpdateState state)
        {
            var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Connection.Changed += () => { if (Connection.Update == state) { heard.TrySetResult(); } };
            Dispatch.Publish(state);
            await heard.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        public static async Task<Fixture> OpenAsync(bool quiet = false)
        {
            var fixture = new Fixture();
            if (quiet) { fixture.Dispatch.State = fixture.Dispatch.State with { Busy = new UpdateBusy { Working = 0, Waiting = 0 } }; }
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Ready()
            {
                if (fixture.Connection.State == LinkState.Connected && fixture.Machine.Current) { connected.TrySetResult(); }
                else if (fixture.Connection.StateDetail is { } detail) { connected.TrySetException(new InvalidOperationException(detail)); }
            }
            fixture.Connection.Changed += Ready; fixture.Connection.Sessions.Synced += Ready;
            fixture.Connection.Start();
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return fixture;
        }
        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }
    // In-memory dispatch only: no relay, pipe, process, installed app or host.
    sealed class FakeDispatch : IClientChannel
    {
        readonly Channel<ChannelEvent> events = Channel.CreateUnbounded<ChannelEvent>();
        readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        long sequence;
        public UpdateState State { get; set; } = new() { Current = "0.1.0", Available = "0.2.0", Installer = true, CanUpdateNow = true };
        public List<UpdateCommand> Presses { get; } = [];
        public CancellationToken DispatchToken { get; private set; }
        public Func<UpdateCommand, TimeSpan?, Task<UpdateCommandResult>> Install { get; set; } =
            (_, _) => throw new InvalidOperationException("No fake update answer configured.");
        public List<UpdateCommand> Checks { get; } = [];
        public Func<UpdateCommand, UpdateCommandResult> Check { get; set; } = _ => throw new InvalidOperationException("No fake check answer configured.");
        public string PeerId => "desk";
        public string PeerName => "Desk PC";
        public string PeerKind => "host";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;
        public Exception? CloseReason => null;
        public ChannelReader<ChannelEvent> Events => events.Reader;
        public async Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null,
            CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            if (op == UpdateProtocol.Install) { DispatchToken = ct; }
            object result = op switch
            {
                UpdateProtocol.Install => await TakeAsync(Assert.IsType<UpdateCommand>(data), timeout),
                UpdateProtocol.Check => Check(Recorded(Checks, Assert.IsType<UpdateCommand>(data))),
                Ops.Hello => new HelloResult(1, new MachineInfo("desk", "Desk PC", "windows", "0.1.0"), [UpdateProtocol.Capability, Capabilities.HelloChanged]),
                UpdateProtocol.Subscribe => State,
                Ops.SessionsSubscribe => new { },
                _ => throw new InvalidOperationException($"Unexpected fake dispatch: {op}"),
            };
            return JsonSerializer.SerializeToElement(new { ok = true, result }, ProtocolJson.Options);
        }
        static UpdateCommand Recorded(List<UpdateCommand> log, UpdateCommand press) { log.Add(press); return press; }
        async Task<UpdateCommandResult> TakeAsync(UpdateCommand press, TimeSpan? timeout)
        {
            Presses.Add(press);
            return await Install(press, timeout);
        }
        public async Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null,
            TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            var response = await RequestAsync(op, data, timeout, ct, progress);
            if (op == Ops.SessionsSubscribe) { Publish(AgentBridge.Protocol.Events.SessionsSynced, new SessionsSynced(0)); }
            return (response, -1);
        }
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("The client must not publish host events.");
        public void Publish(UpdateState state) => Publish(UpdateProtocol.Event, state);
        void Publish(string name, object data) =>
            events.Writer.TryWrite(new ChannelEvent(name, Interlocked.Increment(ref sequence) - 1, JsonSerializer.SerializeToElement(data, ProtocolJson.Options)));
        public ValueTask DisposeAsync()
        {
            events.Writer.TryComplete();
            closed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}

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
            State = fixture.Dispatch.State with
            {
                Phase = UpdatePhase.Downloading, Progress = 40, RequestNow = true, CanUpdateNow = false, UpdateNowWhy = UpdateNowWhy.Busy,
            },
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
    [InlineData(UpdateAck.Confirm, null, "", "Not updated: the machine refused it.")]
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

    [Fact]
    public async Task An_unanswered_dispatch_times_out_before_60_seconds_and_a_second_click_sends_nothing()
    {
        await using var fixture = await Fixture.OpenAsync();
        var answer = new TaskCompletionSource<UpdateCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Dispatch.Install = (_, bound) => answer.Task.WaitAsync(bound!.Value, fixture.Clock);
        var clickedAt = fixture.Clock.GetUtcNow();
        var press = fixture.PressAsync();
        var duplicate = fixture.PressAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        await Task.WhenAll(press, duplicate).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(fixture.Clock.GetUtcNow() - clickedAt < TimeSpan.FromSeconds(60));
        Assert.StartsWith("Desk PC did not take it:", fixture.Row.Note);
        Assert.True(fixture.Row.CanInstall);
        Assert.Single(fixture.Dispatch.Presses);
    }

    [Fact]
    public async Task A_newer_host_event_wins_over_the_dispatch_reply()
    {
        await using var fixture = await Fixture.OpenAsync();
        var answer = new TaskCompletionSource<UpdateCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Dispatch.Install = (_, _) => answer.Task;
        var press = fixture.PressAsync();
        var installed = fixture.Dispatch.State with { Phase = UpdatePhase.Installing };
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Connection.Changed += () =>
        {
            if (fixture.Connection.Update?.Phase == UpdatePhase.Installing) { heard.TrySetResult(); }
        };
        fixture.Dispatch.Publish(installed);
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(10));
        answer.SetResult(new UpdateCommandResult(UpdateAck.Accepted) { State = fixture.Dispatch.State });
        await press;

        Assert.StartsWith("Installing 0.2.0", fixture.Row.StatusText);
        Assert.Single(fixture.Dispatch.Presses);
    }

    [Fact]
    public async Task A_host_state_changed_during_confirmation_is_never_signed_or_dispatched()
    {
        await using var fixture = await Fixture.OpenAsync();
        await fixture.Row.InstallNowAsync(async _ =>
        {
            var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Connection.Changed += () => heard.TrySetResult();
            fixture.Dispatch.Publish(fixture.Dispatch.State with { Available = "0.3.0" });
            await heard.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return true;
        });
        Assert.Equal(UpdateNowWords.NotSent, fixture.Row.Note);
        Assert.Empty(fixture.Choices);
        Assert.Empty(fixture.Dispatch.Presses);
    }

    [Fact]
    public async Task Cancelled_interruption_confirmation_never_dispatches()
    {
        await using var fixture = await Fixture.OpenAsync();
        await fixture.Row.InstallNowAsync(_ => Task.FromResult(false));
        Assert.Empty(fixture.Dispatch.Presses);
        Assert.Empty(fixture.Choices);
    }

    [Fact]
    public async Task An_unanswered_confirmation_is_withdrawn_and_reported_before_60_seconds()
    {
        await using var fixture = await Fixture.OpenAsync();
        MachineUpdateNowPrompt? shown = null;
        var press = fixture.Row.InstallNowAsync(prompt =>
        {
            shown = prompt;
            return new TaskCompletionSource<bool>().Task;
        });
        fixture.Clock.Advance(TimeSpan.FromSeconds(40));
        await press.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Assert.IsType<MachineUpdateNowPrompt>(shown).Cancelled);
        Assert.StartsWith("Desk PC did not take it:", fixture.Row.Note);
        Assert.Empty(fixture.Dispatch.Presses);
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
    [InlineData(UpdateNowWhy.OldApp, "Update now needs a newer app there.")]
    [InlineData(UpdateNowWhy.SignIn, "An agent sign-in is under way there")]
    public async Task A_disabled_control_explains_the_hosts_reason_without_promising_plain_install(string why, string expected)
    {
        await using var fixture = await Fixture.OpenAsync(why: why);
        Assert.False(fixture.Row.CanUpdateNow);
        Assert.Equal(expected, fixture.Row.Note);
    }

    [Fact]
    public async Task A_withdrawn_interruption_confirmation_reports_failure_without_dispatch()
    {
        await using var fixture = await Fixture.OpenAsync();
        await fixture.Row.InstallNowAsync(prompt =>
        {
            fixture.Row.CancelNow();
            Assert.True(prompt.Cancelled);
            return Task.FromResult(false);
        });
        Assert.Equal(UpdateNowWords.NotSent, fixture.Row.Note);
        Assert.Empty(fixture.Dispatch.Presses);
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

        Fixture()
        {
            var ui = new InlineDispatcher();
            Connection = new HostConnection(_ => Task.FromResult<IClientChannel>(Dispatch), ui);
            Machine = new Machine("desk", Connection, new CardContext
            {
                Host = Connection, Time = Clock, Folds = new FoldStore(null),
                Deliveries = new Deliveries(Connection, ui, Clock), Capabilities = () => Connection.Capabilities,
            });
            Row = new MachineUpdateViewModel(Machine, Clock)
            {
                SignNow = (choice, request) =>
                {
                    Assert.True(Guid.TryParse(request, out _));
                    Choices.Add(choice);
                    return CanSign ? Signed : null;
                },
            };
        }

        public Task PressAsync() => Row.InstallNowAsync(prompt =>
        {
            Assert.NotNull(prompt.Sheet);
            Assert.True(prompt.Sheet.Busy.Unknown);
            return Task.FromResult(true);
        });

        public async Task PublishAsync(UpdateState state)
        {
            var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Connection.Changed += () => { if (Connection.Update is { } update && update.Current == state.Current && update.CanUpdateNow == state.CanUpdateNow) { heard.TrySetResult(); } };
            Dispatch.Publish(state);
            await heard.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public static async Task<Fixture> OpenAsync(bool quiet = false, string? why = null)
        {
            var fixture = new Fixture();
            if (quiet) { fixture.Dispatch.State = fixture.Dispatch.State with { Busy = new UpdateBusy { Working = 0, Waiting = 0 } }; }
            if (why is not null) { fixture.Dispatch.State = fixture.Dispatch.State with { CanUpdateNow = false, UpdateNowWhy = why }; }
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Connection.Changed += () =>
            {
                if (fixture.Connection.State == LinkState.Connected && fixture.Machine.Current) { connected.TrySetResult(); }
                else if (fixture.Connection.StateDetail is { } detail)
                { connected.TrySetException(new InvalidOperationException(detail)); }
            };
            fixture.Connection.Sessions.Synced += () =>
            {
                if (fixture.Machine.Current) { connected.TrySetResult(); }
            };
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
        public Func<UpdateCommand, TimeSpan?, Task<UpdateCommandResult>> Install { get; set; } =
            (_, _) => throw new InvalidOperationException("No fake update answer configured.");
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
            object result;
            if (op == UpdateProtocol.Install)
            {
                var press = Assert.IsType<UpdateCommand>(data);
                Presses.Add(press);
                result = await Install(press, timeout);
            }
            else
            {
                result = op switch
                {
                    Ops.Hello => new HelloResult(1, new MachineInfo("desk", "Desk PC", "windows", "0.1.0"),
                        [UpdateProtocol.Capability, Capabilities.HelloChanged]),
                    UpdateProtocol.Subscribe => State,
                    Ops.SessionsSubscribe => new { },
                    _ => throw new InvalidOperationException($"Unexpected fake dispatch: {op}"),
                };
            }
            return JsonSerializer.SerializeToElement(new { ok = true, result }, ProtocolJson.Options);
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

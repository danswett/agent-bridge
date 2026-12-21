using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class UpdateAcceptanceTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 10, 20, 0, 0, TimeSpan.Zero);
    const string Release = "0.5.0";

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Acceptance_is_durable_before_acknowledgement_and_new_turns_do_not_undo_it(bool duringDeparture, bool writable, bool consentExpires)
    {
        using var f = new Fixture();
        using var host = P256KeyPair.Generate();
        using var phone = P256KeyPair.Generate();
        var time = new FakeTimeProvider(Now);
        var request = Guid.NewGuid().ToString();
        var command = SignedCommands.Sign(phone, host.Public, new CommandBody
        {
            V = 1,
            Action = UpdateProtocol.NowAction,
            Request = request,
            Principal = new CommandPrincipal { Kind = "user", Device = Wire.DeviceId(phone.Public) },
            Target = new CommandTarget { Machine = Wire.DeviceId(host.Public) },
            To = Wire.DeviceId(host.Public),
            IssuedAt = Now.ToUnixTimeSeconds(),
            ExpiresAt = Now.AddMinutes(1).ToUnixTimeSeconds(),
            Args = JsonSerializer.SerializeToElement(new { now = true, release = Release }, ProtocolJson.Options),
        });
        var session = new Session
        {
            Id = Guid.NewGuid().ToString(),
            Agent = AgentKind.Copilot,
            Status = SessionStatus.Working,
            StatusSince = Now,
            UpdatedAt = Now,
            Activity = new Activity { Response = "the turn is still running" },
        };
        var sessions = new Sessions();
        var transcript = f.CopilotSession(session.Id, 100);
        void StartTurn()
        {
            if (sessions.Get(session.Id) is not null) { return; }
            Fixture.Append(transcript, Copilot.User("continue", 1), Copilot.Assistant(session.Activity!.Response!, 2));
            f.Processes.Run(AgentKind.Copilot, 100);
            sessions.Set(session);
            if (consentExpires) { time.Advance(UpdateProtocol.NowLife); }
        }
        var delivery = new DeliveryGate(time);
        var accepted = false;
        var composed = ManageComposition.For(new HostSettings(true), host, f.Root, delivery,
            () => null, null, () => throw new InvalidOperationException("no host process may restart"), null, "Fake host",
            time: time, otherHosts: () =>
            {
                if (accepted && duringDeparture) { StartTurn(); }
                return null;
            });
        composed.Manage.Start();
        var peer = Wire.DeviceId(phone.Public);
        composed.Manage.AttachPresence(() => [new(peer, "Fake phone", "pwa", Now)]);
        var updates = new UpdateService("0.4.0", time: time)
        {
            Now = composed.UpdateNow(sessions, f.Root),
            DepartWait = TimeSpan.Zero,
            ReadHaltPolicy = _ =>
            {
                if (!writable) { Directory.CreateDirectory(Path.Combine(f.Root, UpdateNowRecord.FileName + ".tmp")); }
                return Task.FromResult(new HaltPolicySnapshot(new(1, """{"v":1,"halted":[]}""", []), Now, true));
            },
        };
        using var app = new App();
        updates.Report(app, new UpdateReport(new UpdateState
        {
            Current = "0.4.0",
            Installer = true,
            Available = Release,
        }, null, CarriesUpdateNow: true));

        var answer = await updates.AskNowAsync(peer, new UpdateCommand { Now = command }, command);
        var saved = new UpdateNowRecord(f.Root, Now, _ => { }).Find(request, Now);
        if (!writable)
        {
            Assert.Equal(UpdateAck.Refused, answer.Outcome);
            Assert.Equal(ManageReason.Unavailable, answer.Code);
            Assert.Empty(updates.Asks);
            Assert.Null(saved!.Outcome);
            Assert.Equal(ManageReason.Changed, (await updates.DepartAsync(request)).Code);
            return;
        }
        Assert.Equal(UpdateAck.Accepted, answer.Outcome);
        Assert.Equal("accepted", saved!.Outcome);
        Assert.NotNull(saved.Command);
        Assert.Equal(request, Assert.Single(updates.Asks).Request);
        accepted = true;
        if (!duringDeparture) { StartTurn(); }
        var reply = Guid.NewGuid();
        var replyLines = new List<byte[]>();
        using (var journal = new DeliveryJournal(new byte[32], replyLines.Add, _ => { }))
        {
            journal.Write(session.Id, new DeliveryHeader("agent:peer", reply.ToString("D"), null, Now, "normal", 0), "the accepted reply", DeliveryState.Enqueued);
        }

        var result = await updates.DepartAsync(request);

        if (consentExpires)
        {
            Assert.Equal(UpdateDepartureOutcome.Waiting, result.Outcome);
            Assert.Equal(UpdateWaitingCode.TurnRunning, result.Code);
            Assert.Equal(SessionStatus.Working, session.Status);
            Assert.False(new UpdateNowRecord(f.Root, time.GetUtcNow(), _ => { }).Find(request, time.GetUtcNow())!.Done);
            sessions.Set(session with { Status = SessionStatus.Idle });
            Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(request)).Outcome);
            return;
        }
        Assert.Equal(UpdateDepartureOutcome.Committed, result.Outcome);
        Assert.NotNull(result.Transition);
        // #8945 (a): once committed, nothing more is delivered, and the app's stop for it asks no turn wait, so it is
        // ready at once rather than waiting on a turn no delivery can finish: the departure watchdog never fires.
        Assert.Null(delivery.TryEnterDelivery());
        var stops = new PlannedStops(delivery, TimeSpan.FromSeconds(15), _ => { });
        var stopping = stops.PrepareUpdateStopAsync(null, null);
        Assert.True(stopping.IsCompleted);
        using (var stop = await stopping) { Assert.NotNull(stop); }
        time.Advance(DepartureWatchdog.DefaultBound - TimeSpan.FromSeconds(1));
        Assert.Equal(DepartureState.Committed, composed.Lifecycle.Departure.State);
        Assert.Null(delivery.TryEnterDelivery());
        Assert.Same(session, Assert.Single(sessions.Snapshot()));
        Assert.Equal(SessionStatus.Working, session.Status);
        Assert.Equal("the turn is still running", session.Activity!.Response);
        await using var reconnected = f.Source();
        await reconnected.RefreshAsync();
        var restored = Assert.Single(reconnected.Snapshot());
        Assert.Equal(session.Id, restored.Id);
        Assert.Equal(session.Status, restored.Status);
        Assert.Equal(session.Activity.Response, restored.Activity!.Response);
        // A reply accepted for the interrupted session before the commit is journalled, never handed off, so it resumes after the restart.
        var replies = replyLines.Select(line => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!).ToArray();
        using (var reopened = new DeliveryJournal(new byte[32], _ => { }, _ => { }, replies))
        {
            Assert.True(reopened.RecoverPending(session.Id, reply, "the accepted reply", out var recovered));
            Assert.NotNull(recovered);
        }
        Assert.True(new UpdateNowRecord(f.Root, Now, _ => { }).Find(request, Now)!.Done);
        Assert.Equal(UpdateDepartureOutcome.Committed, (await updates.DepartAsync(request)).Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_acceptance_write_does_not_keep_an_accepted_press_in_memory(bool replacing)
    {
        using var f = new Fixture();
        var request = Guid.NewGuid().ToString();
        var log = new List<string>();
        var record = new UpdateNowRecord(f.Root, Now, log.Add);
        var prior = Guid.NewGuid().ToString();
        var command = new SignedCommand { Body = "record-only", By = "record-only", Mac = "record-only" };
        if (replacing) { Assert.True(record.Add(new(prior, Now, "pwa test", Outcome: "accepted", Command: command), Now)); }
        Assert.True(record.Add(new(request, Now, "pwa test"), Now));
        Directory.CreateDirectory(Path.Combine(f.Root, UpdateNowRecord.FileName + ".tmp"));

        Assert.False(record.Answer(request, "accepted", null, null, replacing ? command : null));

        Assert.Null(record.Find(request, Now)!.Outcome);
        Assert.Null(new UpdateNowRecord(f.Root, Now, log.Add).Find(request, Now)!.Outcome);
        Assert.Contains(log, line => line.Contains("could not be written", StringComparison.Ordinal));
        if (replacing)
        {
            Assert.False(record.Find(prior, Now)!.Done);
            Assert.False(new UpdateNowRecord(f.Root, Now, log.Add).Find(prior, Now)!.Done);
            Directory.Delete(Path.Combine(f.Root, UpdateNowRecord.FileName + ".tmp"));
            Assert.True(record.Answer(request, "accepted", null, null, command));
            Assert.True(new UpdateNowRecord(f.Root, Now, log.Add).Find(prior, Now)!.Done);
        }
    }

    sealed class Sessions : ISessionSource
    {
        IReadOnlyList<Session> all = [];
        public long Revision { get; private set; }
        public event EventHandler<SessionChange>? Changed;
        public void Set(Session session)
        {
            all = [session];
            Changed?.Invoke(this, new(SessionChangeKind.Upserted, session.Id, session, ++Revision));
        }
        public IReadOnlyList<Session> Snapshot() => all;
        public SessionList List(string? cursor = null) => new(all, Revision);
        public Session? Get(string id) => all.FirstOrDefault(session => session.Id == id);
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class App : IProtocolChannel, IDisposable
    {
        readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PeerId => "local-app";
        public string PeerName => "app";
        public string PeerKind => "local";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
        public void Dispose() => closed.TrySetResult();
    }
}

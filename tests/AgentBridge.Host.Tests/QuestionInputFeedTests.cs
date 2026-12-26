using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// question.input (sensitive): a subscription and session.history strip it for every reader but the person.
public sealed class QuestionInputFeedTests
{
    const string Secret = "secret-token-6c1";

    static Session Waiting() => FleetPublisherTests.NewSession(1) with
    {
        Status = SessionStatus.Waiting,
        Question = FleetPublisherTests.Ask(QuestionKind.Approval) with { Input = $"git push https://{Secret}@example.test" },
    };

    [Fact]
    public void Offline_watch_json_strips_input()
    {
        var line = SessionCommands.OfflineWatchJson(new SessionEvent(Events.SessionUpsert, Waiting()));
        Assert.Contains("\"question\"", line);
        Assert.DoesNotContain(Secret, line);
    }

    sealed class Capture : IProtocolChannel
    {
        public readonly List<string> Sent = [];
        public readonly List<string> Names = [];
        public int Count { get { lock (Sent) { return Sent.Count; } } }
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "local";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default)
        {
            lock (Sent)
            {
                Names.Add(name);
                Sent.Add(JsonSerializer.Serialize(data, ProtocolJson.Options));
                return Task.FromResult((long)Sent.Count);
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_subscription_carries_input_only_to_the_person(bool person, bool patch)
    {
        var source = new FleetPublisherTests.Source { Sessions = [] };
        var subscription = source.Subscribe();
        subscription.Channel.Writer.TryWrite(new(Events.SessionUpsert, Waiting(), 1));
        subscription.Channel.Writer.TryComplete();
        var feed = new SessionService.Feed(subscription, patch, new SessionService.Subscriber(), TimeProvider.System, TimeSpan.Zero, person: () => person);
        var channel = new Capture();
        await feed.RunAsync(channel, _ => { });
        Assert.Contains(channel.Sent, s => s.Contains("private question text", StringComparison.Ordinal));
        Assert.Equal(person, channel.Sent.Any(s => s.Contains(Secret, StringComparison.Ordinal)));
    }

    // A pipe that subscribed as the person and is credentialed afterwards (agent.hello) is asked again at each send:
    // a change held for the quiet interval, or a patch, carries no input once it is an agent's (#8481 review).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_subscriber_credentialed_after_subscribing_is_sent_no_input(bool patch)
    {
        var source = new FleetPublisherTests.Source { Sessions = [] };
        var subscription = source.Subscribe();
        var person = true;
        var feed = new SessionService.Feed(subscription, patch, new SessionService.Subscriber(), TimeProvider.System, TimeSpan.Zero, person: () => person);
        var channel = new Capture();
        person = false;
        subscription.Channel.Writer.TryWrite(new(Events.SessionUpsert, Waiting(), 1));
        subscription.Channel.Writer.TryWrite(new(Events.SessionUpsert, Waiting() with { Title = "changed" }, 2));
        subscription.Channel.Writer.TryComplete();
        await feed.RunAsync(channel, _ => { });
        Assert.Contains(channel.Sent, s => s.Contains("private question text", StringComparison.Ordinal));
        Assert.DoesNotContain(channel.Sent, s => s.Contains(Secret, StringComparison.Ordinal));
    }

    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // The session as a patch client holds it after every session.patch it was sent, applied in order.
    static string ClientView(Capture channel)
    {
        System.Text.Json.Nodes.JsonObject? held = null;
        long? seq = null;
        for (var i = 0; i < channel.Names.Count; i++)
        {
            if (channel.Names[i] != Events.SessionPatch) { continue; }
            held = SessionPatches.Apply(held, seq, JsonSerializer.Deserialize<SessionPatch>(channel.Sent[i], ProtocolJson.Options)!);
            seq = i + 1;
        }
        return held!.ToJsonString();
    }

    // Past sessions.synced, with the person's input already sent: once the reader is an agent's, the live patch on that
    // baseline carries none of it (#8481 GPT review P2).
    [Fact]
    public async Task A_live_patch_after_the_input_went_to_the_person_carries_none_once_the_reader_is_not()
    {
        var source = new FleetPublisherTests.Source { Sessions = [] };
        var subscription = source.Subscribe();
        var person = true;
        var feed = new SessionService.Feed(subscription, true, new SessionService.Subscriber(), TimeProvider.System, TimeSpan.Zero, person: () => person);
        var channel = new Capture();
        var run = feed.RunAsync(channel, _ => { });
        // The fixture's subscription starts with sessions.synced, so this upsert is live: the baseline, with the input.
        subscription.Channel.Writer.TryWrite(new(Events.SessionUpsert, Waiting(), 1));
        await HostWait.UntilAsync(() => channel.Count == 2, "sessions.synced and the baseline", Patience);
        Assert.Contains(Secret, channel.Sent[1], StringComparison.Ordinal);

        person = false;
        subscription.Channel.Writer.TryWrite(new(Events.SessionUpsert, Waiting() with { Title = "changed" }, 2));
        subscription.Channel.Writer.TryComplete();
        await run;

        Assert.Equal([Events.SessionsSynced, Events.SessionPatch, Events.SessionPatch], channel.Names);
        Assert.Contains("changed", channel.Sent[2], StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, channel.Sent[2], StringComparison.Ordinal);
        // The patch takes the input out of what the client holds, not only leaves it out of the patch.
        Assert.Contains("private question text", ClientView(channel), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, ClientView(channel), StringComparison.Ordinal);
    }

    // A live change held for the quiet interval while the reader was the person, released after it is an agent's: the
    // release is stripped at the send, not only when it arrived (#8481 GPT review P2).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_held_while_the_reader_was_the_person_goes_without_input_once_it_is_not(bool patch)
    {
        var source = new FleetPublisherTests.Source { Sessions = [] };
        var subscription = source.Subscribe();
        var person = true;
        var time = new TimerClock();
        var quiet = TimeSpan.FromSeconds(10);
        var state = new SessionService.Subscriber { Focus = new FocusRequest { Visible = true, Open = "another-session" } };
        var feed = new SessionService.Feed(subscription, patch, state, time, quiet, person: () => person);
        var channel = new Capture();
        var run = feed.RunAsync(channel, _ => { });
        // After the fixture's sessions.synced: the baseline goes at once (new to this subscription), the first change
        // after a quiet spell goes at once, and the next waits for the interval.
        subscription.Channel.Writer.TryWrite(new(Events.SessionUpsert, Waiting(), 1));
        subscription.Channel.Writer.TryWrite(new(Events.SessionUpsert, Waiting() with { Title = "first" }, 2));
        subscription.Channel.Writer.TryWrite(new(Events.SessionUpsert, Waiting() with { Title = "second" }, 3));
        // Hold counts the change before it makes its timer: the clock moves only once that timer is there.
        await HostWait.UntilAsync(() => feed.Held == 1 && Volatile.Read(ref time.Timers) == 1, "the second change held, its timer made", Patience);
        Assert.Equal(3, channel.Count);
        Assert.Contains(Secret, channel.Sent[1], StringComparison.Ordinal);

        person = false;
        time.Advance(quiet);
        await HostWait.UntilAsync(() => channel.Count == 4, "the held change released", Patience);
        subscription.Channel.Writer.TryComplete();
        await run;

        Assert.Equal(patch ? Events.SessionPatch : Events.SessionUpsert, channel.Names[3]);
        Assert.Contains("second", channel.Sent[3], StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, channel.Sent[3], StringComparison.Ordinal);
        if (patch) { Assert.DoesNotContain(Secret, ClientView(channel), StringComparison.Ordinal); }
    }

    sealed class TimerClock() : Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch)
    {
        public int Timers;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref Timers);
            return timer;
        }
    }

    sealed class HistorySource(HistoryTurn turn, Action? reading = null) : ISessionSource
    {
        readonly FleetPublisherTests.Source inner = new() { Sessions = [Waiting()] };
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public bool ServesHistory => true;
        public long Revision => inner.Revision;
        public IReadOnlyList<Session> Snapshot() => inner.Snapshot();
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) => inner.Get(id);
        public SessionSubscription Subscribe() => inner.Subscribe();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<HistoryResult> HistoryAsync(string id, string? before, int limit, CancellationToken cancellationToken = default)
        {
            reading?.Invoke();
            return Task.FromResult(new HistoryResult { Turns = [turn] });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_carries_input_only_to_the_person(bool person)
    {
        var at = DateTimeOffset.UnixEpoch;
        var turn = new HistoryTurn { Id = "t1", At = at, Parts = [new() { Id = "p1", Kind = HistoryPartKind.Question, At = at, Question = Waiting().Question }] };
        var sessions = new SessionService(new HistorySource(turn), new MachineInfo("machine", "Test", "windows", "0.1.0"));
        var data = JsonSerializer.SerializeToElement(new { id = Waiting().Id });
        var result = person ? await sessions.HandleAsync(new Capture(), HistoryProtocol.Op, data, null, null, null, null, person: true) : await sessions.HandleAsync(new Capture(), HistoryProtocol.Op, data);
        var sent = JsonSerializer.Serialize(result, ProtocolJson.Options);
        Assert.Contains("private question text", sent);
        Assert.Equal(person, sent.Contains(Secret, StringComparison.Ordinal));
    }

    // session.question (#1010) sends the whole question, so it strips the input for other readers as session.get does.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Whole_question_carries_input_only_to_the_person(bool person)
    {
        var source = new FleetPublisherTests.Source { Sessions = [Waiting()] };
        var sessions = new SessionService(source, new MachineInfo("machine", "Test", "windows", "0.1.0"), answers: new AnswerAuditStub(source));
        var data = JsonSerializer.SerializeToElement(new { id = Waiting().Id, question = Waiting().Question!.Id });

        var result = Assert.IsType<QuestionResult>(person
            ? await sessions.HandleAsync(new Capture(), QuestionProtocol.Op, data, null, null, null, null, person: true)
            : await sessions.HandleAsync(new Capture(), QuestionProtocol.Op, data));

        var sent = JsonSerializer.Serialize(result, ProtocolJson.Options);
        Assert.Equal(person, sent.Contains(Secret, StringComparison.Ordinal));
        // The answer is checked against the question as held, Input included, so only the person's digest could ever match it.
        Assert.Equal(person ? QuestionProtocol.Digest(source.GetUnbudgeted(Waiting().Id)!.Question!) : null, result.Digest);
    }

    // The person is asked after the history read, not before it: a pipe that becomes credentialed (agent.hello) while the
    // read is pending gets the turns stripped.
    [Fact]
    public async Task History_asks_whether_the_reader_is_the_person_after_the_read()
    {
        var at = DateTimeOffset.UnixEpoch;
        var turn = new HistoryTurn { Id = "t1", At = at, Parts = [new() { Id = "p1", Kind = HistoryPartKind.Question, At = at, Question = Waiting().Question }] };
        var person = true;
        var sessions = new SessionService(new HistorySource(turn, () => person = false), new MachineInfo("machine", "Test", "windows", "0.1.0"));
        var data = JsonSerializer.SerializeToElement(new { id = Waiting().Id });

        var result = await sessions.HandleAsync(new Capture(), HistoryProtocol.Op, data, null, null, null, null, personNow: () => person);

        var sent = JsonSerializer.Serialize(result, ProtocolJson.Options);
        Assert.Contains("private question text", sent);
        Assert.DoesNotContain(Secret, sent, StringComparison.Ordinal);
    }
    // Home Assistant, notifications, and the diagnostics, crash, feedback and debug-dump paths (Eng, R3 a).
    [Fact]
    public void No_notification_home_assistant_or_diagnostics_path_reads_question_input()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var src = Path.Combine(root.FullName, "src");
        string[] folders = ["AgentBridge.HomeAssistant", "AgentBridge.FeedbackInbox", "AgentBridge.FeedbackEnvelope", Path.Combine("AgentBridge.App.Core", "Feedback"),
            Path.Combine("AgentBridge.Host.Core", "Diagnostics")];
        var files = folders.SelectMany(f => Directory.GetFiles(Path.Combine(src, f), "*.cs", SearchOption.AllDirectories))
            .Concat(Directory.GetFiles(Path.Combine(src, "AgentBridge.App"), "SelfTest*Diagnos*.cs"))
            .Concat(new[]
            {
                Path.Combine(src, "AgentBridge.App.Core", "Toasts.cs"), Path.Combine(src, "AgentBridge.App", "Toasts.cs"), Path.Combine(src, "AgentBridge.Host", "PushNotifier.cs"),
                Path.Combine(src, "AgentBridge.Protocol", "Push.cs"), Path.Combine(src, "AgentBridge.Relay", "PushGateway.cs"),
                Path.Combine(src, "AgentBridge.Host.Core", "NotificationClasses.cs"),
                Path.Combine(src, "AgentBridge.Host", "RemoteDiagnostics.cs"), Path.Combine(src, "AgentBridge.Host", "DeliveryJournal.Diagnostics.cs"),
                Path.Combine(src, "AgentBridge.Host", "PublicFeedbackCheckCommand.cs"), Path.Combine(src, "AgentBridge.Protocol", "Diagnostics.cs"),
                Path.Combine(src, "AgentBridge.Relay", "Feedback.cs"), Path.Combine(src, "AgentBridge.App", "FeedbackDialog.xaml.cs"),
                Path.Combine(src, "AgentBridge.App.Core", "MachineDiagnosis.cs"), Path.Combine(src, "AgentBridge.App.Core", "HostCrashOffer.cs"),
                Path.Combine(src, "AgentBridge.App.Core", "WindowsMiniDump.cs"), Path.Combine(src, "AgentBridge.App.Core", "ReportThis.cs"),
                Path.Combine(src, "AgentBridge.App.Core", "FeedbackSendViewModel.cs"),
            });
        foreach (var file in files)
        {
            Assert.True(File.Exists(file), file);
            Assert.DoesNotMatch(@"(?<!Xaml)\.Input\b", File.ReadAllText(file));
        }
    }
}

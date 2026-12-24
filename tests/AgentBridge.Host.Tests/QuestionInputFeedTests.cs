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
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "local";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default)
        {
            Sent.Add(JsonSerializer.Serialize(data, ProtocolJson.Options));
            return Task.FromResult((long)Sent.Count);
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

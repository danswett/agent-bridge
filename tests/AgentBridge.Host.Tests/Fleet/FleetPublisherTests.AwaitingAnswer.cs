using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Xunit;

public sealed partial class FleetPublisherTests
{
    [Theory]
    [InlineData(65536, true)]
    [InlineData(16384, true)]
    [InlineData(65536, false)]
    [InlineData(16384, false)]
    public async Task Recent_forms_survive_session_count_and_byte_budget_truncation(int budget, bool supportsAwaitingAnswer)
    {
        source.Sessions = Enumerable.Range(1, 65).Select(i => NewSession(i) with
        { Owner = new() { State = SessionEvidenceState.Known, Principal = new string('p', 128) } }).ToList();
        var question = Ask(QuestionKind.Form) with { AskedAt = Fixture.T0.AddMinutes(2) };
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working, Question = question };
        var publisher = new FleetPublisher(source, "machine", _ => new string('n', 64), time);
        Assert.True(await publisher.PublishAsync(Put, relayRecordMaxBytes: budget, relaySupportsAwaitingAnswer: supportsAwaitingAnswer));
        var record = Assert.Single(sent);
        var sessions = Published(record);
        Assert.True(record.GetProperty("truncated").GetBoolean());
        Assert.Equal(65, record.GetProperty("total").GetInt32());
        if (budget == 65536) { Assert.Equal(64, sessions.Length); }
        else { Assert.InRange(sessions.Length, 1, 63); }
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(record.GetRawText()), 1, budget);
        Assert.Equal("0000000000000001", sessions[0].GetProperty("id").GetString());
        Assert.Equal(supportsAwaitingAnswer ? "awaitingAnswer" : "waiting", sessions[0].GetProperty("state").GetString());
        Assert.Equal(question.AskedAt, sessions[0].GetProperty("since").GetDateTimeOffset());
        var timestamps = sessions.Select(s => s.GetProperty("since").GetDateTimeOffset()).ToArray();
        Assert.Equal(timestamps.OrderDescending(), timestamps);
        Assert.DoesNotContain(sessions, s => s.GetProperty("id").GetString() == "0000000000000002");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unchanged_form_keeps_its_state_observation_when_coarse_status_changes(bool supportsAwaitingAnswer)
    {
        source.Sessions = [NewSession(1) with { Status = SessionStatus.Working, Question = Ask(QuestionKind.Form) }];
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsFieldObservedAt: true, relaySupportsAwaitingAnswer: supportsAwaitingAnswer));
        var first = Assert.Single(Published(sent[^1]));
        time.Advance(TimeSpan.FromSeconds(1));
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Waiting, StatusSince = time.GetUtcNow() };
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsFieldObservedAt: true, relaySupportsAwaitingAnswer: supportsAwaitingAnswer));
        var next = Assert.Single(Published(sent[^1]));
        Assert.Equal(first.GetProperty("state").GetString(), next.GetProperty("state").GetString());
        Assert.Equal(first.GetProperty("since").GetDateTimeOffset(), next.GetProperty("since").GetDateTimeOffset());
        Assert.Equal(first.GetProperty("fieldObservedAt").GetProperty("state").GetString(), next.GetProperty("fieldObservedAt").GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reconnect_that_changes_the_published_form_state_restamps_its_observation(bool supportsAwaitingAnswer)
    {
        source.Sessions = [NewSession(1) with { Status = SessionStatus.Working, Question = Ask(QuestionKind.Form) }];
        var publication = new FleetPublication(source, "machine", share: true, time: time);
        Assert.True(await publication.PollAsync(Put, relaySupportsFieldObservedAt: true, relaySupportsAwaitingAnswer: supportsAwaitingAnswer));
        Assert.Equal(supportsAwaitingAnswer ? "awaitingAnswer" : "waiting", Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await publication.PollAsync(Put, force: true, relaySupportsFieldObservedAt: true, relaySupportsAwaitingAnswer: !supportsAwaitingAnswer));
        var next = Assert.Single(Published(sent[^1]));
        Assert.Equal(supportsAwaitingAnswer ? "waiting" : "awaitingAnswer", next.GetProperty("state").GetString());
        Assert.Equal(source.Sessions[0].Question!.AskedAt, next.GetProperty("since").GetDateTimeOffset());
        Assert.Equal(time.GetUtcNow().ToUnixTimeMilliseconds(), next.GetProperty("fieldObservedAt").GetProperty("state").GetDateTimeOffset().ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(SessionStatus.Working, false)]
    [InlineData(SessionStatus.Waiting, false)]
    [InlineData(SessionStatus.Idle, false)]
    [InlineData(SessionStatus.Working, true)]
    [InlineData(SessionStatus.Idle, true)]
    public async Task A_pending_form_is_a_form_wait_on_another_machines_roster_never_busy(SessionStatus status, bool supportsWait)
    {
        source.Sessions = [NewSession(1) with { Status = status, Question = Ask(QuestionKind.Form) }];
        var registry = new SessionRegistry(time);
        var publisher = new FleetPublisher(source, "publisher", time: time);
        Assert.True(await publisher.PublishAsync((record, _) =>
        {
            Assert.Null(registry.Put("account", "publisher", record));
            return Task.CompletedTask;
        }, relaySupportsAwaitingAnswer: true, relaySupportsWait: supportsWait));

        // Under rosterWaitV1 the wire says waiting plus a form wait; the legacy alias reads exactly the same (Decision 4).
        var stored = JsonDocument.Parse(Assert.Single(registry.Read("account")).Json).RootElement;
        var wire = (stored.TryGetProperty("record", out var inner) ? inner : stored).GetProperty("sessions")[0];
        Assert.Equal(supportsWait ? "waiting" : "awaitingAnswer", wire.GetProperty("state").GetString());
        Assert.Equal(supportsWait, wire.TryGetProperty("wait", out _));
        var machine = Assert.Single(await new Roster(registry).ReadAsync(default));
        Assert.Equal("publisher", machine.Id);
        var row = Assert.Single(machine.Sessions);
        var asked = source.Sessions[0].Question!.AskedAt;
        Assert.Equal(("waiting", asked, new FleetWait(RosterWait.Form, asked)), (row.State, row.Since, row.Wait));
        Assert.Empty(registry.Read("another-account"));
        Assert.DoesNotContain("private", Assert.Single(registry.Read("account")).Json);
    }

    [Fact]
    public async Task Answering_a_form_republishes_working_without_waiting_for_a_heartbeat()
    {
        source.Sessions = [NewSession(1) with { Status = SessionStatus.Working, Question = Ask(QuestionKind.Form) }];
        var publication = new FleetPublication(source, "machine", share: true, time: time);
        Assert.True(await publication.PollAsync(Put, relaySupportsAwaitingAnswer: true));
        Assert.Equal("awaitingAnswer", Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
        source.Sessions[0] = source.Sessions[0] with { Question = null };
        Assert.True(await publication.PollAsync(Put, relaySupportsAwaitingAnswer: true));
        Assert.Equal("working", Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(SessionStatus.Working)]
    [InlineData(SessionStatus.Waiting)]
    [InlineData(SessionStatus.Idle)]
    [InlineData(SessionStatus.Ending)]
    public async Task Ordinary_states_and_approval_waits_are_not_reclassified_as_form_questions(SessionStatus status)
    {
        source.Sessions = [NewSession(1) with { Status = status }];
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsAwaitingAnswer: true));
        var expected = JsonNamingPolicy.CamelCase.ConvertName(status.ToString());
        Assert.Equal(expected, Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
        source.Sessions[0] = source.Sessions[0] with { Question = Ask(QuestionKind.Approval) };
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsAwaitingAnswer: true));
        Assert.Equal(expected, Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Ending_keeps_precedence_over_a_form_that_has_not_yet_been_removed()
    {
        source.Sessions = [NewSession(1) with { Status = SessionStatus.Ending, Question = Ask(QuestionKind.Form) }];
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, relaySupportsAwaitingAnswer: true));
        Assert.Equal("ending", Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Asking_or_answering_a_form_without_a_status_change_restamps_the_state_observation()
    {
        source.Sessions = [NewSession(1) with { Status = SessionStatus.Working }];
        var publisher = new FleetPublisher(source, "machine", time: time);
        async Task<string?> Stamp()
        {
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsFieldObservedAt: true, relaySupportsAwaitingAnswer: true));
            return Assert.Single(Published(sent[^1])).GetProperty("fieldObservedAt").GetProperty("state").GetString();
        }
        var working = await Stamp();
        Assert.Equal(working, await Stamp());
        source.Sessions[0] = source.Sessions[0] with { Question = Ask(QuestionKind.Form) with { AskedAt = source.Sessions[0].StatusSince } };
        var asked = await Stamp();
        Assert.NotEqual(working, asked);
        source.Sessions[0] = source.Sessions[0] with { Question = null };
        Assert.NotEqual(asked, await Stamp());
    }

    [Theory]
    [InlineData(SessionStatus.Working)]
    [InlineData(SessionStatus.Waiting)]
    [InlineData(SessionStatus.Idle)]
    public async Task Reconnecting_to_an_old_relay_downgrades_a_pending_form_to_waiting_never_busy(SessionStatus status)
    {
        source.Sessions = [NewSession(1) with { Status = status, Question = Ask(QuestionKind.Form) }];
        var publication = new FleetPublication(source, "machine", share: true, time: time);
        async Task Connect(bool supports)
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = publication.RunAsync(Put, disconnected.Task, relaySupportsAwaitingAnswer: supports);
            // #8326: the bound only catches a hang. Every wait in RunAsync is cancelled on disconnect, but its continuations need the thread
            // pool, which a loaded Windows runner held past 5 s; the states asserted below are what the test proves.
            try { Assert.False(run.IsCompleted); }
            finally { disconnected.SetResult(); await run.WaitAsync(TimeSpan.FromSeconds(30)); }
        }
        await Connect(true);
        Assert.Equal("awaitingAnswer", Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
        await Connect(false);
        Assert.Equal("waiting", Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
        Assert.Equal(2, sent.Count);
    }

    // Owner flip (#6397 slice 7): production publishes the wait axis exactly when the relay advertises rosterWaitV1.
    [Fact]
    public void Production_publishes_the_wait_axis_only_with_the_relay_capability()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        var publication = program[program.IndexOf("fleetPublication.RunAsync(", StringComparison.Ordinal)..];
        publication = publication[..publication.IndexOf(")));", StringComparison.Ordinal)];
        Assert.Contains("relaySupportsWait: relay.Capabilities.Contains(RosterWait.RelayCapability),", publication);
    }
}
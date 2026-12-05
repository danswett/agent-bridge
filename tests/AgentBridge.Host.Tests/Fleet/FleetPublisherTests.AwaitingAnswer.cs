using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Xunit;

public sealed partial class FleetPublisherTests
{
    [Theory]
    [InlineData(SessionStatus.Working)]
    [InlineData(SessionStatus.Waiting)]
    [InlineData(SessionStatus.Idle)]
    public async Task A_pending_form_is_awaiting_answer_on_another_machines_roster_never_busy(SessionStatus status)
    {
        source.Sessions = [NewSession(1) with { Status = status, Question = Ask(QuestionKind.Form) }];
        var registry = new SessionRegistry(time);
        var publisher = new FleetPublisher(source, "publisher", time: time);
        Assert.True(await publisher.PublishAsync((record, _) =>
        {
            Assert.Null(registry.Put("account", "publisher", record));
            return Task.CompletedTask;
        }, relaySupportsAwaitingAnswer: true));

        var machine = Assert.Single(await new Roster(registry).ReadAsync(default));
        Assert.Equal("publisher", machine.Id);
        Assert.Equal("awaitingAnswer", Assert.Single(machine.Sessions).State);
        Assert.Equal(source.Sessions[0].Question!.AskedAt, Assert.Single(machine.Sessions).Since);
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
            try { Assert.False(run.IsCompleted); }
            finally { disconnected.SetResult(); await run.WaitAsync(TimeSpan.FromSeconds(5)); }
        }
        await Connect(true);
        Assert.Equal("awaitingAnswer", Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
        await Connect(false);
        Assert.Equal("waiting", Assert.Single(Published(sent[^1])).GetProperty("state").GetString());
        Assert.Equal(2, sent.Count);
    }
}

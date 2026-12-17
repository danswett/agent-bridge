using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class WorkingIntakeSelectorTests
{
    readonly FakeTimeProvider clock = new();
    readonly Session session = new()
    {
        Id = "11111111-1111-4111-8111-111111111111", Agent = AgentKind.Copilot,
        ProcessId = 123, Status = SessionStatus.Working,
        StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new(),
    };

    static string[] Rows(string text = "", string footer = "Interactive \u00B7 Working ctrl+c interrupt", int width = 96) =>
        [new('\u2500', width), "\u276F " + text, new('\u2500', width), footer, ""];

    WorkingIntakeObservation Observe() => new(session, new(123, DateTimeOffset.UnixEpoch),
        new(1, 0, 121), Rows(), clock.GetTimestamp(), false, false, false, true);

    [Fact]
    public void The_default_selector_is_inert_and_the_existing_queue_policy_still_waits()
    {
        var observed = Observe();
        Assert.Null(new WorkingIntakeSelector(clock).Select(observed).Candidate);
        Assert.Null(QueueSubmitPolicy.Select(AgentKind.Copilot, DeliveryTerminalKind.Unknown, false, true));
        Assert.False(SubmitGuard.ReadCopilot(observed.Rows!).Readings(session).Idle);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    [InlineData(2, 3)]
    public void Fresh_working_intake_does_not_wait_for_a_turn_or_background_work_to_end(int agents, int shells)
    {
        var selector = new WorkingIntakeSelector(clock, enabled: true);
        for (var pass = 0; pass < 2; pass++)
        {
            var observed = Observe() with
            {
                Session = session with { Activity = new() { Background = Background.Of(agents, shells) } },
            };
            var result = selector.Select(observed);
            Assert.Equal(new WorkingIntakeTarget(session.Id, observed.Process!, observed.ProviderVersion!), result.Candidate);
            Assert.Equal("copilotInbox", result.Reason);
            clock.Advance(TimeSpan.FromMinutes(30));
        }
    }

    [Fact]
    public void Background_only_wait_is_a_candidate_without_making_it_idle()
    {
        var result = new WorkingIntakeSelector(clock, true).Select(Observe() with
        {
            Rows = Rows(footer: "Interactive \u00B7 Waiting for background commands \u00B7 ctrl+c stop agents"),
        });
        Assert.NotNull(result.Candidate);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("own-partial")]
    [InlineData("slash")]
    [InlineData("bang")]
    [InlineData("shell")]
    [InlineData("vim")]
    [InlineData("narrow")]
    [InlineData("dialog")]
    [InlineData("ambiguous")]
    [InlineData("unreadable")]
    [InlineData("protected")]
    [InlineData("question")]
    [InlineData("delegate-question")]
    [InlineData("parked")]
    [InlineData("typing")]
    [InlineData("unknown-protection")]
    [InlineData("unstable-source")]
    public void Unsafe_or_unknown_input_never_becomes_a_candidate(string change)
    {
        var observed = Observe();
        observed = change switch
        {
            "draft" or "own-partial" => observed with { Rows = Rows("private partial") },
            "slash" => observed with { Rows = Rows("/command") },
            "bang" => observed with { Rows = Rows("!command") },
            "shell" => observed with { Rows = Rows(footer: "Shell \u00B7 Working ctrl+c interrupt") },
            "vim" => observed with { Rows = Rows(footer: "-- NORMAL -- \u00B7 Working ctrl+c interrupt") },
            "narrow" => observed with { Rows = Rows(width: 79) },
            "dialog" => observed with { Rows = [.. Rows(), "Enter to confirm folder trust"] },
            "ambiguous" => observed with { Rows = [.. Rows(), .. Rows()] },
            "unreadable" => observed with { Rows = null },
            "protected" => observed with { ProtectedInput = true },
            "question" or "delegate-question" => observed with
            {
                Session = session with { Question = new() { Id = "q", Kind = QuestionKind.Approval,
                    Message = "Approve?", AskedAt = DateTimeOffset.UnixEpoch, Agent = change == "delegate-question" ? "child" : null } },
            },
            "parked" => observed with { Parked = true },
            "typing" => observed with { Typing = true },
            "unknown-protection" => observed with { ProtectedInput = null },
            _ => observed with { SourceStable = null },
        };
        var decision = new WorkingIntakeSelector(clock, true).Select(observed);
        Assert.Null(decision.Candidate);
        Assert.DoesNotContain("private partial", decision.ToString());
    }

    [Fact]
    public void Old_or_future_observations_wait_but_a_new_read_can_select()
    {
        var selector = new WorkingIntakeSelector(clock, true);
        var observed = Observe();
        clock.Advance(TimeSpan.FromSeconds(3) + TimeSpan.FromTicks(1));
        Assert.Equal("screenUnreadable", selector.Select(observed).Reason);
        Assert.Null(selector.Select(Observe() with { ReadStarted = clock.GetTimestamp() + clock.TimestampFrequency }).Candidate);
        Assert.NotNull(selector.Select(Observe()).Candidate);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("version")]
    [InlineData("unknown-version")]
    [InlineData("idle")]
    [InlineData("idle-footer")]
    [InlineData("waiting")]
    [InlineData("ending")]
    [InlineData("pid")]
    [InlineData("start")]
    [InlineData("unknown-process")]
    [InlineData("session")]
    public void Unbound_providers_states_and_processes_are_not_intake_proof(string change)
    {
        var observed = Observe();
        observed = change switch
        {
            "provider" => observed with { Session = session with { Agent = AgentKind.Claude } },
            "version" => observed with { ProviderVersion = new(1, 0, 120) },
            "unknown-version" => observed with { ProviderVersion = null },
            "idle" => observed with { Session = session with { Status = SessionStatus.Idle } },
            "idle-footer" => observed with { Rows = Rows(footer: "Interactive \u00B7 / commands \u00B7 ? help") },
            "waiting" => observed with { Session = session with { Status = SessionStatus.Waiting } },
            "ending" => observed with { Session = session with { Status = SessionStatus.Ending } },
            "pid" => observed with { Process = new(124, DateTimeOffset.UnixEpoch) },
            "start" => observed with { Process = new(123, null) },
            "unknown-process" => observed with { Process = null },
            _ => observed with { Session = session with { Id = "" } },
        };
        Assert.Null(new WorkingIntakeSelector(clock, true).Select(observed).Candidate);
    }
}

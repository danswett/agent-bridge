using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class RulingDeadlinesTests
{
    const string Account = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Sender = "11111111-1111-4111-8111-111111111111";
    static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(1);
    static readonly SessionProcess Process = new(41, Start);
    static readonly RulingRoute Lead = new(new string('b', 32), "22222222-2222-4222-8222-222222222222", Process);
    static readonly RulingRoute Successor = new(new string('c', 32), "33333333-3333-4333-8333-333333333333", Process with { Id = 42 });
    static readonly RulingRoute Chief = new(new string('d', 32), "44444444-4444-4444-8444-444444444444", Process with { Id = 43 });
    static ReplyMarker Question() => new(Guid.NewGuid(), Account, Sender,
        new SessionProcess(41, Start), Lead.Machine, Lead.Session, Start);

    [Theory]
    [InlineData(14)]
    [InlineData(15)]
    public void An_answer_within_fifteen_minutes_has_latency_and_never_escalates(int minutes)
    {
        var time = new FakeTimeProvider(Start);
        var question = Question();
        var policy = new RulingDeadlines(time);
        time.Advance(TimeSpan.FromMinutes(minutes));
        var answered = time.GetUtcNow();
        time.Advance(TimeSpan.FromHours(1));
        var plan = policy.Evaluate(question, Lead, Chief, answered);
        Assert.Same(question, plan.Request);
        Assert.Equal(Start.AddMinutes(15), plan.DueAt);
        Assert.Equal(Lead, plan.Owner);
        Assert.Null(plan.Escalation);
        Assert.Equal(answered, plan.AnsweredAt);
        Assert.Equal(TimeSpan.FromMinutes(minutes), plan.AnswerLatency);
    }

    [Fact]
    public void An_unanswered_question_escalates_at_the_exact_deadline_without_restarting_its_clock()
    {
        var time = new FakeTimeProvider(Start);
        var question = Question();
        var policy = new RulingDeadlines(time);
        time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromTicks(1));
        Assert.Null(policy.Evaluate(question, Lead, Chief).Escalation);
        time.Advance(TimeSpan.FromTicks(1));
        var expired = policy.Evaluate(question, Lead, Chief);
        Assert.Equal(Chief, expired.Owner);
        Assert.Equal(new RulingEscalation(question.Correlation, Start.AddMinutes(15), Chief), expired.Escalation);
        Assert.Null(expired.AnsweredAt);
        Assert.Null(expired.AnswerLatency);
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(expired, policy.Evaluate(question, Lead, Chief));
    }

    [Fact]
    public void A_late_answer_retains_the_expiration_record_and_actual_answer_latency()
    {
        var time = new FakeTimeProvider(Start.AddMinutes(15));
        var question = Question();
        var policy = new RulingDeadlines(time);
        var expired = policy.Evaluate(question, Lead, Chief);
        time.Advance(TimeSpan.FromMinutes(2));
        var answered = policy.Evaluate(question, Lead, Chief, time.GetUtcNow());
        Assert.Equal(expired.Escalation, answered.Escalation);
        Assert.Equal(Chief, answered.Owner);
        Assert.Equal(Start.AddMinutes(17), answered.AnsweredAt);
        Assert.Equal(TimeSpan.FromMinutes(17), answered.AnswerLatency);
    }

    [Fact]
    public void A_verified_successor_route_keeps_the_original_question_identity_and_deadline()
    {
        var time = new FakeTimeProvider(Start.AddMinutes(10));
        var question = Question();
        var plan = new RulingDeadlines(time).Evaluate(question, Successor, Chief);
        Assert.Same(question, plan.Request);
        Assert.Equal(Lead.Session, plan.Request.Addressee);
        Assert.Equal(Successor, plan.Owner);
        Assert.Equal(Start.AddMinutes(15), plan.DueAt);
        Assert.Null(plan.Escalation);
    }

    [Fact]
    public void Planning_over_the_shared_marker_store_never_clears_or_replaces_its_request()
    {
        using var fixture = new Fixture();
        using var store = new ReplyExpectations(fixture.Root, fixture.Time);
        var question = store.Expect(Account, Sender, Process, Lead.Machine, Lead.Session);
        fixture.Time.Advance(TimeSpan.FromMinutes(16));
        var plan = new RulingDeadlines(fixture.Time).Evaluate(Assert.Single(store.All()), Successor, Chief);
        Assert.Equal(question.Correlation, plan.Escalation!.Question);
        Assert.Equal(question, Assert.Single(store.All()));
        Assert.True(store.HasOutstanding(Account, Sender, Process));
    }

    [Theory]
    [InlineData("question")]
    [InlineData("future-start")]
    [InlineData("past-answer")]
    [InlineData("future-answer")]
    [InlineData("lead")]
    [InlineData("chief")]
    [InlineData("unknown-process")]
    [InlineData("unknown-start")]
    [InlineData("epoch-process")]
    [InlineData("epoch")]
    [InlineData("overflow")]
    public void Incomplete_routes_and_invalid_evidence_refuse_a_plan(string invalid)
    {
        var time = new FakeTimeProvider(Start.AddMinutes(5));
        var question = Question();
        if (invalid == "question") { question = question with { Correlation = Guid.Empty }; }
        if (invalid == "future-start") { question = question with { At = Start.AddMinutes(6) }; }
        if (invalid == "epoch") { question = question with { At = DateTimeOffset.UnixEpoch }; }
        if (invalid == "overflow") { time.SetUtcNow(DateTimeOffset.MaxValue); question = question with { At = DateTimeOffset.MaxValue }; }
        DateTimeOffset? answer = invalid switch
        {
            "past-answer" => Start.AddTicks(-1),
            "future-answer" => time.GetUtcNow().AddTicks(1),
            _ => null,
        };
        var lead = invalid == "lead" ? Lead with { Session = "agent_bridge_2222222222224222" } : Lead;
        if (invalid == "unknown-process") { lead = Lead with { Incarnation = Process with { Id = 0 } }; }
        if (invalid == "unknown-start") { lead = Lead with { Incarnation = Process with { StartedAt = null } }; }
        if (invalid == "epoch-process") { lead = Lead with { Incarnation = Process with { StartedAt = DateTimeOffset.UnixEpoch } }; }
        var chief = invalid == "chief" ? Chief with { Machine = "" } : Chief;
        Assert.Throws<ArgumentException>(() => new RulingDeadlines(time).Evaluate(question, lead, chief, answer));
    }
}

using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #1003 C1: a Claude permission prompt the broker holds is listed as an approval question, and only a person's device through the relay settles it.
public sealed class ClaudeApprovalQuestionsTests
{
    const string Session = "88888888-8888-4888-8888-888888888888";
    static readonly string Person = "person:" + new string('a', 32);
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    readonly List<string> changed = [];
    readonly ClaudeApprovalQuestions questions;

    public ClaudeApprovalQuestionsTests() => questions = new(new ClaudeApprovalBroker(time), time) { Changed = s => { lock (changed) { changed.Add(s); } } };

    Task<string?> Hold(string shown, string request = "r-1")
    {
        var (text, marks) = ShownText.RevealMarked(shown, rightToLeft: true);
        return questions.Register(Session, request, text, marks)!;
    }

    static AnswerRequest Answer(string question, string decision, string session = Session) => new()
    {
        Id = session,
        Question = question,
        Request = Guid.NewGuid().ToString(),
        Fields = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement(decision) },
    };

    [Fact]
    public void A_held_prompt_is_listed_as_an_approval_whose_message_is_the_text_shown()
    {
        _ = Hold("Bash: git push");
        var question = questions.For(Session.ToUpperInvariant());
        Assert.NotNull(question);
        Assert.Equal(QuestionKind.Approval, question!.Kind);
        Assert.Equal("Bash: git push", question.Message);
        Assert.StartsWith(ClaudeApprovalQuestions.IdPrefix, question.Id);
        Assert.Null(question.AnswerAtMachine);
        Assert.Equal([Session], changed);
        Assert.Null(questions.For("99999999-9999-4999-8999-999999999999"));
    }

    [Theory]
    [InlineData("approve", "allow")]
    [InlineData("deny", "deny")]
    public async Task A_relay_persons_answer_settles_the_prompt_and_it_is_no_longer_listed(string decision, string verdict)
    {
        var wait = Hold("Bash: git push");
        var id = questions.For(Session)!.Id;
        Assert.Equal(AnswerOutcome.Delivered, questions.Answer(Person, Answer(id, decision), null)!.Outcome);
        Assert.Equal(verdict, await wait);
        Assert.Null(questions.For(Session));
        await HostWait.UntilAsync(() => { lock (changed) { return changed.Count == 2; } }, "the settled prompt to be said changed");
        Assert.Equal(AnswerOutcome.Stale, questions.Answer(Person, Answer(id, decision), null)!.Outcome);
    }

    [Theory]
    [InlineData("person:local")]
    [InlineData("agent:x")]
    [InlineData("")]
    public void An_answer_from_anything_but_a_relay_person_is_refused_and_the_prompt_keeps_waiting(string principal)
    {
        var wait = Hold("Bash: git push");
        var id = questions.For(Session)!.Id;
        var result = questions.Answer(principal, Answer(id, "approve"), null)!;
        Assert.Equal((AnswerOutcome.Refused, AnswerService.AnswerRequiresPerson), (result.Outcome, result.Reason));
        Assert.False(wait.IsCompleted);
        Assert.Equal(id, questions.For(Session)!.Id);
    }

    [Fact]
    public void Another_question_is_left_to_the_answer_service_and_a_wrong_session_or_decision_settles_nothing()
    {
        var wait = Hold("Bash: git push");
        var id = questions.For(Session)!.Id;
        Assert.Null(questions.Answer(Person, Answer("q1", "approve"), null));
        Assert.Equal(AnswerOutcome.Stale, questions.Answer(Person, Answer(id, "approve", "99999999-9999-4999-8999-999999999999"), null)!.Outcome);
        Assert.Equal(AnswerOutcome.Refused, questions.Answer(Person, Answer(id, "always"), null)!.Outcome);
        Assert.Equal(AnswerOutcome.Stale, questions.Answer(Person, Answer(ClaudeApprovalQuestions.IdPrefix + new string('0', 32), "approve"), null)!.Outcome);
        Assert.False(wait.IsCompleted);
    }

    [Fact]
    public async Task A_prompt_asked_again_gets_a_new_id_so_an_answer_to_the_one_shown_before_is_stale()
    {
        var first = Hold("Bash: git push");
        var old = questions.For(Session)!.Id;
        questions.Withdraw(Session);
        Assert.Null(await first);
        Assert.Null(questions.For(Session));
        _ = Hold("Bash: git push --force");
        var current = questions.For(Session)!;
        Assert.NotEqual(old, current.Id);
        Assert.Equal(AnswerOutcome.Stale, questions.Answer(Person, Answer(old, "approve"), null)!.Outcome);
        Assert.Equal("Bash: git push --force", current.Message);
    }

    [Fact]
    public async Task A_prompt_with_escapes_is_approved_only_with_a_confirmation_but_denied_without_one()
    {
        var wait = Hold("Bash: rm \u202Etxt.exe");
        var question = questions.For(Session)!;
        Assert.NotNull(question.Escaped);
        var refused = questions.Answer(Person, Answer(question.Id, "approve"), null)!;
        Assert.Equal(AnswerOutcome.Refused, refused.Outcome);
        Assert.False(wait.IsCompleted);
        Assert.Equal(AnswerOutcome.Delivered, questions.Answer(Person, Answer(question.Id, "deny"), null)!.Outcome);
        Assert.Equal("deny", await wait);
    }

    // Q12 P1: an answer that found the old registration and then, before it settles, sees that registration end and an identical prompt (same
    // request, same text, so the same digest) take its place must not settle the replacement: nobody answered the new question's id.
    [Fact]
    public async Task An_answer_to_a_registration_replaced_by_an_identical_one_before_it_settles_is_stale_and_settles_nothing()
    {
        var first = Hold("Bash: rm \u202Etxt.exe");
        var old = questions.For(Session)!;
        Task<string?>? second = null;
        var replace = new Replacing(() => { questions.Withdraw(Session); second = Hold("Bash: rm \u202Etxt.exe"); });

        var result = questions.Answer(Person, Answer(old.Id, "approve"), replace)!;

        Assert.Equal(AnswerOutcome.Stale, result.Outcome);
        Assert.Null(await first);
        Assert.NotNull(second);
        Assert.False(second!.IsCompleted);
        await HostWait.UntilAsync(() => questions.For(Session) is { } now && now.Id != old.Id, "the replacement to be listed under its own id");
    }

    sealed class Replacing(Action between) : IEscapedConfirmation
    {
        public string? Check(Question question) { between(); return null; }
    }

    [Fact]
    public async Task No_answer_by_the_deadline_never_allows_and_the_prompt_is_no_longer_listed()
    {
        var wait = Hold("Bash: git push");
        time.Advance(TimeSpan.FromSeconds(101));
        Assert.Null(await wait);
        Assert.Null(questions.For(Session));
    }
}

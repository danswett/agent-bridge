using System.Text;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Protocol;
using Xunit;

// #6398 Eng ruling A: AnsweredAt is this execution's latest model answer, read alike by the full parse and the skim.
public class CopilotAnsweredAtTests
{
    static readonly object RateLimited = new { errorType = "query", message = "Rate limited.", statusCode = 429 };

    static SessionState Read(bool skim, params string[] lines)
    {
        var state = new SessionState();
        var parser = new CopilotParser(state, TimeProvider.System);
        foreach (var line in lines)
        {
            var bytes = Encoding.UTF8.GetBytes(line);
            if (skim) { parser.Skim(bytes); } else { parser.Parse(bytes); }
        }
        return state;
    }

    // A main-agent tool request naming a delegate carries an agentId in its arguments; the skim still reads it while an
    // error is unanswered, so recovery does not depend on which path read the line.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_main_agent_request_naming_a_delegate_answers_an_error_on_either_path(bool skim)
    {
        var state = Read(skim, Copilot.User("Go", 1), Copilot.TurnStart(2), Copilot.Event("session.error", RateLimited, 3),
            Copilot.Event("assistant.message", new { messageId = "m10", content = "", toolRequests = new[]
                { new { toolCallId = "call-1", name = "read_agent", arguments = new { agentId = "helper" } } } }, 10));
        Assert.Equal(Fixture.T0.AddSeconds(3), state.FailedAt);
        Assert.Equal(Fixture.T0.AddSeconds(10), state.AnsweredAt);
    }

    // A resume is a new process: an earlier execution's answer (even one dated later, after a clock step) never recovers it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_resume_forgets_the_earlier_executions_answer(bool skim)
    {
        var state = Read(skim, Copilot.User("Go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 30),
            Copilot.Event("session.resume", new { selectedModel = "gpt-6.1-sol" }, 20));
        Assert.Null(state.AnsweredAt);
        Assert.Null(state.FailedAt);
    }
}

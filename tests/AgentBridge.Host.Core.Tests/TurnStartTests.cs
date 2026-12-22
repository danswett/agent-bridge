using System.Text;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Host.Core.Transcripts;
using Xunit;

// Roster cut 14 (#5728): a turn's start is the time of the record that started it, read live or skimmed, and is unknown
// wherever its id is (a skipped stretch, an unreadable boundary).
public sealed class TurnStartTests
{
    [Theory]
    [InlineData("copilot", false)]
    [InlineData("copilot", true)]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    public void A_turn_starts_at_its_own_records_time_and_is_unknown_with_its_id(string agent, bool skim)
    {
        var state = new SessionState();
        TranscriptParser parser = agent == "copilot" ? new CopilotParser(state, TimeProvider.System) : new ClaudeParser(state, TimeProvider.System);
        void Read(string line)
        {
            if (skim) { parser.Skim(Encoding.UTF8.GetBytes(line)); }
            else { parser.Parse(Encoding.UTF8.GetBytes(line)); }
        }
        string User(string text, int s) => agent == "copilot" ? Copilot.User(text, s) : Claude.User(text, s);

        Read(User("First question.", 1));
        var first = state.TurnId;
        Assert.Equal(Fixture.T0.AddSeconds(1), state.TurnStartedAt);
        Read(User("Second question.", 10));
        Assert.NotEqual(first, state.TurnId);
        Assert.NotNull(state.TurnId);
        Assert.Equal(Fixture.T0.AddSeconds(10), state.TurnStartedAt);

        ((ILineSink)parser).Skipped();
        Assert.Null(state.TurnId);
        Assert.Null(state.TurnStartedAt);
        Read(User("Third question.", 20));
        Assert.Equal(Fixture.T0.AddSeconds(20), state.TurnStartedAt);
        ((ILineSink)parser).Dropped(Encoding.UTF8.GetBytes(User("Cut off", 30)[..120]));
        Assert.Null(state.TurnStartedAt);
    }

    // 7HgTW4 on #8643: a skimmed turn start still bounds the questions before it. 7Hg3ib/7HhaMI: a dropped record may be a question.
    [Fact]
    public void Questions_are_known_from_a_skimmed_turn_start_and_unknown_after_a_dropped_record()
    {
        var parser = new CopilotParser(new SessionState(), TimeProvider.System);
        ((ILineSink)parser).Skipped();
        Assert.False(parser.QuestionsKnown);
        parser.Skim(Encoding.UTF8.GetBytes(Copilot.User("Carry on", 1)));
        Assert.True(parser.QuestionsKnown);
        parser.Parse(Encoding.UTF8.GetBytes(Copilot.Assistant("Working", 2)));
        Assert.True(parser.QuestionsKnown);

        ((ILineSink)parser).Dropped(Encoding.UTF8.GetBytes(Copilot.ToolStart("q1", "ask_user", new { message = "?" }, 3)[..60]));
        Assert.False(parser.QuestionsKnown);
        parser.Parse(Encoding.UTF8.GetBytes(Copilot.User("Next", 4)));
        Assert.True(parser.QuestionsKnown);
    }
}

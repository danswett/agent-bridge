using AgentBridge.Protocol;
using Xunit;

public class QuestionFetchTests
{
    static QuestionRequest Fetch(string id = "s1", string question = "q1") => new() { Id = id, Question = question };

    [Fact]
    public void Ids_are_bounded_in_UTF8_bytes_as_documented()
    {
        // #1010 review: 64 and 256 bytes, not UTF-16 characters, so two-byte ids are held to half as many.
        Assert.Null(QuestionProtocol.Check(Fetch()));
        Assert.Null(QuestionProtocol.Check(Fetch(id: new string('x', HistoryLimits.MaxIdBytes), question: new string('x', QuestionProtocol.MaxQuestionId))));
        Assert.NotNull(QuestionProtocol.Check(Fetch(id: new string('\u00E9', HistoryLimits.MaxIdBytes / 2 + 1))));
        Assert.NotNull(QuestionProtocol.Check(Fetch(question: new string('\u00E9', QuestionProtocol.MaxQuestionId / 2 + 1))));
        Assert.NotNull(QuestionProtocol.Check(Fetch(question: " ")));
    }
}
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using Xunit;

// question.input: an approval's call as written. Sensitive: never printed, only for the person's own surfaces.
public class QuestionInputTests
{
    const string Secret = "curl -H 'Authorization: Bearer secret-token-6c1' https://example.test";
    static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;

    static Question Approval(string message = "Run a command?") => new()
    { Id = "q1", Kind = QuestionKind.Approval, Message = message, AskedAt = T0, Input = Secret };

    static Session Waiting(Question q) => new()
    {
        Id = "s1", Agent = AgentKind.Claude, Status = SessionStatus.Waiting, StatusSince = T0, UpdatedAt = T0, Activity = new(), Question = q,
    };

    [Fact]
    public void Input_round_trips_and_is_strict()
    {
        var json = JsonSerializer.SerializeToNode(Waiting(Approval()), ProtocolJson.Options)!.AsObject();
        Assert.Equal(Secret, json["question"]!["input"]!.GetValue<string>());
        Assert.Equal(Secret, Received.Read<Session>(JsonSerializer.SerializeToElement(json)).Question!.Input);
        // Read as absent, an approval would be offered without the call it runs.
        json["question"]!["input"] = 5;
        Assert.Null(Received.Read<Session>(JsonSerializer.SerializeToElement(json)).Question);
    }

    [Fact]
    public void Printing_never_shows_input()
    {
        var session = Waiting(Approval());
        Assert.DoesNotContain("secret-token-6c1", session.Question!.ToString());
        Assert.DoesNotContain("secret-token-6c1", session.ToString());
        Assert.Contains("[sensitive, ", session.Question.ToString());
    }

    [Fact]
    public void Others_get_the_question_without_input()
    {
        var notice = new HistoryTurn { Id = "t1", At = T0, Parts = [new() { Id = "p1", Kind = HistoryPartKind.Question, At = T0, Question = Approval() }] };
        var session = Waiting(Approval()) with { Activity = new() { Notice = notice } };
        var stripped = SensitiveFields.ForOthers(session);
        var sent = JsonSerializer.Serialize(SensitiveFields.ForOthers(new SessionList([session], 1)), ProtocolJson.Options);
        Assert.DoesNotContain("secret-token-6c1", JsonSerializer.Serialize(stripped, ProtocolJson.Options));
        Assert.DoesNotContain("secret-token-6c1", sent);
        Assert.Equal("Run a command?", stripped.Question!.Message);
        Assert.Null(SensitiveFields.ForOthers(notice).Parts[0].Question!.Input);
        var plain = Waiting(Approval() with { Input = null });
        Assert.Same(plain, SensitiveFields.ForOthers(plain));
    }

    [Fact]
    public void A_cut_approval_loses_its_input_and_is_truncated()
    {
        var fit = SessionBudget.Fit(Waiting(Approval(new string('m', 60 * 1024))));
        Assert.Null(fit.Question!.Input);
        Assert.True(fit.Question.Truncated);
        Assert.True(ProtocolJson.ByteCount(fit) <= SessionBudget.MaxSessionBytes);
    }

    [Fact]
    public void Only_question_input_is_sensitive()
    {
        var marked = typeof(Session).Assembly.GetTypes().SelectMany(t => t.GetProperties())
            .Where(p => p.IsDefined(typeof(SensitiveAttribute), false)).Select(p => $"{p.DeclaringType!.Name}.{p.Name}");
        // A new one needs SensitiveFields to strip it and its record's ToString to leave it out.
        Assert.Equal(["Question.Input"], marked);
    }
}

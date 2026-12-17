using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_unanswered_question_survives_an_immediate_automatic_update_and_can_still_be_answered(bool previouslyRefused)
    {
        const string id = "a61dbdce-4202-492b-a9c5-723b7103ee03";
        const string sibling = "a61dbdce-4202-492b-a9c5-723b7103ee04";
        const string question = "24b6a3d8-a473-4583-aee2-6175cf554207";
        var home = Path.Combine(app, "copilot");
        var inspector = new QuestionProcesses();
        var options = new SessionSourceOptions
        {
            CopilotHome = home,
            ClaudeHome = Path.Combine(app, "claude"),
            CodexHome = Path.Combine(app, "codex"),
            ClaudeRegistrationRoots = [],
            CodexRegistrationRoots = [],
            UsageProbeRoots = [],
            UseFileSystemWatcher = false,
            NotRespondingAfter = TimeSpan.MaxValue,
        };
        string Event(string type, object data) => JsonSerializer.Serialize(new
        {
            id = Guid.NewGuid().ToString(),
            type,
            timestamp = Make.T0,
            data,
        });
        foreach (var sessionId in new[] { id, sibling })
        {
            var folder = Path.Combine(home, "session-state", sessionId);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "workspace.yaml"), $"id: {sessionId}\ncwd: {app}\nname: Update fixture\n");
            File.WriteAllText(Path.Combine(folder, sessionId == id ? "inuse.1234.lock" : "inuse.1235.lock"), "");
            File.WriteAllText(Path.Combine(folder, "events.jsonl"), Event("user.message", new { content = "Ask before continuing" }) + "\n"
                + Event("tool.execution_start", new
                {
                    toolCallId = question,
                    toolName = "ask_user",
                    arguments = new { message = "Which setting?", requestedSchema = new { properties = new { setting = new { type = "string" } } } },
                }) + "\n");
        }
        var transcript = Path.Combine(home, "session-state", id, "events.jsonl");
        var unanswered = File.ReadAllText(transcript);
        Session original;
        await using (var before = new SessionSource(options, inspector, time))
        {
            await before.RefreshAsync();
            original = Assert.IsType<Session>(before.Get(id));
            Assert.Equal(SessionStatus.Waiting, original.Status);
            Assert.NotNull(original.Question);
            InstallBetweenTurns();
            await StartAsync(null, original, Assert.IsType<Session>(before.Get(sibling)));
        }
        if (previouslyRefused)
        {
            others = "another profile is running";
            await auto.TickAsync();
            Assert.False(updater.Applied);
            Assert.Empty(host.Sent(HostOps.Stop));
            others = null;
        }
        host.StopsWhenAsked(_ =>
        {
            Assert.Equal(question, connection.Sessions.Get(id)?.Question?.Id);
            Assert.Equal(question, connection.Sessions.Get(sibling)?.Question?.Id);
        });
        var began = time.GetUtcNow();

        await auto.TickAsync();

        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal(began, time.GetUtcNow());
        Assert.Equal(unanswered, File.ReadAllText(transcript));
        await using var after = new SessionSource(options, inspector, time);
        await after.RefreshAsync();
        var adopted = Assert.IsType<Session>(after.Get(id));
        Assert.Equal((original.Id, original.ProcessId, original.StartedAt, original.Status),
            (adopted.Id, adopted.ProcessId, adopted.StartedAt, adopted.Status));
        Assert.Equal(JsonSerializer.Serialize(original.Question, ProtocolJson.Options),
            JsonSerializer.Serialize(adopted.Question, ProtocolJson.Options));
        lock (host.Sessions)
        {
            host.Sessions.Clear();
            host.Sessions.Add(adopted);
            host.Sessions.Add(Assert.IsType<Session>(after.Get(sibling)));
        }
        host.Instance = "updated-question-host";
        host.Status = host.Status with { Version = "0.2.0" };
        host.Start();
        await Wait.UntilAsync(() => connection.Status?.Version == "0.2.0" && connection.Sessions.Complete
            && connection.Sessions.Get(id)?.Question?.Id == question, "the unanswered question re-adopted", FakeHost.Patience);
        var restored = connection.Sessions.Get(id)!;
        Assert.Equal(JsonSerializer.Serialize(original.Question, ProtocolJson.Options),
            JsonSerializer.Serialize(restored.Question, ProtocolJson.Options));
        Assert.True(QuestionViewModel.Answerability(restored.Question!, connection.Capabilities, restored.Agent).Ok);
        host.OnAsync(Ops.SessionAnswer, async data =>
        {
            var answer = data.Deserialize<AnswerRequest>(ProtocolJson.Options)!;
            Assert.Equal((id, question, "chosen"), (answer.Id, answer.Question, answer.Fields!["setting"].GetString()));
            File.AppendAllText(transcript, Event("tool.execution_complete", new { toolCallId = question, success = true }) + "\n");
            await after.RefreshAsync();
            Assert.Null(after.Get(id)!.Question);
            Assert.NotNull(after.Get(sibling)!.Question);
            return new AnswerResult(AnswerOutcome.Delivered);
        });

        var result = await connection.CallAsync<AnswerResult>(Ops.SessionAnswer, new AnswerRequest
        {
            Id = restored.Id,
            Question = restored.Question!.Id,
            Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, JsonElement> { ["setting"] = JsonSerializer.SerializeToElement("chosen") },
        });

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Single(host.Sent(Ops.SessionAnswer));
    }

    sealed class QuestionProcesses : IProcessInspector
    {
        public IReadOnlyList<AgentProcess> GetAgentProcesses(AgentKind agent) =>
            agent == AgentKind.Copilot
                ? [new(1234, Make.T0.AddHours(-1), "copilot"), new(1235, Make.T0.AddHours(-1), "copilot")] : [];
    }
}

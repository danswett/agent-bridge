using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// #8288 row 16 (inbox-contract §11.4a): a headless session's history is its keeper's transcript; any other session's is its own.
public sealed class HeadlessHistoryTests
{
    const string Typed = "88888888-8888-4888-8888-888888888881";
    const string Headless = "88888888-8888-4888-8888-888888888882";

    [Fact]
    public async Task Session_history_serves_a_headless_sessions_kept_transcript_and_any_other_session_its_own()
    {
        using var fixture = new Fixture();
        Fixture.Append(fixture.CopilotSession(Typed, 100), Copilot.User("typed", 1), Copilot.Assistant("done", 2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var asked = new List<(string, string?, int)>();
        var kept = new HistoryResult { Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = "kept" } }] };
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0"))
        {
            HeadlessHistory = (id, before, limit) => { asked.Add((id, before, limit)); return id == Headless ? kept : null; },
        };
        async Task<HistoryResult> Read(string id, string? before) => (HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op,
            JsonSerializer.SerializeToElement(new { id, before, limit = 7 }, ProtocolJson.Options)))!;

        Assert.Equal("kept", (await Read(Headless, "c")).Turns!.Single().Prompt!.Text);
        Assert.Equal("typed", (await Read(Typed, null)).Turns!.Single().Prompt!.Text);
        Assert.Equal([(Headless, "c", 7), (Typed, null, 7)], asked);
    }
}
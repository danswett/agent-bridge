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
        Listed(fixture, Headless, 101);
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

    // #8316 review: a reader that is not the person gets a headless page redacted as a typed session's is.
    [Fact]
    public async Task A_headless_page_is_redacted_for_a_reader_that_is_not_the_person()
    {
        using var fixture = new Fixture();
        Listed(fixture, Headless, 101);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var question = new Question { Id = "q1", Kind = QuestionKind.Approval, Message = "run it?", AskedAt = DateTimeOffset.UnixEpoch, Input = "secret" };
        var kept = new HistoryResult
        {
            Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Parts = [new HistoryPart { Id = "q", Kind = HistoryPartKind.Question, At = DateTimeOffset.UnixEpoch, Question = question }] }],
        };
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => kept };
        var page = (HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op, JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options)))!;
        Assert.Null(page.Turns!.Single().Parts.Single().Question!.Input);
    }

    // #8316 review: a session discovery no longer lists is missing, as session.get says, though its keeper kept a transcript.
    [Fact]
    public async Task A_session_no_longer_listed_is_missing_though_its_keeper_kept_a_transcript()
    {
        using var fixture = new Fixture();
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var asked = 0;
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => { asked++; return Kept(); } };
        var page = (HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op, JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options)))!;
        Assert.True(page.Missing);
        Assert.Null(page.Turns);
        Assert.Equal(0, asked);
    }

    // #8316 review: the keeper's transcript is read off the relay's dispatcher, which serves every peer's frames.
    [Fact]
    public async Task The_kept_transcript_is_read_off_the_callers_thread()
    {
        using var fixture = new Fixture();
        Listed(fixture, Headless, 101);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        using var reading = new ManualResetEventSlim();
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0"))
        {
            HeadlessHistory = (_, _, _) => { reading.Wait(TimeSpan.FromSeconds(5)); return Kept(); },
        };
        var pending = service.HandleAsync(null!, HistoryProtocol.Op, JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options));
        Assert.False(pending.IsCompleted);
        reading.Set();
        Assert.Equal("kept", ((HistoryResult)(await pending.WaitAsync(TimeSpan.FromSeconds(10)))!).Turns!.Single().Prompt!.Text);
    }

    static void Listed(Fixture fixture, string id, int pid)
    {
        Fixture.Append(fixture.CopilotSession(id, pid), Copilot.User("own", 1), Copilot.TurnEnd(2));
        fixture.Processes.Run(AgentKind.Copilot, pid);
    }

    static HistoryResult Kept() => new() { Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = "kept" } }] };
}
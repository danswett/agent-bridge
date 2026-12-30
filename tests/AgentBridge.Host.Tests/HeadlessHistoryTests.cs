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

    // #10386: the keeper names a turn apart from activity.turn, so the newest page's last turn says activity's id when it is activity's prompt.
    [Fact]
    public async Task The_newest_pages_last_turn_says_activitys_id_when_it_has_activitys_prompt()
    {
        using var fixture = new Fixture();
        Listed(fixture, Headless, 101);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var live = source.Get(Headless)!.Activity.Turn;
        Assert.NotNull(live);
        HistoryTurn Turn(string id, string text, bool? cut = null) => new() { Id = id, Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = text, Truncated = cut } };
        var kept = new HistoryResult();
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => kept };
        async Task<string> Read(string? before = null) => string.Join(",", ((HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op,
            JsonSerializer.SerializeToElement(new { id = Headless, before }, ProtocolJson.Options)))!).Turns!.Select(t => t.LiveId ?? "-"));

        kept = new() { Turns = [Turn("k1", "own"), Turn("k2", "own\r\n")] };
        Assert.Equal($"-,{live}", await Read());
        Assert.Equal("-,-", await Read("k3"));
        kept = new() { Turns = [Turn("k1", "ow", cut: true)] };
        Assert.Equal(live, await Read());
        kept = new() { Turns = [Turn("k1", "own"), Turn("k2", "other")] };
        Assert.Equal("-,-", await Read());
        kept = new() { Turns = [Turn("k1", "ow")] };
        Assert.Equal("-", await Read());
    }

    // Q35 (#10719): activity's prompt is the start of the keeper's only when the host cut it, not when it is whole and merely long.
    [Fact]
    public async Task A_whole_long_prompt_is_not_the_start_of_a_longer_kept_one()
    {
        using var fixture = new Fixture();
        var whole = new string('a', Limits.UserMessage - 4);
        Listed(fixture, Headless, 101, whole);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var live = source.Get(Headless)!.Activity.Turn;
        HistoryTurn Turn(string text) => new() { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = text } };
        var kept = new HistoryResult();
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => kept };
        async Task<string?> Read() => ((HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op,
            JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options)))!).Turns![0].LiveId;

        kept = new() { Turns = [Turn(whole + "b")] };
        Assert.Null(await Read());
        kept = new() { Turns = [Turn(whole)] };
        Assert.Equal(live, await Read());
    }

    [Fact]
    public async Task A_prompt_the_host_cut_is_the_start_of_the_kept_one()
    {
        using var fixture = new Fixture();
        var full = new string('a', Limits.UserMessage) + "tail";
        Listed(fixture, Headless, 101, full);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var live = source.Get(Headless)!.Activity.Turn;
        Assert.NotEqual(full, source.Get(Headless)!.Activity.UserMessage);
        var kept = new HistoryResult { Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = full } }] };
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => kept };
        var page = (HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op, JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options)))!;
        Assert.Equal(live, page.Turns![0].LiveId);
    }

    static void Listed(Fixture fixture, string id, int pid, string said = "own")
    {
        Fixture.Append(fixture.CopilotSession(id, pid), Copilot.User(said, 1), Copilot.TurnEnd(2));
        fixture.Processes.Run(AgentKind.Copilot, pid);
    }

    static HistoryResult Kept() => new() { Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = "kept" } }] };
}
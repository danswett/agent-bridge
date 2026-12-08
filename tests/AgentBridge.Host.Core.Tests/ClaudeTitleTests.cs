using AgentBridge.Protocol;
using Xunit;

// A Claude session's title: its set name (a custom-title record) over Claude's own ai-title
// over the first message, as the resume list orders them (ResumableStore).
public sealed class ClaudeTitleTests
{
    const string Id = "6f1c2f4e-1111-4222-8333-944455556666";

    static string Renamed(string title) => $$"""{"type":"custom-title","customTitle":"{{title}}","sessionId":"x"}""";
    static string AiTitle(string title) => $$"""{"type":"ai-title","aiTitle":"{{title}}","sessionId":"x"}""";

    static async Task<Session> Read(Fixture f, long tailBytes, params string[] lines)
    {
        var path = f.ClaudeTranscript(Id);
        f.ClaudeRegistration(Id, 900, path);
        f.Processes.Run(AgentKind.Claude, 900);
        Fixture.Append(path, lines);
        await using var source = f.Source(tailBytes);
        await source.RefreshAsync();
        return source.Get(Id)!;
    }

    [Fact]
    public async Task A_rename_beats_an_ai_title_written_before_or_after_it()
    {
        using var f = new Fixture();
        var path = f.ClaudeTranscript(Id);
        f.ClaudeRegistration(Id, 900, path);
        f.Processes.Run(AgentKind.Claude, 900);
        await using var source = f.Source();
        async Task<string?> After(string line)
        {
            Fixture.Append(path, line);
            await source.RefreshAsync();
            return source.Get(Id)!.Title;
        }

        Assert.Equal("first words", await After(Claude.User("first words", 1)));
        Assert.Equal("Claude's own", await After(AiTitle("Claude's own")));
        Assert.Equal("My name", await After(Renamed("My name")));
        Assert.Equal("My name", await After(AiTitle("Claude's next")));
        Assert.Equal("My second name", await After(Renamed("My second name")));
    }

    [Fact]
    public async Task An_ai_title_alone_still_names_the_session()
    {
        using var f = new Fixture();

        var s = await Read(f, 1024 * 1024, Claude.User("first words", 1), AiTitle("Claude's own"));

        Assert.Equal("Claude's own", s.Title);
    }

    [Theory]
    [InlineData("""{"type":"custom-title","customTitle":""}""")]
    [InlineData("""{"type":"custom-title","customTitle":"   "}""")]
    [InlineData("""{"type":"custom-title","customTitle":null}""")]
    [InlineData("""{"type":"custom-title"}""")]
    [InlineData("""{"type":"custom-title","customTitle":"​⁠"}""")]
    [InlineData("""{"type":"custom-title","customTitle":" ㅤ "}""")]
    [InlineData("""{"type":"custom-title","customTitle":"\u0001"}""")]
    public async Task A_blank_rename_is_ignored(string blank)
    {
        using var alone = new Fixture();
        using var after = new Fixture();

        var never = await Read(alone, 1024 * 1024, Claude.User("first words", 1), AiTitle("Claude's own"), blank);
        var kept = await Read(after, 1024 * 1024, Claude.User("first words", 1), Renamed("My name"), blank, AiTitle("Claude's own"));

        Assert.Equal("Claude's own", never.Title);
        Assert.Equal("My name", kept.Title);
    }

    // The rename lies before the parsed window, where only the skim sees it.
    [Fact]
    public async Task A_rename_before_the_parsed_window_is_found_by_the_skim()
    {
        using var f = new Fixture();
        var filler = Claude.Assistant(2, "end_turn", Claude.Text(new string('x', 4000)));

        var s = await Read(f, 1024, Claude.User("first words", 1), Renamed("My name"), filler, AiTitle("Claude's own"));

        Assert.Equal("My name", s.Title);
    }

    // A transcript rewritten under the host is reset and read again from its start: the rename is
    // found again, and one the new file does not hold is not carried over.
    [Fact]
    public async Task A_rename_survives_a_reset_and_reread_and_is_not_carried_past_one_that_drops_it()
    {
        using var f = new Fixture();
        var path = f.ClaudeTranscript(Id);
        f.ClaudeRegistration(Id, 900, path);
        f.Processes.Run(AgentKind.Claude, 900);
        await using var source = f.Source();
        async Task<Session> Rewritten(params string[] lines)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Concat(lines.Select(l => l + "\n")));
            await source.RefreshAsync();
            return source.Get(Id)!;
        }
        var padding = Claude.Assistant(2, "end_turn", Claude.Text(new string('x', 4000)));
        Assert.Equal("My name", (await Rewritten(Claude.User("first words", 1), Renamed("My name"), padding, padding)).Title);

        var reread = await Rewritten(Claude.User("reread words", 3), Renamed("My name"), AiTitle("Claude's own"));
        Assert.Equal("reread words", reread.Activity.UserMessage);
        Assert.Equal("My name", reread.Title);

        Assert.Equal("Claude's own", (await Rewritten(Claude.User("w", 4), AiTitle("Claude's own"))).Title);
    }
}

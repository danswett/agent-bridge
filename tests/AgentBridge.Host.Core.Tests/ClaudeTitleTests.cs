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

    // Owner P0 (Dec 13 19:05): the title a person gave a session (NamedTitle, host-only) is what the fleet roster publishes; a
    // title the agent made up is never it.
    [Fact]
    public async Task Only_a_title_a_person_gave_the_session_is_its_named_title()
    {
        using var f = new Fixture();
        Assert.Null((await Read(f, 1024 * 1024, Claude.User("first words", 1), AiTitle("Claude's own"))).NamedTitle);
        using var g = new Fixture();
        Assert.Equal("SG Builder Opus LANE-ROSTER", (await Read(g, 1024 * 1024, Claude.User("first words", 1), Renamed("SG Builder Opus LANE-ROSTER"))).NamedTitle);

        using var c = new Fixture();
        const string Copilot = "7a2c3e4f-1111-4222-8333-944455556666";
        c.CopilotSession(Copilot, 100, name: "Fix the flaky test");
        c.Processes.Run(AgentKind.Copilot, 100);
        await using var source = c.Source();
        await source.RefreshAsync();
        Assert.Equal(("Fix the flaky test", (string?)null), (source.Get(Copilot)!.Title, source.Get(Copilot)!.NamedTitle));
        var yaml = Path.Combine(c.CopilotHome, "session-state", Copilot, "workspace.yaml");
        var original = File.ReadAllText(yaml);
        async Task<Session> Rewrite(string named, int minute)
        {
            File.WriteAllText(yaml, original.Replace("name: Fix the flaky test", named));
            File.SetLastWriteTimeUtc(yaml, DateTime.UtcNow.AddMinutes(minute));
            await source.RefreshAsync();
            return source.Get(Copilot)!;
        }
        // A quoted "true" is a YAML string, not the flag: the name is still not a person's.
        Assert.Null((await Rewrite("name: Fix the flaky test\nuser_named: \"true\"", 1)).NamedTitle);
        // The same name marked as a person's: only the host-only title moves, and the cached session follows it.
        var marked = await Rewrite("name: Fix the flaky test\nuser_named: true", 2);
        Assert.Equal(("Fix the flaky test", "Fix the flaky test"), (marked.Title, marked.NamedTitle));
        Assert.Equal("Fix the flaky test", source.Snapshot().Single(s => s.Id == Copilot).NamedTitle);
        Assert.Equal("SG Builder Opus LANE-CI", (await Rewrite("name: SG Builder Opus LANE-CI\nuser_named: true # renamed", 3)).NamedTitle);
        // An ACP session's name is its whole first prompt, written as a block scalar: titled by that, never by its `|-` header.
        var block = await Rewrite("name: |-\n  You are SG Headless Worker 1,\n  doing real work.\n\n  Steps:\nuser_named: false", 4);
        Assert.Equal(("You are SG Headless Worker 1, doing real work. Steps:", (string?)null), (block.Title, block.NamedTitle));
    }

    [Fact]
    public void A_block_scalar_is_read_whole_literal_or_folded()
    {
        string[] lines = ["name: >-", "  one", "  two", "", "  three", "cwd: C:\\x"];
        Assert.Equal("one two\nthree", AgentBridge.Host.Core.Parsing.Workspace.Block(lines, 0, ">-"));
        Assert.Equal("one\ntwo\n\nthree", AgentBridge.Host.Core.Parsing.Workspace.Block(lines, 0, "| # a comment"));
        Assert.Equal("one two\nthree", AgentBridge.Host.Core.Parsing.Workspace.Block(lines, 0, ">-\t# a comment"));
        Assert.Null(AgentBridge.Host.Core.Parsing.Workspace.Block(lines, 0, "|- not a header"));
        Assert.Equal("Hello", AgentBridge.Host.Core.Parsing.Workspace.Block(["name: |-", "  Hello", " # a comment", "cwd: C:\\x"], 0, "|-"));
        Assert.Equal("  First\nSecond", AgentBridge.Host.Core.Parsing.Workspace.Block(["name: |2-", "    First", "  Second"], 0, "|2-"));
        var parsed = AgentBridge.Host.Core.Parsing.Workspace.Parse(string.Join('\n', lines));
        Assert.Equal(("one two\nthree", "C:\\x"), (parsed.Name, parsed.Cwd));
    }

    // #4795: a set name written on a sidechain (a subagent's record) is not the session's name.
    [Fact]
    public async Task A_rename_on_a_sidechain_does_not_change_the_title()
    {
        const string Sidechain = """{"type":"custom-title","customTitle":"Subagent's name","isSidechain":true}""";
        using var alone = new Fixture();
        using var after = new Fixture();

        var never = await Read(alone, 1024 * 1024, Claude.User("first words", 1), AiTitle("Claude's own"), Sidechain);
        var kept = await Read(after, 1024 * 1024, Claude.User("first words", 1), Renamed("My name"), Sidechain);

        Assert.Equal(("Claude's own", (string?)null), (never.Title, never.NamedTitle));
        Assert.Equal(("My name", "My name"), (kept.Title, kept.NamedTitle));
    }

    // #4795: control characters (C0, DEL, C1, so an escape sequence's ESC) show as a space and bidirectional controls are dropped,
    // so a name cannot restyle or reorder what is drawn around it. Other format characters (an emoji's ZWJ) are kept.
    [Theory]
    [InlineData("custom-title", "customTitle")]
    [InlineData("ai-title", "aiTitle")]
    public async Task Control_and_bidi_characters_in_a_title_are_not_shown(string type, string field)
    {
        using var f = new Fixture();
        var raw = $$"""{"type":"{{type}}","{{field}}":"\u001b[31mRed\u0007 \u202Eevil\u202C\nnext\u0085\u2066x\u2069 \ud83d\udc68\u200d\ud83d\udcbb"}""";

        var s = await Read(f, 1024 * 1024, Claude.User("first words", 1), raw);

        Assert.Equal("[31mRed evil next x 👨‍💻", s.Title);
        Assert.Equal(type == "custom-title" ? s.Title : null, s.NamedTitle);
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

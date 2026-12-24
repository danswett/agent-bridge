using System.Text.Json.Nodes;
using AgentBridge.Host.Delivery.Copilot;
using Xunit;

// Copilot's input box read from its screen before a reply is typed (#825), against screens built
// only from captured ones and the CLI's own rendering code (tests/fixtures/screens).
public class CopilotInputBoxTests
{
    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Fixture()) { data.Add(c!["name"]!.GetValue<string>()); }
        return data;
    }

    static JsonArray Fixture() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "screens", "copilot-input-box.json")))!["cases"]!.AsArray();

    [Theory]
    [MemberData(nameof(Cases))]
    public void Each_screen_is_read_as_an_empty_prompt_box_a_draft_shell_mode_or_nothing_known(string name)
    {
        var c = Fixture().Single(x => x!["name"]!.GetValue<string>() == name)!;
        var rows = c["rows"]!.AsArray().Select(r => r!.GetValue<string>()).ToList();

        var (box, problem, seen, state) = CopilotInputBoxReader.Read(rows);

        // Only the prompt's own box, seen, may be refused for what is in it before the typing
        // turn; anything else is left to the checks in the turn, which may name a question.
        Assert.Equal(c["expect"]!.GetValue<string>() is "ok" or "draft" or "shell" or "vim", seen);
        // Whatever is refused, the box the screen shows is described as it is (for #804).
        if (seen)
        {
            Assert.True(state is { Main: true, Complete: true });
            Assert.Equal(c["expect"]!.GetValue<string>() == "shell", state!.Shell);
            Assert.Equal(c["expect"]!.GetValue<string>() == "vim" ? CopilotVimMode.Normal : c["name"]!.GetValue<string>() == "vim-insert" ? CopilotVimMode.Insert : CopilotVimMode.None, state.Vim);
            if (c["content"]?.GetValue<string>() is { } content) { Assert.Equal(content, state.Content); }
        }
        switch (c["expect"]!.GetValue<string>())
        {
            case "ok":
                Assert.Null(problem);
                Assert.True(box!.Empty);
                // Held to the box's own rows, from its top to its bottom.
                Assert.All(box.Rows, r => Assert.Equal(rows[r.Row], r.Text));
                break;
            case "draft":
                Assert.Null(box);
                Assert.StartsWith("something is already typed in Copilot's input box at the machine", problem);
                var shown = c["shown"]?.GetValue<string>() ?? c["content"]!.GetValue<string>();
                Assert.Contains($" characters: \"{shown}\")", problem);
                break;
            case "shell":
                Assert.Null(box);
                Assert.Contains("shell mode", problem);
                break;
            case "vim":
                Assert.Null(box);
                Assert.Contains("vim normal mode", problem);
                break;
            case "narrow":
                Assert.Null(box);
                Assert.Equal("Copilot's window at the machine is too narrow to check its input box; reply once the turn ends, or widen it", problem);
                break;
            default:
                Assert.Null(box);
                Assert.Contains("reply at the machine", problem);
                Assert.DoesNotContain("shell mode,", problem);
                break;
        }
    }

    // #6110: Copilot CLI 1.0.122 shows max(3, (height - 4) / 2) input lines, no more than it has rows for, each wrapped after its last
    // space that fits with a cell for the cursor; the rest scrolls out of the box. Characters alone fit far more than it shows.
    [Theory]
    [InlineData(100, 30, 13)]
    [InlineData(80, 24, 10)]
    [InlineData(80, 8, 3)]
    [InlineData(100, 5, 2)]
    [InlineData(100, 4, 1)]
    public void A_handoff_fits_the_CLI_line_cap_with_word_wrap(int width, int height, int lines)
    {
        var fits = Fit(width, height);
        var full = string.Join(" ", Enumerable.Repeat(new string('x', width - 5), lines));
        Assert.True(fits(full));
        Assert.False(fits(full + "x"));
        Assert.False(fits(string.Join(" ", Enumerable.Repeat(new string('y', width / 2), lines + 1))));
        Assert.False(fits(new string('\u754c', (width - 4) * lines / 2)));
    }

    static Func<string, bool> Fit(int width, int height) => CopilotInputBoxReader.Fit(CopilotInputBoxReader.Read([.. Enumerable.Repeat("", height - 4),
        "\u257B" + new string('\u2584', width - 1), "\u2503", "\u2579" + new string('\u2580', width - 1), " Interactive \u00B7 / commands \u00B7 ? help"]).Box!)!;

    // CLI 1.0.127's plain box wraps one cell short of the framed box (seen live): a line one cell over that is one row more.
    [Theory]
    [InlineData(100, 30, 13)]
    [InlineData(80, 24, 10)]
    public void A_plain_box_handoff_fits_one_cell_narrower_rows(int width, int height, int lines)
    {
        var fits = CopilotInputBoxReader.Fit(CopilotInputBoxReader.Read([.. Enumerable.Repeat("", height - 4),
            new string('\u2500', width), "\u276F", new string('\u2500', width), " Interactive \u00B7 / commands \u00B7 ? help"]).Box!)!;
        var full = string.Join(" ", Enumerable.Repeat(new string('x', width - 6), lines));
        Assert.True(fits(full));
        Assert.False(fits(full + "x"));
    }

    // A space at the wrap edge is the break: it takes no cell on the next row, so rows of exactly the width stay one row each.
    [Theory]
    [InlineData(22, true)]
    [InlineData(20, false)]
    public void A_space_at_the_wrap_edge_is_consumed(int height, bool fits) =>
        Assert.Equal(fits, Fit(100, height)(string.Join(" ", Enumerable.Repeat(new string('a', 48) + " " + new string('b', 47), 8))));

    [Fact]
    public void What_is_in_the_box_is_shown_escaped_and_no_more_than_500_characters_of_it()
    {
        var shown = CopilotInputBoxReader.Shown(new string('x', 600) + "\u202E");

        Assert.Equal(new string('x', 500) + "\u2026", shown);
        Assert.Equal("a\\u202Eb", CopilotInputBoxReader.Shown("a\u202Eb"));
    }

    [Fact]
    public void A_box_whose_draft_reads_as_the_shell_placeholder_but_without_its_footer_is_still_shell_mode()
    {
        // The placeholder alone is enough: an empty box in shell mode shows it, and a person
        // could not be typing it into a prompt box without being refused for a draft anyway.
        var (box, problem, _, _) = CopilotInputBoxReader.Read(["\u257B\u2584\u2584\u2584", "\u2503 Execute shell command", "\u2579\u2580\u2580\u2580", " \u2190 open sidebar \u00B7 / commands"]);

        Assert.Null(box);
        Assert.Contains("shell mode", problem);
    }

    static readonly string[] Rail = ["\u257B\u2584\u2584\u2584\u2584", "\u2503", "\u2579\u2580\u2580\u2580\u2580"];
    const string Idle = " \u2190 open sidebar \u00B7 Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help";
    const string WithText = " Interactive \u00B7 Allow All \u00B7 @ files \u00B7 # issues";

    [Theory] // #6176 review: proven in display cells and whole graphemes, so a person's newline never looks like a forced wrap.
    [InlineData("\u00E9\u00E9\u00E9 abc", "\u00E9\u00E9\u00E9\nabc", false)][InlineData("\u00E9\u00E9\u00E9\u00E9\u00E9 abcde", "\u00E9\u00E9\u00E9\u00E9\u00E9\nabcde", true)][InlineData("aaaaaaaa\U0001F44D\U0001F3FD", "aaaaaaaa\U0001F44D\n\U0001F3FD", false)]
    public void A_soft_wrap_is_measured_in_display_cells(string words, string rows, bool wrapped) => Assert.Equal(wrapped, AgentBridge.Host.Delivery.ReplyService.SoftWrapped(CopilotInputBoxReader.Read(
        ["\u257B" + new string('\u2584', 13), .. rows.Split('\n').Select(w => "\u2503 " + w), "\u2579" + new string('\u2580', 13), WithText]).State!, words));

    [Fact]
    public void A_draft_is_described_whole_its_lines_counted_and_its_rows_given_though_the_reply_is_refused()
    {
        string[] rows = ["\u25CF Done.", Rail[0], "\u2503 first line", "\u2503 second line", Rail[2], WithText];

        var (box, problem, seen, state) = CopilotInputBoxReader.Read(rows);

        Assert.Null(box);
        Assert.StartsWith("something is already typed", problem);
        Assert.True(seen);
        Assert.Equal(("first line\nsecond line", 2, false, true, true), (state!.Content, state.Lines, state.Shell, state.Main, state.Complete));
        Assert.Equal([1, 2, 3, 4], state.Rows.Select(r => r.Row));
    }

    [Fact]
    public void A_draft_taller_than_the_window_is_described_as_cut_off_and_refused_as_before()
    {
        // Its top edge scrolled away: the '┃' rows start at the window's first row.
        string[] rows = ["\u2503 line 7", "\u2503 line 8", Rail[2], WithText];

        var (box, problem, seen, state) = CopilotInputBoxReader.Read(rows);

        Assert.Null(box);
        Assert.StartsWith("the host could not find Copilot's input box", problem);
        Assert.False(seen);
        Assert.Equal(("line 7\nline 8", 2, true, false), (state!.Content, state.Lines, state.Main, state.Complete));
    }

    [Fact]
    public void A_box_not_at_the_bottom_over_the_footer_is_described_as_not_the_prompts_and_a_screen_of_two_is_not_described()
    {
        var (_, _, _, alone) = CopilotInputBoxReader.Read([.. Rail, Idle, "some text below"]);
        var (_, _, _, two) = CopilotInputBoxReader.Read([.. Rail, "", .. Rail, Idle]);

        Assert.False(alone!.Main);
        Assert.Null(two);
    }

    [Fact]
    public void An_empty_box_in_shell_mode_is_described_in_shell_mode_with_its_placeholder_as_drawn()
    {
        var (_, _, _, state) = CopilotInputBoxReader.Read([Rail[0], "\u2503 Execute shell command", Rail[2], " \u2190 open sidebar \u00B7 Shell \u00B7 Allow All \u00B7 / commands"]);

        Assert.Equal(("Execute shell command", true, true), (state!.Content, state.Shell, state.Main));
    }

    [Theory] // Dec 16 (an idle box read 72 minutes as a draft): the commands are listed only under an empty box, so what it draws is the CLI's hint.
    [InlineData(Idle, "")][InlineData(WithText, null)][InlineData(" \u25D0 Working esc interrupt \u00B7 / commands", null)]
    public void Words_under_the_idle_commands_footer_are_the_clis_hint_and_the_box_reads_empty(string footer, string? content)
    {
        string[] rows = ["\u25CF Done.", Rail[0], "\u2503 Ask anything", Rail[2], footer];

        var (box, problem, _, state) = CopilotInputBoxReader.Read(rows);

        Assert.Equal(content, box?.Content);
        Assert.Equal(content is null, problem?.StartsWith("something is already typed", StringComparison.Ordinal) == true);
        Assert.Equal("Ask anything", state!.Content);
        Assert.Equal(content is not null, new AgentBridge.Host.Delivery.SubmitScreen(box, problem, true, state).Empty);
    }

    [Theory] // #8079 review: a torn redraw (a footer that already lists "@ files", or words over two lines) is a draft, never the hint.
    [InlineData(" Interactive \u00B7 / commands \u00B7 @ files \u00B7 # issues", "\u2503 Ask anything")]
    [InlineData(" Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help", "\u2503 Ask anything\n\u2503 more")]
    public void Words_under_a_torn_footer_or_over_two_lines_read_as_a_draft_and_stop_types_no_exit(string footer, string text)
    {
        string[] rows = ["\u25CF Done.", Rail[0], .. text.Split('\n'), Rail[2], footer];

        var (box, problem, _, _) = CopilotInputBoxReader.Read(rows);

        Assert.Null(box);
        Assert.StartsWith("something is already typed", problem);
        Assert.Null(AgentBridge.Host.Delivery.SubmitGuard.ForStop(AgentBridge.Protocol.AgentKind.Copilot, rows));
    }

    [Fact] // #8079 review: a box read empty under its hint may still hold a draft, so stop types no '/exit' after it.
    public void Stop_types_no_exit_into_a_box_read_empty_under_its_hint()
    {
        string[] rows = ["\u25CF Done.", Rail[0], "\u2503 Ask anything", Rail[2], Idle];

        Assert.Equal("Ask anything", CopilotInputBoxReader.Read(rows).Box?.Hint);
        Assert.Null(AgentBridge.Host.Delivery.SubmitGuard.ForStop(AgentBridge.Protocol.AgentKind.Copilot, rows));
        Assert.NotNull(AgentBridge.Host.Delivery.SubmitGuard.ForStop(AgentBridge.Protocol.AgentKind.Copilot, ["\u25CF Done.", Rail[0], "\u2503", Rail[2], Idle]));
    }
}


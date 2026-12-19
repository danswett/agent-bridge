namespace AgentBridge.Quality.Tests;

public sealed class CodexClearLabTests
{
    static string[] Screen(string box, bool empty, params string[] above) =>
        [.. above, "› " + box, "", "  gpt default · ~\\lab", empty ? "  ? for shortcuts" : "  tab to queue message", ""];

    static IReadOnlyList<string> Rows(string[] rows) => [.. rows.Select(r => "row " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(r))), "ok"];

    // A fake console: typing fills the box, each Clear takes the given number of characters off its end.
    static (CodexClearLab.Verdict Verdict, List<string> Scripts, string Log) Drive(string words, Func<string, string> clear, int rounds = CodexClearLab.Rounds)
    {
        var box = "";
        var scripts = new List<string>();
        var log = new StringWriter();
        var verdict = CodexClearLab.Execute(words, log, (script, screen) =>
        {
            if (screen) return Rows(Screen(box.Length == 0 ? "Ask Codex to do anything" : box, box.Length == 0));
            scripts.Add(script);
            box = script.Contains(" 4 0 200", StringComparison.Ordinal) ? clear(box) : words;
            return ["ok"];
        }, _ => { }, null, rounds);
        return (verdict, scripts, log.ToString());
    }

    [Fact]
    public void A_box_emptied_by_starts_of_the_words_passes_and_counts_presses_without_ever_pressing_enter()
    {
        var words = CodexClearLab.Words("codex-clear-wrapped");
        var (verdict, scripts, _) = Drive(words, b => b.Length > 100 ? b[..^100] : "");
        Assert.Equal(new CodexClearLab.Verdict(true, "cleared", 3), verdict);
        Assert.All(scripts, s => Assert.StartsWith(CodexClearLab.Header + "\n", s, StringComparison.Ordinal));
        Assert.DoesNotContain(scripts, s => s.Split('\n')[1].Split(' ')[2] is "1" or "2" or "3");
    }

    [Fact]
    public void A_read_that_is_not_a_start_of_the_words_fails_and_dumps_the_screen()
    {
        var (verdict, _, log) = Drive(CodexClearLab.Words("codex-clear-wrapped"), b => b[100..]);
        Assert.Equal(new CodexClearLab.Verdict(false, "not-a-start", 1), verdict);
        Assert.Contains("| › ", log, StringComparison.Ordinal);
    }

    [Fact]
    public void The_short_case_fails_when_one_press_does_not_empty_it()
    {
        var words = CodexClearLab.Words("codex-clear-short");
        Assert.Equal(40, words.Length);
        Assert.False(Drive(words, b => b[..^10], rounds: 1).Verdict.Passed);
        Assert.Equal(new CodexClearLab.Verdict(true, "cleared", 1), Drive(words, _ => "", rounds: 1).Verdict);
    }

    [Fact]
    public void Words_still_on_screen_after_the_box_empties_count_as_submitted()
    {
        var words = CodexClearLab.Words("codex-clear-short");
        bool? cleared = null;
        var verdict = CodexClearLab.Execute(words, TextWriter.Null, (script, screen) =>
        {
            if (!screen) { cleared = script.Contains(" 4 0 200", StringComparison.Ordinal); return ["ok"]; }
            return Rows(cleared switch
            {
                null => Screen("Ask Codex", true),
                true => Screen("Ask Codex", true, "› " + words),
                false => Screen(words, false),
            });
        }, _ => { }, null, 1);
        Assert.Equal("submitted", verdict.Reason);
    }

    [Fact]
    public void A_dialog_in_place_of_the_box_or_no_box_is_not_read()
    {
        Assert.Null(CodexClearLab.Read(["› 1. Yes, proceed (y)", "  Press enter to confirm or esc to cancel"]));
        Assert.Null(CodexClearLab.Read(["nothing here"]));
        Assert.Equal(new CodexClearLab.Box("lab0001 lab0002", false), CodexClearLab.Read(["› lab0001", "lab0002", "", "  a · b", "  tab"]));
    }
}

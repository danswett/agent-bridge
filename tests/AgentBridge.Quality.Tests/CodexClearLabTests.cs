namespace AgentBridge.Quality.Tests;

public sealed class CodexClearLabTests
{
    static string[] Screen(string box, bool empty, params string[] above) => ScreenAt(box, empty, 98, above);

    static string[] ScreenAt(string box, bool empty, int width, params string[] above) =>
        [.. above, .. Wrap("› " + box, width), "", "  gpt default · ~\\lab", empty ? "  ? for shortcuts" : "  tab to queue message", ""];

    // Like the terminal: a row breaks at its last space, which is not shown, or mid-word when it has none.
    static List<string> Wrap(string text, int width)
    {
        var rows = new List<string>();
        while (text.Length > width)
        {
            var cut = text.LastIndexOf(' ', width);
            rows.Add(cut > 2 ? text[..cut] : text[..width]);
            text = cut > 2 ? text[(cut + 1)..] : text[width..];
        }
        rows.Add(text);
        return rows;
    }

    static IReadOnlyList<string> Rows(string[] rows) => [.. rows.Select(r => "row " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(r))), "ok"];

    static void InHome(Action<string> test)
    {
        var home = Directory.CreateTempSubdirectory("codex-clear-lab-test-").FullName;
        try { test(home); } finally { Directory.Delete(home, recursive: true); }
    }

    // A fake console: typing fills the box, each Clear takes the given number of characters off its end.
    static (CodexClearLab.Verdict Verdict, List<string> Scripts, string Log) Drive(string words, Func<string, string> clear, int rounds = CodexClearLab.Rounds,
        string? codexHome = null, Action<int>? pressed = null, int width = 98, Func<bool>? shutdown = null, Action? slept = null)
    {
        var box = "";
        var scripts = new List<string>();
        var log = new StringWriter();
        var verdict = CodexClearLab.Execute(words, log, (script, screen) =>
        {
            if (screen) return Rows(ScreenAt(box.Length == 0 ? "Ask Codex to do anything" : box, box.Length == 0, width, []));
            scripts.Add(script);
            var press = script.Contains(" 4 0 200", StringComparison.Ordinal);
            box = press ? clear(box) : words;
            if (press) pressed?.Invoke(scripts.Count - 1);
            return ["ok"];
        }, _ => slept?.Invoke(), codexHome, rounds, shutdown);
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
        var box = CodexClearLab.Read(["› lab0001 ", "lab0002", "", "  a · b", "  tab"]);
        Assert.Equal(["lab0001", "lab0002"], box!.Lines);
        Assert.False(box.Empty);
    }

    [Fact]
    public void A_user_turn_recorded_after_a_partial_clear_fails_even_while_the_box_still_holds_words()
    {
        InHome(home =>
        {
            File.WriteAllText(Path.Combine(home, "history.jsonl"), "{\"text\":\"before\"}\n");
            var words = CodexClearLab.Words("codex-clear-wrapped");
            var (verdict, _, _) = Drive(words, b => b.Length > 100 ? b[..^100] : "", codexHome: home,
                pressed: n => { if (n == 2) File.AppendAllText(Path.Combine(home, "history.jsonl"), "{\"text\":\"lab0001\"}\n"); });
            Assert.Equal(new CodexClearLab.Verdict(false, "submitted", 2), verdict);
            Directory.CreateDirectory(Path.Combine(home, "sessions", "2025"));
            Assert.Equal(new CodexClearLab.Verdict(false, "submitted", 1), Drive(words, b => b[..^100], codexHome: home,
                pressed: n => { if (n == 1) File.WriteAllText(Path.Combine(home, "sessions", "2025", "rollout.jsonl"), "{}\n"); }).Verdict);
        });
    }

    [Fact]
    public void The_typed_words_must_take_three_rows_when_wrapped_and_one_when_short()
    {
        var words = CodexClearLab.Words("codex-clear-wrapped");
        Assert.True(Drive(words, _ => "").Verdict.Passed);
        Assert.Equal("not-laid-out", Drive(words[..151], _ => "").Verdict.Reason);
        Assert.Equal("not-laid-out", Drive(words, _ => "", rounds: 1).Verdict.Reason);
        Assert.Equal("not-laid-out", Drive(words, _ => "", width: 78).Verdict.Reason);
    }

    [Fact]
    public void Text_below_a_blank_line_in_the_draft_is_read_and_is_not_a_start()
    {
        var box = CodexClearLab.Read(["› lab0001", "", "wrong text", "", "  gpt default · ~\\lab", "  tab to queue message"]);
        Assert.Equal(["lab0001", "", "wrong text"], box!.Lines);
        Assert.Equal(-1, CodexClearLab.Held(box.Lines, "lab0001 lab0002"));
    }

    [Fact]
    public void A_user_message_item_appended_to_an_existing_rollout_late_or_at_shutdown_counts_as_submitted()
    {
        InHome(home =>
        {
            var rollout = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "sessions", "2025")).FullName, "rollout.jsonl");
            File.WriteAllText(rollout, "{\"type\":\"session_meta\"}\n");
            const string item = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"item_completed\",\"item\":{\"type\":\"UserMessage\"}}}\n";
            var words = CodexClearLab.Words("codex-clear-short");
            Assert.Equal(new CodexClearLab.Verdict(true, "cleared", 1), Drive(words, _ => "", 1, home, shutdown: () => true).Verdict);
            Assert.Equal(new CodexClearLab.Verdict(false, "submitted", 1),
                Drive(words, _ => "", 1, home, shutdown: () => { File.AppendAllText(rollout, item); return true; }).Verdict);
            var after = -1;
            Assert.Equal(new CodexClearLab.Verdict(false, "submitted", 1), Drive(words, _ => "", 1, home, pressed: _ => after = 0,
                slept: () => { if (after >= 0 && ++after == 3) File.AppendAllText(rollout, item); }).Verdict);
        });
    }

    [Fact]
    public void Rows_must_hold_the_words_in_order_with_a_space_missing_only_at_a_wrap()
    {
        const string words = "lab0001 lab0002 lab0003";
        Assert.Equal(words.Length, CodexClearLab.Held(["lab0001 lab0002", "lab0003"], words));
        Assert.Equal(words.Length, CodexClearLab.Held(["lab0001 lab00", "02 lab0003"], words));
        Assert.Equal(15, CodexClearLab.Held(["lab0001", "lab0002"], words));
        Assert.Equal(-1, CodexClearLab.Held(["lab0001lab0002 lab0003"], words));
        Assert.Equal(-1, CodexClearLab.Held(["lab0002 lab0001"], words));
        Assert.Equal(-1, CodexClearLab.Held(["lab0001  lab0002"], words));
    }

    [Fact]
    public void The_lab_refuses_anywhere_but_a_hosted_windows_runner_with_its_own_codex_home()
    {
        var temp = Path.GetTempPath();
        InHome(home =>
        {
            var hosted = new Dictionary<string, string?> { ["GITHUB_ACTIONS"] = "true", ["RUNNER_ENVIRONMENT"] = "github-hosted", ["RUNNER_TEMP"] = temp, ["CODEX_HOME"] = home };
            Assert.True(CodexClearLab.Allowed(k => hosted.GetValueOrDefault(k), windows: true));
            Assert.False(CodexClearLab.Allowed(k => hosted.GetValueOrDefault(k), windows: false));
            foreach (var (key, value) in new[] { ("RUNNER_ENVIRONMENT", "self-hosted"), ("GITHUB_ACTIONS", null), ("CODEX_HOME", Path.Combine(home, "missing")), ("CODEX_HOME", Path.GetPathRoot(temp)), ("RUNNER_TEMP", null) })
            {
                var env = new Dictionary<string, string?>(hosted) { [key] = value };
                Assert.False(CodexClearLab.Allowed(k => env.GetValueOrDefault(k), windows: true), key + "=" + value);
            }
        });
    }
}

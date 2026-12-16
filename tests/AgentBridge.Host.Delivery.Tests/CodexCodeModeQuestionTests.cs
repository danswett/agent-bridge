using AgentBridge.Host.Delivery.Codex;
using Xunit;

// #7947: a Codex question asked through its code-mode tool. The rollout lines and the screen are as read live on Dec 16 from
// a throwaway session whose rollout reports cli_version 0.178.0 (120x45): the question exists only inside the call's
// JavaScript input, which nothing here reads.
public class CodexCodeModeQuestionTests
{
    static List<string> Screen(string footer = "  tab to add notes | enter to submit answer | esc to interrupt", string last = "4. None of the above  Optionally, add details in notes (tab)") =>
    [
        "  Do nothing else first.",
        "",
        "  Question 1/1 (1 unanswered)",
        "  Which size should the banner be?",
        "",
        "  › 1. Small              Compact banner",
        "    2. Medium             Balanced banner",
        "    3. Large              Expansive banner",
        "    " + last,
        "",
        footer,
        "",
    ];

    [Theory]
    [InlineData("  tab to add notes | enter to submit answer | esc to interrupt")]
    [InlineData("  tab or esc to clear notes | enter to submit answer")]
    public void The_prompt_is_recognised_on_screen_alone_with_its_question_and_its_own_options(string footer)
    {
        var seen = CodexQuestionScreen.Seen(Screen(footer));

        Assert.NotNull(seen);
        Assert.Equal("Which size should the banner be?", seen.Value.Text);
        Assert.Equal(["Small", "Medium", "Large"], seen.Value.Labels);
    }

    public static TheoryData<string, List<string>> NotThePrompt => new()
    {
        { "an idle composer", ["› Ask Codex to do anything", "", "  GPT-6.1-Sol medium", "  ? for shortcuts"] },
        { "no row for Codex's own last option", Screen(last: "4. Huge               Enormous banner") },
        { "another footer", Screen(footer: "  enter to confirm · esc to cancel") },
        { "the counter line with no list", ["  Question 1/1 (1 unanswered)", "  Which size?", "", "  some prose", "", "  tab to add notes | enter to submit answer | esc to interrupt"] },
        { "the counter quoted in a reply", ["• I drew: Question 1/1 (1 unanswered)", "  Which size?", "", "    1. Small", "    2. None of the above", "", "  tab to add notes | enter to submit answer | esc to interrupt"] },
        { "a list that does not count from one", ["  Question 1/1 (1 unanswered)", "  Which size?", "", "    2. Small", "    3. None of the above", "", "  tab to add notes | enter to submit answer | esc to interrupt"] },
    };

    [Theory, MemberData(nameof(NotThePrompt))]
    public void What_is_not_the_prompt_is_not_recognised(string what, List<string> rows) => Assert.True(CodexQuestionScreen.Seen(rows) is null, what);

    static string Line(string type, object payload) => System.Text.Json.JsonSerializer.Serialize(new { timestamp = "2026-12-16T23:15:00.000Z", type, payload });
    static string Exec(string call) => Line("response_item", new { type = "custom_tool_call", status = "completed", call_id = call, name = "exec", input = "const r = await tools.request_user_input({questions:[]});" });
    static string Returned(string call) => Line("response_item", new { type = "custom_tool_call_output", call_id = call, output = "{}" });

    static string? Pending(params string[] lines)
    {
        var path = Path.Combine(Path.GetTempPath(), "ab-codex-code-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try { File.WriteAllLines(path, lines); return CodexQuestionRollout.PendingCode(path); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_code_mode_call_begun_and_not_returned_is_pending_by_its_call_id()
        => Assert.Equal("call_b", Pending(Line("event_msg", new { type = "task_started" }), Exec("call_a"), Returned("call_a"), Exec("call_b"), Line("token_usage_record", new { })));

    [Fact]
    public void A_code_mode_call_is_not_pending_once_returned_or_once_its_turn_is_over_or_another_began()
    {
        Assert.Null(Pending(Exec("call_a"), Returned("call_a")));
        Assert.Null(Pending(Exec("call_a"), Line("event_msg", new { type = "turn_aborted", reason = "interrupted" })));
        Assert.Null(Pending(Exec("call_a"), Line("event_msg", new { type = "task_complete" })));
        Assert.Null(Pending(Exec("call_a"), Line("event_msg", new { type = "task_started" })));
        // Another custom tool is not the code-mode tool, and a returned call of another id returns nothing of this one.
        Assert.Null(Pending(Line("response_item", new { type = "custom_tool_call", call_id = "call_p", name = "apply_patch", input = "" })));
        Assert.Equal("call_a", Pending(Exec("call_a"), Returned("call_other")));
    }

    [Fact]
    public void A_rollout_that_is_not_there_has_nothing_pending() => Assert.Null(CodexQuestionRollout.PendingCode(Path.Combine(Path.GetTempPath(), "ab-none-" + Guid.NewGuid().ToString("N") + ".jsonl")));
}
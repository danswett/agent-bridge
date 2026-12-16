using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Codex;
using AgentBridge.Protocol;
using Xunit;

// #7947: a Codex session asking through its code-mode tool is shown as waiting on a person, from its screen alone, and is
// never answered from here. The real SessionSource over a fixture rollout shaped as the live one was (Dec 16, a session
// reporting cli_version 0.178.0); the console is a fake that shows what Codex drew.
public sealed class CodexScreenQuestionTests
{
    const string Id = "01a28123-2004-7d12-be98-60e48e83225b";

    sealed class Console : IConsoleInjector
    {
        public List<string>? Rows;
        public int Reads;
        public int Typed;
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) { Reads++; return Task.FromResult(new ConsoleScreen(Rows, Rows is null ? "no screen" : null)); }
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default) { Typed++; return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "ok")); }
    }

    static readonly List<string> Prompt =
    [
        "", "  Question 1/1 (1 unanswered)", "  Which size should the banner be?", "",
        "  › 1. Small              Compact banner", "    2. Medium             Balanced banner", "    3. Large              Expansive banner",
        "    4. None of the above  Optionally, add details in notes (tab)", "", "  tab to add notes | enter to submit answer | esc to interrupt", "",
    ];

    static string Exec(string call, int s) => Codex.Item(new { type = "custom_tool_call", status = "completed", call_id = call, name = "exec", input = "const r = await tools.request_user_input({questions:[{id:\"size\"}]});" }, s);

    static (Fixture F, string Rollout) Working()
    {
        var f = new Fixture();
        var rollout = f.CodexTranscript(Id);
        f.CodexRegistration(Id, 950, rollout);
        f.Processes.Run(AgentKind.Codex, 950);
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1), Exec("call_q", 2));
        return (f, rollout);
    }

    [Fact]
    public async Task A_question_asked_through_code_mode_is_listed_from_the_screen_for_the_machine_and_goes_when_the_call_returns()
    {
        var (f, rollout) = Working();
        using var _ = f;
        await using var source = f.Source();
        var console = new Console { Rows = Prompt };
        var seen = new CodexScreenQuestions(source, console);
        source.ScreenQuestion = seen.Get;
        await source.RefreshAsync();
        // The transcript alone: working, asking nothing. This is what a person saw before.
        Assert.Equal((SessionStatus.Working, null), (source.Get(Id)!.Status, source.Get(Id)!.Question));

        Assert.True(await seen.LookAsync(Id));

        var session = source.Get(Id)!;
        Assert.Equal(SessionStatus.Waiting, session.Status);
        var question = session.Question!;
        Assert.Equal((CodexScreenQuestions.IdPrefix + "call_q", QuestionKind.Form, true, "Which size should the banner be?"), (question.Id, question.Kind, question.AnswerAtMachine, question.Message));
        Assert.Equal(["Small", "Medium", "Large"], Assert.Single(question.Fields).Options!.Select(o => o.Value));
        // Looked at again and unchanged, it is the same question, not a new one each look.
        var held = seen.Get(Id);
        Assert.True(await seen.LookAsync(Id));
        Assert.Same(held, seen.Get(Id));

        Fixture.Append(rollout, Codex.Item(new { type = "custom_tool_call_output", call_id = "call_q", output = "{}" }, 3));
        await source.RefreshAsync();
        Assert.False(await seen.LookAsync(Id));

        Assert.Null(source.Get(Id)!.Question);
        Assert.Equal(0, console.Typed);
    }

    // As the host runs it: told of the session by the source, it looks by itself, and a later change of the session with the
    // call returned takes the question away without waiting for the next look.
    [Fact]
    public async Task Told_of_a_changed_session_it_looks_by_itself_and_clears_as_soon_as_the_call_has_returned()
    {
        var (f, rollout) = Working();
        using var _ = f;
        await using var source = f.Source();
        var seen = new CodexScreenQuestions(source, new Console { Rows = Prompt }) { First = TimeSpan.FromMilliseconds(20), Slowest = TimeSpan.FromSeconds(30) };
        source.ScreenQuestion = seen.Get;
        await source.RefreshAsync();

        var watch = seen.NoteSessionAsync(source.Get(Id)!);
        for (var i = 0; i < 200 && source.Get(Id)!.Question is null; i++) { await Task.Delay(20); }
        Assert.Equal(SessionStatus.Waiting, source.Get(Id)!.Status);

        Fixture.Append(rollout, Codex.Item(new { type = "custom_tool_call_output", call_id = "call_q", output = "{}" }, 3));
        await source.RefreshAsync();
        await seen.NoteSessionAsync(source.Get(Id)!);

        Assert.Null(source.Get(Id)!.Question);
        Assert.Null(seen.Get(Id));
        await watch.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task A_code_mode_call_with_no_prompt_on_screen_or_no_screen_lists_nothing()
    {
        var (f, _) = Working();
        using var __ = f;
        await using var source = f.Source();
        var console = new Console { Rows = ["• Running a command", "", "› Ask Codex to do anything"] };
        var seen = new CodexScreenQuestions(source, console);
        source.ScreenQuestion = seen.Get;
        await source.RefreshAsync();

        Assert.True(await seen.LookAsync(Id));
        Assert.Null(source.Get(Id)!.Question);
        console.Rows = null;
        Assert.True(await seen.LookAsync(Id));
        Assert.Equal((SessionStatus.Working, null), (source.Get(Id)!.Status, source.Get(Id)!.Question));
    }

    [Fact]
    public async Task With_no_code_mode_call_out_the_screen_is_not_read_at_all()
    {
        var (f, rollout) = Working();
        using var _ = f;
        Fixture.Append(rollout, Codex.Item(new { type = "custom_tool_call_output", call_id = "call_q", output = "{}" }, 3));
        await using var source = f.Source();
        var console = new Console { Rows = Prompt };
        var seen = new CodexScreenQuestions(source, console);
        source.ScreenQuestion = seen.Get;
        await source.RefreshAsync();

        Assert.False(await seen.LookAsync(Id));

        Assert.Equal(0, console.Reads);
        Assert.Null(source.Get(Id)!.Question);
    }

    [Fact]
    public async Task What_the_transcript_itself_asks_is_never_replaced_by_the_screen()
    {
        var (f, rollout) = Working();
        using var _ = f;
        Fixture.Append(rollout, Codex.Item(new { type = "function_call", name = "request_user_input", call_id = "call_direct",
            arguments = """{"questions":[{"id":"size","question":"Direct?","options":["S","L"]}]}""" }, 3));
        await using var source = f.Source();
        var seen = new CodexScreenQuestions(source, new Console { Rows = Prompt });
        source.ScreenQuestion = seen.Get;
        await source.RefreshAsync();

        await seen.LookAsync(Id);

        Assert.Equal("call_direct", source.Get(Id)!.Question!.Id);
    }
}
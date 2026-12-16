using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Codex;
using AgentBridge.Protocol;
using Xunit;

// #7947: one of the options of Codex's blocking question, read on screen and typed held to it. The prompt is as codex-cli
// 0.172.0 draws it (captured live, Dec 16); the console here answers each send as that prompt does: Down moves the mark
// round the wrapping list, Enter submits the marked row.
public sealed partial class AgentAnswerFlowTests
{
    const string SizeArguments = """{"questions":[{"header":"Size","id":"size","question":"Which size should the banner be?","options":[{"label":"Small","description":"compact"},{"label":"Large","description":"roomy"}]}]}""";
    static readonly string[] SizeRows = ["1. Small              compact", "2. Large              roomy", "3. None of the above  Optionally, add details in notes (tab)"];

    // A console that holds Codex's prompt: it refuses a send whose rows or checks do not hold, as the worker does, and
    // otherwise takes its keys as Codex takes them.
    public sealed class CodexPrompt : IConsoleInjector
    {
        public int Marked;
        public bool Shown = true;
        public string? Under;
        public readonly List<KeyPlan> Typed = [];
        public Action<int>? Entered;

        public List<string> Rows() => !Shown ? ["› Ask Codex to do anything", "", "  GPT-6.1-Sol default · ~\\repo", "  ? for shortcuts"] :
        [
            "", "  Question 1/1 (1 unanswered)", "  Which size should the banner be?", "",
            .. SizeRows.Select((r, i) => (i == Marked ? "  › " : "    ") + r),
            "", "  tab to add notes | enter to submit answer | esc to interrupt", .. Under is null ? [""] : new[] { Under },
        ];

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) => Task.FromResult(new ConsoleScreen(Rows(), null));

        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            for (var i = 0; i < plan.Sends.Count; i++)
            {
                var (send, rows) = (plan.Sends[i], Rows());
                if ((send.Expect ?? []).Any(e => e.Row >= rows.Count || rows[e.Row].TrimEnd(' ') != e.Text) || (send.Checks ?? []).Any(c => !c.Passes(rows)))
                {
                    return Task.FromResult(i == 0 ? new InjectionResult(InjectionStatus.NothingTyped, AgentBridge.Host.Delivery.Windows.WorkerInjector.ScreenChanged)
                        : new InjectionResult(InjectionStatus.Interrupted, AgentBridge.Host.Delivery.Windows.WorkerInjector.ScreenChangedPartway));
                }
                Marked = (Marked + send.Text.Length / KeyPlan.Down.Length) % SizeRows.Length;
                if (send.Enter) { Entered?.Invoke(Marked); }
            }
            Typed.Add(plan);
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "ok"));
        }
    }

    readonly CodexPrompt codex = new();

    AnswerService CodexAnswerer() => new(source, f.Processes, probe, guard, codex, new AnswerOptions
    {
        CopilotHome = f.CopilotHome, PlatformSupported = true, ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25),
        AttemptLedgerPath = ledger, Time = clock,
    }, logged.Enqueue);

    // The Codex session now asks its blocking question; the approval it had is over (its command started).
    async Task AskSizeAsync(string arguments = SizeArguments)
    {
        File.Delete(Path.Combine(f.CodexRegistrations, CodexId + ".approval.json"));
        Fixture.Append(rollout, Codex.Item(new { type = "function_call", name = "request_user_input", arguments, call_id = "call_size" }, second++));
        await source.RefreshAsync();
    }

    string SizeAnswered(params string[] answers) =>
        Codex.Item(new { type = "function_call_output", call_id = "call_size", output = System.Text.Json.JsonSerializer.Serialize(new { answers = new { size = new { answers } } }) }, second++);

    static readonly Dictionary<string, object> Large = new() { ["size"] = "Large" };

    [Fact]
    public async Task A_Codex_option_is_walked_to_from_the_marked_row_entered_once_the_mark_is_on_it_and_delivered_once_recorded()
    {
        await AskSizeAsync();
        Assert.Equal("call_size", source.Get(CodexId)!.Question!.Id);
        // Someone left the mark on Codex's own last row: one Down wraps round to the first, another reaches Large.
        codex.Marked = 2;
        codex.Entered = marked => Fixture.Append(rollout, SizeAnswered(marked == 1 ? "Large" : "wrong row"));

        var result = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large));

        Assert.Equal(new AnswerResult(AnswerOutcome.Delivered), result);
        var plan = Assert.Single(codex.Typed);
        Assert.Equal([(KeyPlan.Down + KeyPlan.Down, false), ("", true)], plan.Sends.Select(s => (s.Text, s.Enter)));
        Assert.All(plan.Sends, s => Assert.NotEmpty(s.Expect!));
        Assert.DoesNotContain(plan.Sends, s => s.Text.Any(char.IsDigit));
    }

    public static TheoryData<string, Action<CodexPrompt>> NotTheCodexPrompt => new()
    {
        { "the prompt is not on screen", c => c.Shown = false },
        { "something is drawn under it", c => c.Under = "  › 1. Yes, proceed (y)" },
    };

    [Theory, MemberData(nameof(NotTheCodexPrompt))]
    public async Task A_Codex_option_is_refused_with_nothing_typed_when_its_prompt_is_not_on_screen_as_known(string what, Action<CodexPrompt> change)
    {
        await AskSizeAsync();
        change(codex);

        var result = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large));

        Assert.True(result.Outcome == AnswerOutcome.Refused, what);
        // By the host, on the screen it read, before any send was offered to the worker.
        Assert.Contains("could not be found on its screen", result.Reason);
        Assert.Empty(codex.Typed);
        // Refused before it was claimed: the same question still takes the answer once the prompt is back.
        (codex.Shown, codex.Under) = (true, null);
        codex.Entered = _ => Fixture.Append(rollout, SizeAnswered("Large"));
        Assert.Equal(AnswerOutcome.Delivered, (await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large))).Outcome);
    }

    [Fact]
    public async Task A_Codex_answer_recorded_differently_or_interrupted_is_never_reported_delivered()
    {
        await AskSizeAsync();
        codex.Entered = _ => Fixture.Append(rollout, SizeAnswered("Large", "user_note: but smaller"));
        Assert.Equal(AnswerOutcome.Unconfirmed, (await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large))).Outcome);
    }

    [Fact]
    public async Task A_Codex_question_interrupted_after_the_keys_is_unconfirmed()
    {
        await AskSizeAsync();
        codex.Entered = _ => Fixture.Append(rollout, Codex.Event(new { type = "turn_aborted", reason = "interrupted" }, second++));

        var interrupted = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large));

        Assert.Equal(AnswerOutcome.Unconfirmed, interrupted.Outcome);
        Assert.Contains("interrupted", interrupted.Reason);
        Assert.Single(codex.Typed);
    }

    [Fact]
    public async Task What_is_not_one_of_a_Codex_questions_options_or_a_question_for_the_machine_types_nothing()
    {
        await AskSizeAsync();
        var words = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", new Dictionary<string, object> { ["size"] = new { other = "medium" } }));
        var unknown = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", new Dictionary<string, object> { ["size"] = "Medium" }));
        Assert.Equal((AnswerOutcome.Refused, AnswerOutcome.Refused), (words.Outcome, unknown.Outcome));
        Assert.Empty(codex.Typed);
    }
}

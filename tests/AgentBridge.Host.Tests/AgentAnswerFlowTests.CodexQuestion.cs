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
        // What the person does at the machine as the host reads the screen, and as each send is about to go.
        public Action? OnRead;
        public Action<int>? OnSend;

        public List<string> Rows() => !Shown ? ["› Ask Codex to do anything", "", "  GPT-6.1-Sol default · ~\\repo", "  ? for shortcuts"] :
        [
            "", "  Question 1/1 (1 unanswered)", "  Which size should the banner be?", "",
            .. SizeRows.Select((r, i) => (i == Marked ? "  › " : "    ") + r),
            "", "  tab to add notes | enter to submit answer | esc to interrupt", .. Under is null ? [""] : new[] { Under },
        ];

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            var screen = new ConsoleScreen(Rows(), null);
            OnRead?.Invoke();
            return Task.FromResult(screen);
        }

        // As the worker does: Proceed before it attaches, Final again before each send's screen read.
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            if (plan.Proceed?.Invoke() is { } stop) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, $"stopped before typing: {stop}")); }
            for (var i = 0; i < plan.Sends.Count; i++)
            {
                OnSend?.Invoke(i);
                if (plan.Final?.Invoke() is { } why)
                {
                    return Task.FromResult(new InjectionResult(i == 0 ? InjectionStatus.NothingTyped : InjectionStatus.Interrupted, $"stopped before typing: {why}"));
                }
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

    // #8041 review: the person answers the call at the machine and Codex asks the same question again under another call,
    // drawn exactly as before. The screen cannot tell them apart; the rollout can, and is read again after the screen
    // (no key goes) and as each key is about to go (none goes after that).
    [Fact]
    public async Task A_Codex_question_answered_at_the_machine_while_the_screen_is_read_takes_no_key_of_the_stale_answer()
    {
        await AskSizeAsync();
        codex.OnRead = () =>
        {
            codex.OnRead = null;
            Fixture.Append(rollout, SizeAnswered("Small"));
            Fixture.Append(rollout, Codex.Item(new { type = "function_call", name = "request_user_input", arguments = SizeArguments, call_id = "call_size_2" }, second++));
        };
        var entered = false;
        codex.Entered = _ => entered = true;

        var result = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large));

        Assert.False(entered);
        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
        Assert.Empty(codex.Typed);
    }

    [Fact]
    public async Task A_Codex_question_answered_at_the_machine_as_the_keys_go_takes_no_further_key()
    {
        await AskSizeAsync();
        codex.Marked = 0;
        codex.OnSend = i => { if (i == 1) { Fixture.Append(rollout, SizeAnswered("Small")); } };
        var entered = false;
        codex.Entered = _ => entered = true;

        var result = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large));

        Assert.False(entered);
        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
    }

    // #8041 review: a Codex question is claimed by its call id, not read as an approval's generation, so its card shows it
    // claimed; and once it has gone from the session, the answer's words go as Copilot's and Claude's do.
    [Fact]
    public async Task A_Codex_answer_left_unconfirmed_shows_claimed_and_its_words_go_once_its_question_has_gone()
    {
        await AskSizeAsync();
        var result = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large), sender: "phone");
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.True(new AttemptLedger(ledger, clock).IsClaimed(source.Get(CodexId)!));
        Assert.True(File.Exists(Words));

        Fixture.Append(rollout, SizeAnswered("Small"));
        await source.RefreshAsync();
        Assert.Null(source.Get(CodexId)?.Question);
        await Until(() => !File.Exists(Words));
    }

    // #8041 review: an answer typed and not yet recorded is read again by a service started again over the same ledger, as
    // Copilot's and Claude's are: once Codex records it, it is delivered with no screen read and no key typed again.
    [Fact]
    public async Task A_Codex_option_typed_and_not_yet_recorded_is_read_again_after_a_restart_and_never_typed_again()
    {
        await AskSizeAsync();
        var request = Request(CodexId, "call_size", Large);
        Assert.Equal(AnswerOutcome.Unconfirmed, (await CodexAnswerer().AnswerAsync(request, sender: "phone")).Outcome);
        var typed = Assert.Single(codex.Typed);

        var reads = 0;
        codex.OnRead = () => reads++;
        codex.Shown = false;
        Fixture.Append(rollout, SizeAnswered("Large"));
        Assert.Equal(new AnswerResult(AnswerOutcome.Delivered), await CodexAnswerer().AnswerAsync(request, sender: "phone"));
        Assert.Equal(0, reads);
        Assert.Same(typed, Assert.Single(codex.Typed));
    }

    // #8041 review: the rollout read on is the file the call was found in. Replaced before Enter by another file at that
    // path, even one holding the same bytes, it is not read as the session's: the Enter does not go.
    [Fact]
    public async Task A_Codex_option_is_not_entered_once_its_rollout_is_another_file()
    {
        await AskSizeAsync();
        codex.OnSend = i =>
        {
            if (i != 1) { return; }
            var bytes = File.ReadAllBytes(rollout);
            // Moved aside, not deleted, until the replacement exists: on Linux a deleted file's inode can be given to the next one (#8041 review).
            var aside = rollout + ".aside";
            File.Move(rollout, aside);
            File.WriteAllBytes(rollout, bytes);
            File.Delete(aside);
        };
        var entered = false;
        codex.Entered = _ => entered = true;

        var result = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large));

        Assert.False(entered);
        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
    }

    // #8041 review: the call's words are held to those the client was shown, not only its option labels.
    [Fact]
    public async Task A_Codex_option_is_refused_with_nothing_typed_when_its_question_reads_differently_than_shown()
    {
        await AskSizeAsync();
        var before = File.ReadAllText(rollout);
        // "Size" is only the header ("size" is the id); the arguments are an escaped string, so the token is swapped as it stands.
        File.WriteAllText(rollout, before.Replace("Size", "Wide", StringComparison.Ordinal));
        Assert.NotEqual(before, File.ReadAllText(rollout));

        var result = await CodexAnswerer().AnswerAsync(Request(CodexId, "call_size", Large));

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Empty(codex.Typed);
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

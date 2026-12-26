using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Protocol;
using Xunit;

// Mailbox readers beyond Copilot (PR3), slice A: a doorbell goes into a Claude Code or Codex box only as their reply handoff would type
// there: a positively empty box at idle with no question or dialog, words that fit, and Enter only on a fresh exact read of them.
public sealed class AgentDoorbellComposerTests
{
    const string S = "99999999-9999-4999-8999-999999999994", Ring = "[ab:inbox n=1 run: agent-bridge-host inbox read --session-id x]";

    sealed class Screen(AgentKind agent) : IConsoleInjector
    {
        public string Input = "", Below = "", Hint = "";
        // Codex rows drawn under the input row, inside its box (a blank row, then more of a draft).
        public string[] Under = [];
        public int Width = 120, BlankRows, LagReads;
        // Cursor: the read carries the caret, on the cell after the words the box shows (Claude's first cell under a hint), or Parked.
        public bool Cursor;
        public int? Parked;
        public readonly List<string> Submitted = [];
        public Action? AfterPaste;
        string Shown() => LagReads > 0 && Input.Length > 0 && LagReads-- > 0 ? "" : Input;
        public IReadOnlyList<string> Rows() => Draw(Shown());
        ScreenCell? At(string shown) => Cursor ? new ScreenCell(Parked ?? 2 + shown.Length, agent == AgentKind.Claude ? 3 : 2) : null;
        // An empty Claude box shows its hint (`Try "..."`) where the words would be, until it draws words.
        IReadOnlyList<string> Draw(string input) => agent == AgentKind.Claude
            ? ["\u25CF Done.", "", new string('\u2500', Width), "> " + (input.Length == 0 ? Hint : input), new string('\u2500', Width), "  \u23F5\u23F5 accept edits on", .. Below.Length > 0 ? [Below] : Array.Empty<string>(), .. Enumerable.Repeat("", BlankRows)]
            : ["\u2022 " + new string('d', 118), "", "\u203A " + input, .. Under, "", "  gpt-5 \u00B7 100% context left", input.Length == 0 ? "  ? for shortcuts" : "  \u23CE send", .. Below.Length > 0 ? [Below] : Array.Empty<string>()];
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            var shown = Shown();
            return Task.FromResult(new ConsoleScreen(Draw(shown), null) { Cursor = At(shown) });
        }
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            var send = plan.Sends.Single();
            // As the worker does: the host's fences, then a fresh read held to the rows it expects and every check, then the keys.
            if (plan.Proceed?.Invoke() is not null || plan.Final?.Invoke() is not null)
            { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, "fenced") { SubmitWritten = false }); }
            var rows = Draw(Input);
            if (send.Expect?.Any(e => e.Row >= rows.Count || rows[e.Row].TrimEnd(' ') != e.Text.TrimEnd(' ')) == true || send.Checks?.Any(c => !c.Passes(rows, At(Input))) == true)
            { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, "fenced") { SubmitWritten = false }); }
            // The keys as the injector writes them: Codex takes Ctrl+E and Ctrl+U only as real Ctrl key events, not as characters. Ctrl+E
            // moves the caret to the end; Ctrl+U erases from the line's start to the caret.
            var down = ConsoleKeyInput.Text(send.Text).Where(r => r.KeyDown == 1).Select(r => (r.UnicodeChar, r.VirtualKeyCode, r.ControlKeyState)).ToArray();
            foreach (var (c, vk, ctrl) in down)
            {
                var keyed = agent == AgentKind.Claude || ctrl == 8u && vk == (c == '\u0005' ? 0x45 : 0x55);
                if (c == '\u0005') { if (keyed) { Parked = null; } }
                else if (c == '\u0015') { if (keyed) { var caret = Math.Clamp((Parked ?? 2 + Input.Length) - 2, 0, Input.Length); Input = Input[caret..]; Parked = Parked is null ? null : 2; } }
                else { Input += c; }
            }
            if (send.Text.Length > 0) { AfterPaste?.Invoke(); }
            var enter = send.Submit == SubmitKey.Enter;
            if (enter) { Submitted.Add(Input); Input = ""; }
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "ok")
            { TextWritten = send.Text.Length, TextFingerprint = InjectionResult.Fingerprint(send.Text), SubmitWritten = enter });
        }
    }

    static (CopilotDoorbellComposer, Screen, Action<SessionStatus>) Open(AgentKind agent, SessionStatus status = SessionStatus.Idle, string? question = null, bool agents = true, Action<Func<SessionProcess>>? moved = null, Func<string?>? turn = null, double movedBy = 1)
    {
        var screen = new Screen(agent); var state = status;
        var process = new SessionProcess(7, new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));
        moved?.Invoke(() => process = process with { StartedAt = process.StartedAt!.Value.AddSeconds(movedBy) });
        Session Now() => new() { Id = S, Agent = agent, Status = state, StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new Activity { Turn = turn?.Invoke() }, ProcessId = 7,
            Question = question is null ? null : new Question { Id = "q", Kind = QuestionKind.Approval, Message = question, AskedAt = DateTimeOffset.UnixEpoch } };
        return (new CopilotDoorbellComposer(_ => Now(), _ => process, screen, agents: agents), screen, s => state = s);
    }

    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void An_idle_empty_box_takes_the_doorbell_and_one_Enter_on_its_exact_words(AgentKind agent)
    {
        var (composer, screen, _) = Open(agent);
        Assert.True(composer.CanType(S, Ring));
        Assert.Equal(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        Assert.Equal([Ring], screen.Submitted);
        Assert.Equal("", screen.Input);
    }

    public static TheoryData<AgentKind, string> Refusals => new()
    {
        { AgentKind.Claude, "draft" }, { AgentKind.Codex, "draft" }, { AgentKind.Claude, "working" }, { AgentKind.Codex, "working" },
        { AgentKind.Claude, "question" }, { AgentKind.Claude, "dialog" }, { AgentKind.Codex, "dialog" }, { AgentKind.Claude, "too-long" },
        { AgentKind.Codex, "too-long" }, { AgentKind.Copilot, "copilot" }, { AgentKind.Claude, "paste-fence" },
    };

    // Nothing is typed into a person's words, a turn, a question or a dialog, words that cannot fit, or a Copilot session (its own composer's).
    [Theory, MemberData(nameof(Refusals))]
    public void Anything_but_an_idle_empty_box_types_no_key(AgentKind agent, string why)
    {
        var (composer, screen, _) = Open(agent, why == "working" ? SessionStatus.Working : SessionStatus.Idle, why == "question" ? "Allow?" : null);
        if (why == "draft") { screen.Input = "half a thought"; }
        if (why == "dialog") { screen.Below = agent == AgentKind.Claude ? "  Enter to confirm \u00B7 Esc to cancel" : "  Press enter to confirm or esc to cancel"; }
        var text = why == "too-long" ? Ring + new string('x', 400) : Ring;
        Assert.Equal(why == "paste-fence", composer.CanType(S, text)); // the pre-check itself refuses, not only the fences at the keys
        Assert.Equal(DoorbellKeys.NotTyped, composer.Type(S, text, () => why != "paste-fence", () => true));
        Assert.Equal((why == "draft" ? "half a thought" : "", 0), (screen.Input, screen.Submitted.Count));
    }

    // Enter is pressed only on the box reading back exactly the doorbell; words added after the paste keep it unsent, and they are not ours.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void Words_added_after_the_paste_get_no_Enter_and_are_never_submitted_as_ours(AgentKind agent)
    {
        var (composer, screen, _) = Open(agent);
        screen.AfterPaste = () => screen.Input += " and mine";
        Assert.NotEqual(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        Assert.Empty(screen.Submitted);
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        Assert.Empty(screen.Submitted);
    }

    // #6401 / #6694: a person's key lands right after a ring's paste, and then another agent's ring arrives. The first ring gets no Enter,
    // the second types nothing into the box the person is now editing, and no recovery submits it: the box keeps both and nothing is sent.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void A_persons_key_after_the_paste_and_a_second_agents_ring_send_nothing_and_type_nothing_more(AgentKind agent)
    {
        var (composer, screen, _) = Open(agent);
        screen.AfterPaste = () => { screen.Input += "k"; screen.AfterPaste = null; };
        Assert.NotEqual(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        const string Second = "[ab:inbox n=1 run: agent-bridge-host inbox read --session-id y]";
        Assert.False(composer.CanType(S, Second));
        Assert.Equal(DoorbellKeys.NotTyped, composer.Type(S, Second, () => true, () => true));
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        Assert.False(composer.ReenterOwn(S, Ring, () => true));
        Assert.Equal((Ring + "k", 0), (screen.Input, screen.Submitted.Count));
    }

    // A refused Enter keeps the pasted words owned, so the doorbell's own recovery may submit exactly them once, and nothing else.
    [Fact]
    public void A_refused_Enter_keeps_the_words_owned_for_one_exact_recovery_Enter()
    {
        var (composer, screen, _) = Open(AgentKind.Claude);
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false));
        Assert.Equal((Ring, 0), (screen.Input, screen.Submitted.Count));
        Assert.True(composer.SubmitOwnPrefix(S, Ring, () => true));
        Assert.Equal([Ring], screen.Submitted);
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
    }

    // #8543 review: owned words (their Enter refused) that the person submitted themselves started a turn; the same line back in the box
    // after it (interrupted and restored, or recalled with Up) is theirs, so recovery presses no Enter on it and releases the ownership.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void Owned_words_back_in_the_box_after_a_new_turn_get_no_recovery_Enter(AgentKind agent)
    {
        string? turn = "t1";
        var (composer, screen, _) = Open(agent, turn: () => turn);
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false));
        turn = "t2"; // the person sent the line; the turn ended and the line is back in the box
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        turn = "t1"; Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); // released, not merely fenced
        Assert.False(composer.ReenterOwn(S, Ring, () => true));
        Assert.Empty(screen.Submitted); Assert.Equal(Ring, screen.Input);
    }

    // #8543 review: the turn changes after the owned recovery's screen read, right before its Enter: the fence holds the paste's turn.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void A_turn_begun_during_owned_recovery_gets_no_Enter_and_releases_the_words(AgentKind agent)
    {
        string? turn = "t1";
        var (composer, screen, _) = Open(agent, turn: () => turn);
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false));
        Assert.NotEqual(true, composer.SubmitOwnPrefix(S, Ring, () => { turn = "t2"; return true; }));
        turn = "t1"; Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        Assert.Empty(screen.Submitted); Assert.Equal(Ring, screen.Input);
    }

    // #8543 review: words whose Enter went but which Claude left in its box (absorbed) are entered once more on a fresh exact read, as
    // Copilot's are; Claude has no own-text clear, so without this a probe left there could never be recovered. Nothing else gets a key.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void Words_whose_Enter_was_absorbed_are_entered_again_only_on_an_exact_read(AgentKind agent)
    {
        var (composer, screen, _) = Open(agent);
        Assert.False(composer.ReenterOwn(S, Ring, () => true)); // nothing entered yet
        Assert.Equal(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        screen.Input = Ring; Assert.False(composer.ReenterOwn(S, "other", () => true)); Assert.False(composer.ReenterOwn(S, Ring, () => false));
        Assert.Single(screen.Submitted);
        Assert.True(composer.ReenterOwn(S, Ring, () => true));
        Assert.Equal([Ring, Ring], screen.Submitted);
        screen.Input = Ring + " and more"; Assert.False(composer.ReenterOwn(S, Ring, () => true));
        Assert.Equal(2, screen.Submitted.Count);
    }

    // #8543 review: the agent took the doorbell (a new turn started) and the person recalled that line (Up): it is theirs now, and the
    // `entered` evidence from before that turn presses no Enter on it, then or later.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void Words_recalled_after_the_agent_took_them_get_no_Enter(AgentKind agent)
    {
        string? turn = "t1";
        var (composer, screen, _) = Open(agent, turn: () => turn);
        Assert.Equal(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        turn = "t2"; // consumed: its prompt started a turn
        screen.Input = Ring; // recalled by the person
        Assert.False(composer.ReenterOwn(S, Ring, () => true));
        turn = "t1"; Assert.False(composer.ReenterOwn(S, Ring, () => true)); // the evidence is retired, not merely fenced
        Assert.Single(screen.Submitted); Assert.Equal(Ring, screen.Input);
    }

    // #8543 review Gz5rd: the turn changes after recovery's screen read, right before its Enter (the person recalled the line meanwhile):
    // the Enter fence holds the saved turn again, so no key goes, and the evidence is retired.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void A_turn_begun_during_recovery_gets_no_Enter_and_retires_the_evidence(AgentKind agent)
    {
        string? turn = "t1";
        var (composer, screen, _) = Open(agent, turn: () => turn);
        Assert.Equal(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        screen.Input = Ring;
        Assert.NotEqual(true, composer.ReenterOwn(S, Ring, () => { turn = "t2"; return true; }));
        turn = "t1"; Assert.False(composer.ReenterOwn(S, Ring, () => true));
        Assert.Single(screen.Submitted); Assert.Equal(Ring, screen.Input);
    }

    // The idle proof is held again at the paste's own fence: a turn starting between the look and the keys types nothing.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void A_turn_starting_right_before_the_paste_types_no_key(AgentKind agent)
    {
        var (composer, screen, set) = Open(agent);
        Assert.Equal(DoorbellKeys.NotTyped, composer.Type(S, Ring, () => { set(SessionStatus.Working); return true; }, () => true));
        Assert.Equal(("", 0), (screen.Input, screen.Submitted.Count));
    }

    // Fresh at the keys: a draft drawn between the look and the paste fails the expected rows, so nothing is typed into it.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void A_draft_drawn_right_before_the_paste_gets_no_key(AgentKind agent)
    {
        var (composer, screen, _) = Open(agent);
        Assert.Equal(DoorbellKeys.NotTyped, composer.Type(S, Ring, () => { screen.Input = "mine"; return true; }, () => true));
        Assert.Equal(("mine", 0), (screen.Input, screen.Submitted.Count));
    }

    // Enter needs one exact row, so a doorbell that would wrap in a narrow window is never pasted.
    [Fact]
    public void A_doorbell_that_would_wrap_in_a_narrow_Claude_window_is_never_pasted()
    {
        var (composer, screen, _) = Open(AgentKind.Claude);
        (screen.Width, screen.BlankRows) = (Ring.Length + 3, 4); // room for a second row below, so only the one-row rule refuses
        Assert.Equal((false, (bool?)false), (composer.CanType(S, Ring), composer.Fits(S, Ring)));
        Assert.Equal(DoorbellKeys.NotTyped, composer.Type(S, Ring, () => true, () => true));
        screen.Width = Ring.Length + 5;
        Assert.Equal((true, (bool?)true), (composer.CanType(S, Ring), composer.Fits(S, Ring)));
    }

    // Off unless asked: a guard built without `agents` types nothing into a Claude or Codex box, as before this slice.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void Without_agents_the_guard_types_nothing_into_Claude_or_Codex(AgentKind agent)
    {
        var (composer, screen, _) = Open(agent, agents: false);
        Assert.False(composer.CanType(S, Ring));
        Assert.Equal(DoorbellKeys.NotTyped, composer.Type(S, Ring, () => true, () => true));
        Assert.Equal(("", 0), (screen.Input, screen.Submitted.Count));
    }

    // The agent may not have drawn the paste yet: an empty first read is waited out, not taken as lost.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void A_paste_not_drawn_at_the_first_read_is_waited_for_and_then_submitted(AgentKind agent)
    {
        var (composer, screen, _) = Open(agent);
        screen.AfterPaste = () => screen.LagReads = 2;
        Assert.Equal(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        Assert.Equal([Ring], screen.Submitted);
    }

    // #8328 review P1: Claude's hint stays on screen until it draws the paste. Read without the caret it looked like someone's words,
    // so the wait ended on the first read, no Enter followed and the ring sat in the box. Read with the caret it is still an empty box.
    // The same wait covers a blank row whose caret has moved before the words are drawn.
    [Theory, InlineData("Try \"fix lint errors\"", null), InlineData("", 9)]
    public void A_Claude_box_not_yet_showing_the_paste_is_waited_out_and_the_ring_gets_its_one_Enter(string hint, int? caretAfterPaste)
    {
        var (composer, screen, _) = Open(AgentKind.Claude);
        (screen.Hint, screen.Cursor) = (hint, true);
        Assert.True(composer.CanType(S, Ring));
        screen.AfterPaste = () => (screen.LagReads, screen.Parked) = (3, caretAfterPaste);
        Assert.Equal(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        Assert.Equal([Ring], screen.Submitted);
    }

    // A hint that outlasts the wait gets no Enter, and words never seen in the box are not kept as ours (a whole read without them
    // is Lost, as for a blank box): if they are drawn later, nothing of ours submits them.
    [Fact]
    public void A_Claude_hint_that_outlasts_the_wait_gets_no_Enter_and_no_owned_words()
    {
        var (composer, screen, _) = Open(AgentKind.Claude);
        (screen.Hint, screen.Cursor) = ("Try \"fix lint errors\"", true);
        screen.AfterPaste = () => screen.LagReads = int.MaxValue;
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => true));
        Assert.Empty(screen.Submitted);
        screen.LagReads = 0; // drawn at last
        Assert.Equal(false, composer.SubmitOwnPrefix(S, Ring, () => true));
        Assert.Equal((Ring, 0), (screen.Input, screen.Submitted.Count));
    }

    // Only Claude's own hint under a caret on the first cell is an empty box. A suggested prompt reads as a person's draft (it cannot
    // be told from one), and so does a blank row whose caret is parked further in: neither is typed into, with or without the caret.
    [Theory, InlineData("fix the failing test", null), InlineData("", 9), InlineData("Try \"fix lint errors\"", 9)]
    public void A_suggested_prompt_or_a_parked_caret_is_never_an_empty_Claude_box(string shown, int? parked)
    {
        var (composer, screen, _) = Open(AgentKind.Claude);
        (screen.Hint, screen.Cursor, screen.Parked) = (shown, true, parked);
        Assert.False(composer.CanType(S, Ring));
        Assert.Equal(DoorbellKeys.NotTyped, composer.Type(S, Ring, () => true, () => true));
        Assert.Equal(("", 0), (screen.Input, screen.Submitted.Count));
    }

    // The Enter's own fence holds idle again: a turn starting after the readback sends no Enter, and the words stay owned for one exact
    // recovery Enter once the session is idle.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void A_turn_starting_right_before_the_Enter_sends_none_and_keeps_the_words_owned(AgentKind agent)
    {
        var (composer, screen, set) = Open(agent);
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => { set(SessionStatus.Working); return true; }));
        Assert.Equal((Ring, 0), (screen.Input, screen.Submitted.Count));
        Assert.Equal(false, composer.SubmitOwnPrefix(S, Ring, () => true)); // still working: refused, kept
        set(SessionStatus.Idle);
        Assert.Equal(true, composer.SubmitOwnPrefix(S, Ring, () => true));
        Assert.Equal([Ring], screen.Submitted);
    }

    // #8346 (P0): a ring cut short in the paste owns no words, so its Enter recovery refuses; the clear is what unparks the lane. Only a
    // start of its own line on one row of this incarnation's idle box is cleared, with Ctrl+U and never Enter.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void A_doorbell_cut_short_in_the_paste_is_cleared_and_nothing_else_is(AgentKind agent)
    {
        Func<SessionProcess>? move = null;
        // #9654 review: past StartSlack, so the journaled ring is another incarnation's (a same-run fence keeps the exact +1 s).
        var (composer, screen, set) = Open(agent, moved: m => move = m, movedBy: 2);
        screen.Cursor = true;
        var start = Ring[..20]; var mine = (7, new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero).UtcTicks);
        Assert.False(composer.ClearOwn(S, Ring, () => true, mine)); // an empty box
        screen.Input = "a person's words"; Assert.False(composer.ClearOwn(S, Ring, () => true, mine));
        screen.Input = Ring + " and more"; Assert.False(composer.ClearOwn(S, Ring, () => true, mine));
        screen.Input = start;
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); // the Enter recovery owns nothing here
        Assert.False(composer.ClearOwn(S, Ring, () => true, (7, mine.Item2 + TimeSpan.FromSeconds(2).Ticks))); // another incarnation's ring
        Assert.False(composer.ClearOwn(S, Ring, () => false, mine)); // the fence
        set(SessionStatus.Working); Assert.False(composer.ClearOwn(S, Ring, () => true, mine)); set(SessionStatus.Idle);
        screen.Below = agent == AgentKind.Claude ? "  Enter to confirm \u00B7 Esc to cancel" : "  Press enter to confirm or esc to cancel";
        Assert.False(composer.ClearOwn(S, Ring, () => true, mine)); screen.Below = "";
        Assert.Equal(start, screen.Input);
        Assert.Equal(true, composer.ClearOwn(S, Ring, () => true, mine));
        Assert.Equal(("", 0), (screen.Input, screen.Submitted.Count));
        screen.Input = start; move!();
        Assert.False(composer.ClearOwn(S, Ring, () => true, mine)); // the process restarted since the ring
        Assert.Equal(start, screen.Input);
    }

    // #8939: a ring's incarnation is journaled; a restarted host re-estimates the same process's start up to about a second off. Within
    // SessionProcess.StartSlack it is still this incarnation's ring and is cleared; past it the ring is another process's and is refused.
    [Theory]
    [InlineData(AgentKind.Claude, 400, true)]
    [InlineData(AgentKind.Codex, -400, true)]
    [InlineData(AgentKind.Claude, 1500, false)]
    public void A_ring_journaled_before_a_restart_that_re_estimates_the_start_is_cleared_only_within_the_slack(AgentKind agent, int offsetMs, bool same)
    {
        var (composer, screen, _) = Open(agent);
        screen.Cursor = true;
        var start = Ring[..20]; screen.Input = start;
        var ring = (7, new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero).AddMilliseconds(offsetMs).UtcTicks);
        Assert.Equal(same, composer.ClearOwn(S, Ring, () => true, ring));
        Assert.Equal(same ? "" : start, screen.Input);
    }

    // #9654 review: a damaged journal can hold a start outside DateTime's range; it is never this incarnation's ring, and never throws.
    [Fact]
    public void A_ring_journaled_with_an_out_of_range_start_is_refused_without_throwing()
    {
        var (composer, screen, _) = Open(AgentKind.Claude);
        screen.Cursor = true;
        var start = Ring[..20]; screen.Input = start;
        var at = new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        foreach (var ticks in new[] { at + long.MinValue, -1L, long.MaxValue })
        {
            Assert.False(composer.ClearOwn(S, Ring, () => true, (7, ticks)));
            Assert.Equal(start, screen.Input);
        }
    }

    // #8354 review: a space typed after the ring's start is not the ring's (the trim hides it; the cursor past it shows it), a cursor
    // that cannot be read proves no boundary, and a Codex draft under a blank row is part of the box: none of them is cleared.
    [Theory, InlineData(AgentKind.Claude, "space"), InlineData(AgentKind.Codex, "space"), InlineData(AgentKind.Claude, "no-cursor"),
     InlineData(AgentKind.Codex, "no-cursor"), InlineData(AgentKind.Codex, "below-blank")]
    public void Words_past_the_rings_start_are_never_cleared(AgentKind agent, string why)
    {
        var (composer, screen, _) = Open(agent);
        var start = Ring[..20];
        (screen.Cursor, screen.Input) = (why != "no-cursor", why == "space" ? start + " " : start);
        if (why == "below-blank") { screen.Under = ["", "  a person's words"]; }
        Assert.False(composer.ClearOwn(S, Ring, () => true));
        Assert.Equal((why == "space" ? start + " " : start, 0), (screen.Input, screen.Submitted.Count));
    }

    // #8354 review (Gb0KR): with the caret moved back over a space a person typed after the ring's start, the screen cannot tell that space
    // from none. Only what lies before the caret is erased, the ring's start the guard proved, so the person's space after it survives.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void With_the_caret_moved_only_the_rings_start_before_it_is_cleared(AgentKind agent)
    {
        var (composer, screen, _) = Open(agent);
        var start = Ring[..20];
        (screen.Cursor, screen.Parked, screen.Input) = (true, 2 + start.Length, start + " ");
        // The keys went (never false); whether the box then reads empty is how the agent draws a lone space: Claude's trims, Codex's shows a draft.
        Assert.NotEqual(false, composer.ClearOwn(S, Ring, () => true));
        Assert.Equal((" ", 0), (screen.Input, screen.Submitted.Count));
    }

    // #8354 review: a paste cut short just after one of the ring's own spaces is still the ring's, so it is cleared, not parked.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public void A_ring_start_ending_in_its_own_space_is_cleared(AgentKind agent)
    {
        var (composer, screen, _) = Open(agent);
        (screen.Cursor, screen.Input) = (true, Ring[..10]);
        Assert.True(composer.ClearOwn(S, Ring, () => true));
        Assert.Equal(("", 0), (screen.Input, screen.Submitted.Count));
    }

    // Without `agents` nothing is keyed into a Claude or Codex box, a clear included.
    [Fact]
    public void Without_agents_no_clear_is_keyed_into_a_Claude_box()
    {
        var (composer, screen, _) = Open(AgentKind.Claude, agents: false);
        screen.Input = Ring[..20];
        Assert.False(composer.ClearOwn(S, Ring, () => true));
        Assert.Equal(Ring[..20], screen.Input);
    }

    // A turn or dialog drawn between the look and the keys fails the worker's fresh checks; a process change fails the bound process.
    [Theory, InlineData("turn"), InlineData("dialog"), InlineData("process")]
    public void A_change_drawn_at_the_paste_types_no_key(string what)
    {
        Func<SessionProcess>? move = null;
        var (composer, screen, _) = Open(AgentKind.Claude, moved: m => move = m);
        Assert.Equal(DoorbellKeys.NotTyped, composer.Type(S, Ring, () =>
        {
            if (what == "turn") { screen.Below = "  \u273B Thinking\u2026 (esc to interrupt)"; }
            if (what == "dialog") { screen.Below = "  Enter to confirm \u00B7 Esc to cancel"; }
            if (what == "process") { move!(); }
            return true;
        }, () => true));
        Assert.Equal(("", 0), (screen.Input, screen.Submitted.Count));
    }
}
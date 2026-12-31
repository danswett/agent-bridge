using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Protocol;

// DimSuggestion is a Claude session this host started, AdoptedDimSuggestion one it did not (adopted or manual), whose
// suggestions follow the person's own settings. StaleIdleTurn is a transcript that already reads idle while the screen
// still shows the turn's interrupt footer (#5922).
public enum ComposerFault { None, EnterSwallowed, PickerOpen, ScreenChangePartway, DimSuggestion, AdoptedDimSuggestion, ForeignParagraph, UnreadableScreen, StaleIdleTurn, SameRowEdit, SpaceEdit, BlankRow, IndentedContinuation }

// A composer that behaves like the agent's: typed text shows in its box, an Enter it takes clears the box and the agent
// records the prompt, and a send whose fence no longer reads types nothing, as the worker does. The fault fires once, at
// the moment it does live; Settle() is the next safe point, when transient screens (a turn, a picker, a lost console) clear.
// environment is what the agent was started with: null for a session the host did not start.
sealed class ComposerConsole(AgentKind agent, string transcript, ComposerFault fault, IReadOnlyDictionary<string, string?>? environment = null, int width = 100)
    : IConsoleInjector, IAgentHaBridgeProbe, ITargetGuard
{
    public const string Foreign = "a paragraph the person typed";
    static readonly string Rule = new('─', 60);

    public string Box { get; private set; } = "";
    // What Copilot's empty box draws in place of words (Dec 16: an idle box read as holding words).
    public string Hint { get; init; } = "";
    public string HostTyped { get; private set; } = "";
    public List<string> Recorded { get; } = [];
    public List<SubmitKey> Submits { get; } = [];
    // #6110, as Copilot CLI 1.0.122 draws: Lag screen reads after each paste show only part of it.
    public int Lag { get; set; }

    bool armed = fault != ComposerFault.None;
    bool working, picker, unreadable, turn = fault == ComposerFault.StaleIdleTurn;
    int second = 20, lagging, undrawn;

    public void Settle() => working = picker = unreadable = turn = false;

    public void Draft(string words) => Box = words;

    // A Copilot turn running until the next safe point: the transcript starts it and the footer shows it (#6154).
    public void Work()
    {
        working = true;
        Fixture.Append(transcript, Copilot.TurnStart(second++));
    }

    // A Copilot question card (a permission request) open until the next safe point; the footer stops reading as the plain prompt.
    public void Ask()
    {
        picker = true;
        Fixture.Append(transcript, Copilot.Event("permission.requested", new { requestId = "r", permissionRequest = new { kind = "shell" } }, second++));
    }

    // The next reads show the box half drawn, as a redraw after a turn does.
    public void Redraw(int reads) => (lagging, undrawn) = (reads, Box.Length / 2);

    // Claude Code draws its suggestion unless its documented switch, which wins over promptSuggestionEnabled, is false in
    // its environment (code.claude.com/docs/en/interactive-mode#turn-prompt-suggestions-off).
    bool Suggests => fault is ComposerFault.DimSuggestion or ComposerFault.AdoptedDimSuggestion
        && !(environment is not null && environment.TryGetValue("CLAUDE_CODE_ENABLE_PROMPT_SUGGESTION", out var on)
            && string.Equals(on, "false", StringComparison.OrdinalIgnoreCase));

    // Claude Code's ruled prompt, Codex's prompt line and Copilot CLI's bordered box, as the agents drew them. Claude's dim
    // suggestion is drawn as plain text because ConsoleScreen carries no cell attributes, so the worker cannot tell it from
    // typed words: the console's legacy attributes have no faint bit to return.
    string[] Rows(string? drawn = null) =>
        turn && Draw(drawn) is var rows ? [.. rows[..^1], rows[^1] + " · esc to interrupt"] : Draw(drawn);

    string[] Draw(string? drawn)
    {
        var lines = (drawn ?? (Box.Length == 0 && agent == AgentKind.Copilot ? Hint : Box)).Split('\n');
        var frame = environment?.GetValueOrDefault("COPILOT_PROMPT_FRAME") != "0";
        if (agent == AgentKind.Claude)
        {
            var first = Box.Length > 0 ? "> " + lines[0] : Suggests ? "> Try \"fix lint errors\"" : ">";
            return ["> plan it", "", "● Planned.", "", Rule, first, .. lines.Skip(1).Select(line => "  " + line), Rule,
                working ? "  ✻ Thinking… (esc to interrupt)" : "  ⏵⏵ auto mode on (shift+tab to cycle)"];
        }
        if (agent == AgentKind.Codex)
        {
            return ["› fix it", "", "• Fixed.", "", Box.Length == 0 ? "› Ask Codex to do anything" : "› " + lines[0], .. lines.Skip(1), "",
                "  GPT-6.1-Sol default · ~\\repo · Fix it", working ? "  • Working (1s • esc to interrupt)" : Box.Length == 0
                    ? "  ? for shortcuts                                1 warning · f2 to view" : "                                                1 warning · f2 to view"];
        }
        // CLI 1.0.127's plain box cuts a word longer than a row one cell short of the rule's columns (seen live at 80 columns).
        var columns = width - (frame ? 4 : 5);
        var wrapped = lines.SelectMany(line => Wrap(line + " ", columns)).ToList();
        string[] rows = [.. Enumerable.Repeat("", 8), frame ? "\u257B" + new string('\u2584', width - 1) : new string('\u2500', width), .. wrapped.Skip(wrapped.Count - Math.Max(3, (30 - 4) / 2)).Select((s, i) => (frame ? "\u2503 " : i == 0 ? "\u276F " : "  ") + s),
            frame ? "\u2579" + new string('\u2580', width - 1) : new string('\u2500', width), .. picker ? ["  #5301 Lane handoff for Claude and Codex", "  #5302 Lane recovery"] : Array.Empty<string>(),
            working ? " Working \u00B7 esc interrupt" : Box.Length == 0 ? " Interactive \u00B7 / commands \u00B7 ? help" : " Interactive \u00B7 @ files \u00B7 # issues"];
        return rows.Length <= 30 ? [.. rows, .. Enumerable.Repeat("", 30 - rows.Length)] : rows[^30..];
    }

    // Copilot CLI 1.0.122's `DUe`: each line with a space added, broken after its last space that fits (a space at the edge
    // stays on its row), a word too long for a row cut. The box shows its last max(3, (height - 4) / 2) rows (`Ne`).
    static IEnumerable<string> Wrap(string line, int columns)
    {
        for (int cut; line.Length > columns; line = line[(cut > 0 ? cut : columns)..])
        {
            cut = line[columns] == ' ' ? columns + 1 : line.LastIndexOf(' ', columns - 1) + 1;
            yield return line[..(cut > 0 ? cut : columns)];
        }
        yield return line;
    }

    // As the worker reports a window it cannot read: a screen with no rows and the reason, never an exception.
    public Task<ConsoleScreen> ReadScreenAsync(int pid, CancellationToken ct = default) =>
        Task.FromResult(unreadable ? new ConsoleScreen(null, WorkerInjector.Explain("output", 6))
            : new ConsoleScreen([.. Rows(lagging-- > 0 ? Box[..^undrawn] : null).Select(Worker.Read)], null) { Cursor = Cursor() });

    // As the worker: Proceed, then for each send the attached worker's Final ("ready", "go"; #5993) and its Expect and
    // Checks against the screen as it is at that send. A send held to
    // the screen reads the window first, so one that no longer reads fails there (Injector Send/Window, "fail output"):
    // nothing typed if it is the first to write, else the keys before it stay and nothing after goes.
    public Task<InjectionResult> InjectAsync(int pid, KeyPlan plan, CancellationToken ct = default)
    {
        if (plan.Proceed?.Invoke() is { } stop) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, stop)); }
        var evidence = new WorkerInjector.ReplyWriteEvidence(plan);
        var wrote = false;
        for (var i = 0; i < plan.Sends.Count; i++)
        {
            var send = plan.Sends[i];
            Attaching?.Invoke(send);
            if (plan.Final?.Invoke() is { } why)
            {
                return Task.FromResult(!wrote ? new InjectionResult(InjectionStatus.NothingTyped, $"stopped before typing: {why}")
                    : evidence.Apply(new(InjectionStatus.Interrupted, $"stopped part way: {why}")));
            }
            var rows = Rows();
            if (unreadable && ((send.Expect ?? []).Count > 0 || (send.Checks ?? []).Count > 0))
            {
                return Task.FromResult(wrote ? evidence.Apply(new(InjectionStatus.Interrupted, "the injector failed while typing (output error 6)"))
                    : new InjectionResult(InjectionStatus.NothingTyped, WorkerInjector.Explain("output", 6)));
            }
            if ((send.Expect ?? []).Any(r => r.Row >= rows.Length || Worker.Read(rows[r.Row]) != Worker.Read(r.Text))
                || (send.Checks ?? []).Any(c => !c.Passes(rows, Cursor())))
            {
                return Task.FromResult(!wrote ? new InjectionResult(InjectionStatus.NothingTyped, WorkerInjector.ScreenChanged)
                    : evidence.Apply(new(InjectionStatus.Interrupted, WorkerInjector.ScreenChangedPartway)));
            }
            if (send.Text.Length > 0)
            {
                evidence.Read($"writing {i}");
                Box += send.Text;
                HostTyped += send.Text;
                (lagging, undrawn) = (Lag, send.Text.Length / 2);
                wrote = true;
                evidence.Read($"wrote {i}");
                AfterText(send.Text);
            }
            if (send.Submit != SubmitKey.None)
            {
                evidence.Read($"writing {i} {send.Submit.ToString().ToLowerInvariant()}");
                wrote = true;
                evidence.Read($"wrote {i}");
                Submit(send.Submit);
            }
        }
        return Task.FromResult(evidence.Apply(new(InjectionStatus.Typed, "")));
    }

    void AfterText(string text)
    {
        if (!armed) { return; }
        switch (fault)
        {
            case ComposerFault.ScreenChangePartway: working = true; break;
            case ComposerFault.PickerOpen when text.Contains('#'): picker = true; break;
            case ComposerFault.ForeignParagraph: Box += "\n\n" + Foreign; break;
            case ComposerFault.SameRowEdit: Box = "X" + Box[1..]; break;
            case ComposerFault.SpaceEdit: Box = Box[..^1] + " " + Box[^1..]; break;
            case ComposerFault.BlankRow: Box = Box[..1] + "\n\n" + Box[1..]; break;
            case ComposerFault.IndentedContinuation:
                var at = agent == AgentKind.Copilot && Box.Length > width - 4 ? Wrap(Box + " ", width - 4).First().Length : 56;
                Box = Box[..at] + "\n " + Box[at..]; break;
            case ComposerFault.UnreadableScreen: unreadable = true; break;
            default: return;
        }
        armed = false;
    }

    void Submit(SubmitKey key)
    {
        Submits.Add(key);
        // A real Ctrl+U (#8504, Codex) from the cursor at the box's end empties it and submits nothing.
        if (key == SubmitKey.Clear) { Box = ""; return; }
        // An open picker takes Enter or Tab as "select": the highlighted item replaces what was typed from the '#', so the
        // box no longer holds the host's words and nothing is recorded. A swallowed Enter leaves the box as it was.
        if (picker && key is SubmitKey.Enter or SubmitKey.Tab)
        {
            picker = false;
            Box = Box[..Box.LastIndexOf('#')] + "#5301 ";
            return;
        }
        if (armed && fault == ComposerFault.EnterSwallowed) { armed = false; return; }
        if (SwallowEnter) { SwallowEnter = false; return; }
        if (Then is { } then) { Then = null; Box += then; }
        // A turn still running does not take the prompt, so the host's words stay in the box unrecorded.
        if (Box.Length == 0 || turn) { return; }
        var taken = Box;
        var entry = agent switch
        {
            AgentKind.Claude => ClaudePrompt(taken, second++),
            AgentKind.Codex => Codex.Event(new { type = "item_completed", item = new { type = "UserMessage",
                content = new object[] { new { type = "text", text = taken, text_elements = Array.Empty<object>() } } } }, second++),
            // Copilot CLI records a Ctrl+Q prompt as queued (docs/host-replies.md).
            _ when key == SubmitKey.Queue => Copilot.Event("user.message", new { content = taken, attachments = Array.Empty<object>(), delivery = "queued" }, second++),
            _ => Copilot.User(taken, second++),
        };
        void Record() { Recorded.Add(taken); Fixture.Append(transcript, entry); }
        if (LateRecord is { } late) { LateRecord = null; late(Record); } else { Record(); }
        Box = "";
    }

    public Action<Action>? LateRecord { get; set; }

    // Runs as the worker attaches for each send, after Proceed and before its Final (#6814).
    public Action<KeySend>? Attaching { get; set; }

    // Words the person types after the host's and before the Enter is taken: the agent records both as one prompt.
    public string? Then { get; set; }

    // #8003: the worker reports the console cursor. Claude's sits on its box's first cell when the box is empty (whatever it
    // shows there) and after the last character typed otherwise; Claude draws its first input row at row 5 here.
    public bool ReportsCursor { get; set; }

    ScreenCell? Cursor() => !ReportsCursor || agent != AgentKind.Claude || unreadable ? null
        : CaretHome ? new ScreenCell(2, 5)
        : Box.Split('\n') is var lines ? new ScreenCell(2 + lines[^1].Length, 5 + lines.Length - 1) : null;

    // The person moved the caret to the start of their draft (Home): the cursor alone then looks like an empty box's.
    public bool CaretHome { get; set; }

    // Swallows the next Enter whatever the fault, for a fault that is not itself a swallowed Enter.
    public bool SwallowEnter { get; set; }

    static string ClaudePrompt(string text, int s)
    {
        var e = JsonNode.Parse(Claude.User(text, s))!.AsObject();
        e["promptSource"] = "typed";
        return e.ToJsonString();
    }

    public string? Active() => null;
    public string? Refuse(int pid) => null;
}

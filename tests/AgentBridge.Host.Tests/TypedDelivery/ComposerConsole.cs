using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Protocol;

public enum ComposerFault { None, EnterSwallowed, PickerOpen, ScreenChangePartway, DimSuggestion, ForeignParagraph, UnreadableScreen }

// A composer that behaves like the agent's: typed text shows in its box, an Enter it takes clears the box and the agent
// records the prompt, and a send whose fence no longer reads types nothing, as the worker does. The fault fires once, at
// the moment it does live; Settle() is the next safe point, when transient screens (a turn, a picker, a lost console) clear.
sealed class ComposerConsole(AgentKind agent, string transcript, ComposerFault fault) : IConsoleInjector, IAgentHaBridgeProbe, ITargetGuard
{
    public const string Foreign = "a paragraph the person typed";
    const int Width = 100;
    static readonly string Rule = new('─', 60);

    public string Box { get; private set; } = "";
    public string HostTyped { get; private set; } = "";
    public List<string> Recorded { get; } = [];

    bool armed = fault != ComposerFault.None;
    bool working, picker, unreadable;
    int second = 20;

    public void Settle() => working = picker = unreadable = false;

    // Claude Code's ruled prompt, Codex's prompt line and Copilot CLI's bordered box, as the agents drew them.
    string[] Rows()
    {
        var lines = Box.Split('\n');
        if (agent == AgentKind.Claude)
        {
            var first = Box.Length > 0 ? "> " + lines[0] : fault == ComposerFault.DimSuggestion ? "> Try \"fix lint errors\"" : ">";
            return ["> plan it", "", "● Planned.", "", Rule, first, .. lines.Skip(1), Rule,
                working ? "  ✻ Thinking… (esc to interrupt)" : "  ⏵⏵ auto mode on (shift+tab to cycle)"];
        }
        if (agent == AgentKind.Codex)
        {
            return ["› fix it", "", "• Fixed.", "", Box.Length == 0 ? "› Ask Codex to do anything" : "› " + lines[0], .. lines.Skip(1), "",
                "  GPT-6.1-Sol default · ~\\repo · Fix it", working ? "  • Working (1s • esc to interrupt)" : Box.Length == 0
                    ? "  ? for shortcuts                                1 warning · f2 to view" : "                                                1 warning · f2 to view"];
        }
        var columns = Width - 4;
        var wrapped = lines.SelectMany(line => line.Length == 0 ? [""] : Enumerable.Range(0, (line.Length + columns - 1) / columns)
            .Select(i => line.Substring(i * columns, Math.Min(columns, line.Length - i * columns))));
        string[] rows = [.. Enumerable.Repeat("", 8), "\u257B" + new string('\u2584', Width - 1), .. wrapped.Select(s => "\u2503 " + s),
            "\u2579" + new string('\u2580', Width - 1), .. picker ? ["  #5301 Lane handoff for Claude and Codex", "  #5302 Lane recovery"] : Array.Empty<string>(),
            working ? " Working \u00B7 esc interrupt" : Box.Length == 0 ? " Interactive \u00B7 / commands \u00B7 ? help" : " Interactive \u00B7 @ files \u00B7 # issues"];
        return rows.Length <= 30 ? [.. rows, .. Enumerable.Repeat("", 30 - rows.Length)] : rows[^30..];
    }

    public Task<ConsoleScreen> ReadScreenAsync(int pid, CancellationToken ct = default) =>
        unreadable ? throw new IOException("the console screen could not be read") : Task.FromResult(new ConsoleScreen([.. Rows().Select(Worker.Read)], null));

    // As the worker: Proceed, then each send's Expect and Checks against the screen as it is at that send.
    public Task<InjectionResult> InjectAsync(int pid, KeyPlan plan, CancellationToken ct = default)
    {
        if (plan.Proceed?.Invoke() is { } stop) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, stop)); }
        if (unreadable) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, WorkerInjector.ScreenChanged)); }
        var evidence = new WorkerInjector.ReplyWriteEvidence(plan);
        for (var i = 0; i < plan.Sends.Count; i++)
        {
            var send = plan.Sends[i];
            var rows = Rows();
            if ((send.Expect ?? []).Any(r => r.Row >= rows.Length || Worker.Read(rows[r.Row]) != Worker.Read(r.Text))
                || (send.Checks ?? []).Any(c => !c.Passes(rows)))
            {
                return Task.FromResult(i == 0 ? new InjectionResult(InjectionStatus.NothingTyped, WorkerInjector.ScreenChanged)
                    : evidence.Apply(new(InjectionStatus.Interrupted, WorkerInjector.ScreenChangedPartway)));
            }
            if (send.Text.Length > 0)
            {
                evidence.Read($"writing {i}");
                Box += send.Text;
                HostTyped += send.Text;
                evidence.Read($"wrote {i}");
                AfterText(send.Text);
            }
            if (send.Submit != SubmitKey.None)
            {
                evidence.Read($"writing {i} {send.Submit.ToString().ToLowerInvariant()}");
                evidence.Read($"wrote {i}");
                Submit();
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
            case ComposerFault.UnreadableScreen: unreadable = true; break;
            default: return;
        }
        armed = false;
    }

    void Submit()
    {
        // An open picker takes Enter as "select"; a swallowed Enter leaves the box as it was. Neither records anything.
        if (picker) { picker = false; return; }
        if (armed && fault == ComposerFault.EnterSwallowed) { armed = false; return; }
        if (Box.Length == 0) { return; }
        Recorded.Add(Box);
        Fixture.Append(transcript, agent switch
        {
            AgentKind.Claude => ClaudePrompt(Box, second++),
            AgentKind.Codex => Codex.Event(new { type = "item_completed", item = new { type = "UserMessage",
                content = new object[] { new { type = "text", text = Box, text_elements = Array.Empty<object>() } } } }, second++),
            _ => Copilot.User(Box, second++),
        });
        Box = "";
    }

    static string ClaudePrompt(string text, int s)
    {
        var e = JsonNode.Parse(Claude.User(text, s))!.AsObject();
        e["promptSource"] = "typed";
        return e.ToJsonString();
    }

    public string? Active() => null;
    public string? Refuse(int pid) => null;
}

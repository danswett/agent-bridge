using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;

namespace AgentBridge.Host;

// #5865: the production doorbell keys for Copilot CLI sessions. The paste is held to an empty, safe composer with
// the same footer evidence as a typed reply; Enter only follows a fresh read that holds exactly the doorbell text.
internal sealed class CopilotDoorbellComposer(Func<string, int?> pid, IConsoleInjector injector, Func<bool>? live = null) : IDoorbellComposer
{
    public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter)
    {
        if (pid(session) is not { } id || Read(id) is not { Box: { } box, State: { Working: false } state }) { return DoorbellKeys.NotTyped; }
        var footer = box.Rows[^1].Row + 1;
        var typed = Inject(id, new KeySend(text, SubmitKey.None, 0, 0, box.Rows, [.. Mode(footer, state)]), paste);
        if (typed != InjectionStatus.Typed)
        { return typed switch { InjectionStatus.NothingTyped => DoorbellKeys.NotTyped, InjectionStatus.Interrupted => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain }; }
        return Submit(id, text, enter) switch
        {
            InjectionStatus.Typed => DoorbellKeys.Submitted,
            InjectionStatus.NothingTyped => DoorbellKeys.Interrupted,
            _ => DoorbellKeys.Uncertain,
        };
    }

    public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter) => pid(session) is not { } id ? false :
        Submit(id, text, enter, InjectionStatus.NothingTyped) switch { InjectionStatus.Typed => true, InjectionStatus.NothingTyped => false, _ => null };

    // Null: no fresh read proved the composer holds exactly `text`, so no Enter was sent.
    InjectionStatus? Submit(int id, string text, Func<bool> enter, InjectionStatus? refused = null)
    {
        if (Read(id) is not { State: { Main: true, Complete: true, Shell: false, Working: false } state } || !Holds(state.Content, text)) { return refused; }
        var footer = state.Rows[^1].Row + 1;
        return Inject(id, new KeySend("", SubmitKey.Enter, 0, 0, state.Rows,
            [.. Mode(footer, state, held: true), new(state.Rows[1].Row, ScreenCheck.NotStartingWith, CopilotInputBoxReader.Bang)]), enter);
    }

    // The box draws long text wrapped over rows (joined by '\n'); it holds `words` when the rows rejoin to exactly them.
    static bool Holds(string content, string words) => content.Split('\n').Aggregate((string?)words, (rest, row) => rest is not null && row.Length > 0 && rest.StartsWith(row, StringComparison.Ordinal) ? rest[row.Length..].TrimStart(' ') : null) is "";

    static IEnumerable<ScreenRowCheck> Mode(int footer, CopilotInputBoxState state, bool held = false) =>
    [
        new(footer, ScreenCheck.WithAny, CopilotInputBoxReader.FooterSigns),
        new(footer, ScreenCheck.WithoutParts, CopilotInputBoxReader.UnsafeFooter),
        // Under 80 columns the footer has no mode labels, so a turn starting after the read is refused as the reply path does.
        .. CopilotInputBoxReader.Narrow(new(state.Rows, "")) ? [new ScreenRowCheck(footer, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)] : Array.Empty<ScreenRowCheck>(),
        .. SubmitGuard.IdleChecks(state, footer, held),
        new(footer + 1, ScreenCheck.BlankFrom, []),
    ];

    SubmitScreen? Read(int id)
    {
        try { return Task.Run(() => injector.ReadScreenAsync(id)).GetAwaiter().GetResult() is { Rows: { } rows } ? SubmitGuard.ReadCopilot(rows) : null; }
        catch (Exception) { return null; }
    }

    // A fence refusing right before the keys types nothing; a throw after the worker may have started is not known.
    InjectionStatus? Inject(int id, KeySend send, Func<bool> fence)
    {
        string? Fence() => fence() && (live?.Invoke() ?? true) ? null : "not-current";
        try { return Task.Run(() => injector.InjectAsync(id, new KeyPlan([send]) { Proceed = Fence, Final = Fence })).GetAwaiter().GetResult().Status; }
        catch (Exception) { return null; }
    }
}

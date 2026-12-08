using System.Collections.Concurrent;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #5865: the production doorbell keys for Copilot CLI sessions. The paste is held to an empty composer the reply path
// would type into (SubmitGuard.Ready: idle, or only background work) with the same footer evidence; Enter only follows
// a fresh read that holds exactly the doorbell text.
internal sealed class CopilotDoorbellComposer(Func<string, Session?> target, IConsoleInjector injector, Func<bool>? live = null) : IDoorbellComposer
{
    static readonly InjectionResult Unheld = new(InjectionStatus.NothingTyped, "composer-unverified") { SubmitWritten = false };
    static readonly InjectionResult Lost = Unheld with { Detail = "composer-lost" }; // a complete read of the box without its text
    // #6191: text this composer wrote whole into an incarnation's box with no Enter written, owned on write evidence as the
    // reply handoff owns its words; recovery submits nothing else.
    readonly ConcurrentDictionary<string, (int Pid, string Text)> owned = new(StringComparer.Ordinal);

    public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter)
    {
        owned.TryRemove(session, out _);
        if (target(session) is not { ProcessId: { } id } now || Read(id) is not { Box: { } box, State: { } state } || !SubmitGuard.Ready(now, state))
        { return DoorbellKeys.NotTyped; }
        var footer = box.Rows[^1].Row + 1;
        var typed = Inject(id, new KeySend(text, SubmitKey.None, 0, 0, box.Rows, [.. Mode(footer, state)]), paste);
        if (typed?.Status != InjectionStatus.Typed)
        { return typed?.Status switch { InjectionStatus.NothingTyped => DoorbellKeys.NotTyped, InjectionStatus.Interrupted => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain }; }
        var sent = Submit(now, id, text, enter);
        if (sent is { Status: not InjectionStatus.Typed } && !ReferenceEquals(sent, Lost) && (sent.Status == InjectionStatus.NothingTyped || (sent.SubmitWritten ?? sent.EnterWritten) == false)
            && typed.TextWritten == text.Length && typed.TextFingerprint == InjectionResult.Fingerprint(text)) { owned[session] = (id, text); }
        return sent?.Status switch { InjectionStatus.Typed => DoorbellKeys.Submitted, InjectionStatus.NothingTyped => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain };
    }

    // A sure refusal keeps the evidence for a later try; a landed or unknown Enter, or a box seen without the text, spends it.
    public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter)
    {
        if (target(session) is not { ProcessId: { } id } now || !owned.TryGetValue(session, out var mine) || mine != (id, text)) { return false; }
        var sent = Submit(now, id, text, enter);
        if (sent?.Status != InjectionStatus.NothingTyped || ReferenceEquals(sent, Lost)) { owned.TryRemove(session, out _); }
        return sent?.Status switch { InjectionStatus.Typed => true, InjectionStatus.NothingTyped => false, _ => null };
    }

    // Unheld: no fresh read proved the composer holds exactly `text`, so no Enter was sent; null is a throw (unknown).
    InjectionResult? Submit(Session session, int id, string text, Func<bool> enter)
    {
        if (Read(id)?.State is not { Main: true, Complete: true, Shell: false } state) { return Unheld; }
        if (!SubmitGuard.Ready(session, state) || !Holds(state.Content, text))
        { return Holds(string.Join('\n', state.Content.Split('\n').Where(r => r.Length > 0)), text) ? Unheld : Lost; }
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
    InjectionResult? Inject(int id, KeySend send, Func<bool> fence)
    {
        string? Fence() => fence() && (live?.Invoke() ?? true) ? null : "not-current";
        try { return Task.Run(() => injector.InjectAsync(id, new KeyPlan([send]) { Proceed = Fence, Final = Fence })).GetAwaiter().GetResult(); }
        catch (Exception) { return null; }
    }
}

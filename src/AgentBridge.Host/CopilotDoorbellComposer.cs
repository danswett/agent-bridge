using System.Collections.Concurrent;
using System.Diagnostics;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #5865: the production doorbell keys for Copilot CLI sessions. The paste is held to an empty composer the reply path
// would type into (SubmitGuard.Ready: idle, or only background work) with the same footer evidence; Enter only follows
// a fresh read that holds exactly the doorbell text.
internal sealed class CopilotDoorbellComposer(Func<string, Session?> target, Func<string, SessionProcess?> process, IConsoleInjector injector, Func<bool>? live = null,
    Func<string, SessionProcess, bool, bool>? effect = null) : IDoorbellComposer
{
    static readonly InjectionResult Unheld = new(InjectionStatus.NothingTyped, "composer-unverified") { SubmitWritten = false };
    static readonly InjectionResult Lost = Unheld with { Detail = "composer-lost" }; // a complete read of the box without its text
    static readonly TimeSpan Redraw = TimeSpan.FromSeconds(2);
    // #6191: text this composer wrote whole into an incarnation's box (its process id and start) with no Enter written, owned on
    // write evidence as the reply handoff owns its words; recovery submits nothing else.
    readonly ConcurrentDictionary<string, (SessionProcess Process, string Text)> owned = new(StringComparer.Ordinal);

    // #6191: the session's bound process, with a known start, that its console is; every key holds it up to the key.
    (Session, SessionProcess)? Bound(string session) =>
        target(session) is { ProcessId: { } id } now && process(session) is { StartedAt: not null } p && p.Id == id ? (now, p) : null;

    // #6191: every key also holds the bound process and `effect`, the reply path's final effect fence (target guard, running
    // incarnation, fresh transcript); `paste` marks the key that starts a ring, the ones after it are held to what it saw.
    Func<bool> Held(string session, SessionProcess p, Func<bool> fence, bool paste = false) => () => fence() && process(session) == p && (effect?.Invoke(session, p, paste) ?? true);

    public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter)
    {
        owned.TryRemove(session, out _);
        // #6191: a pointer the box cannot show whole (CopilotInputBoxReader.Fit, as the handoff sizes it) is never typed.
        if (Bound(session) is not ({ } now, { } p) || Read(p.Id) is not { Box: { } box, State: { } state } || !SubmitGuard.Ready(now, state)
            || CopilotInputBoxReader.Fit(box)?.Invoke(text) != true)
        { return DoorbellKeys.NotTyped; }
        var footer = box.Rows[^1].Row + 1;
        var typed = Inject(p.Id, new KeySend(text, SubmitKey.None, 0, 0, box.Rows, [.. Mode(footer, state)]), Held(session, p, paste, paste: true));
        if (typed?.Status != InjectionStatus.Typed)
        { return typed?.Status switch { InjectionStatus.NothingTyped => DoorbellKeys.NotTyped, InjectionStatus.Interrupted => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain }; }
        var sent = Submit(now, p.Id, text, Held(session, p, enter), recovery: false);
        if (sent is { Status: not InjectionStatus.Typed } && !ReferenceEquals(sent, Lost) && (sent.Status == InjectionStatus.NothingTyped || (sent.SubmitWritten ?? sent.EnterWritten) == false)
            && typed.TextWritten == text.Length && typed.TextFingerprint == InjectionResult.Fingerprint(text)) { owned[session] = (p, text); }
        return sent?.Status switch { InjectionStatus.Typed => DoorbellKeys.Submitted, InjectionStatus.NothingTyped => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain };
    }

    // A sure refusal keeps the evidence for a later try; a landed or unknown Enter, or a box not read back exactly, spends it.
    public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter)
    {
        if (Bound(session) is not ({ } now, { } p) || !owned.TryGetValue(session, out var mine) || mine != (p, text)) { return false; }
        var sent = Submit(now, p.Id, text, Held(session, p, enter), recovery: true);
        if (sent?.Status != InjectionStatus.NothingTyped || ReferenceEquals(sent, Lost)) { owned.TryRemove(session, out _); }
        return sent?.Status switch { InjectionStatus.Typed => true, InjectionStatus.NothingTyped => false, _ => null };
    }

    // Unheld: no fresh read proved the composer holds exactly `text`, so no Enter was sent; null is a throw (unknown). #6191: a paste
    // draws over several frames, so while the box shows a start of the text it is read again, up to Redraw, as the reply handoff
    // does. Recovery reads once and needs the text exactly on one drawn row; a box still drawing a start of it keeps its
    // ownership for a later look, as the handoff's "incomplete"; an unreadable or any other box spends it.
    InjectionResult? Submit(Session session, int id, string text, Func<bool> enter, bool recovery)
    {
        var started = Stopwatch.GetTimestamp();
        CopilotInputBoxState? state;
        while ((state = Read(id)?.State) is { Main: true, Complete: true, Shell: false } && !recovery && Left(state.Content, text) > 0
            && Stopwatch.GetElapsedTime(started) < Redraw) { Thread.Sleep(50); }
        if (state is not { Main: true, Complete: true, Shell: false }) { return recovery ? Lost : Unheld; }
        var inexact = recovery && !Exact(state, text);
        if (inexact || !SubmitGuard.Ready(session, state) || Left(state.Content, text) != 0)
        { return Left(string.Join('\n', state.Content.Split('\n').Where(r => r.Length > 0)), text) is var left && left >= (inexact ? 1 : 0) && left < text.Length ? Unheld : Lost; }
        var footer = state.Rows[^1].Row + 1;
        return Inject(id, new KeySend("", SubmitKey.Enter, 0, 0, state.Rows,
            [.. Mode(footer, state, held: true), new(state.Rows[1].Row, ScreenCheck.NotStartingWith, CopilotInputBoxReader.Bang)]), enter);
    }

    // How much of `words` a box drawing them wrapped over rows (joined by '\n') has yet to show: 0 holds them all, -1 shows
    // anything else, a blank row among them too (ReplyService.Left).
    static int Left(string content, string words)
    {
        var rows = content.Split('\n');
        var rest = words.AsSpan();
        foreach (var row in rows)
        {
            if (row.Length == 0 && rows.Length > 1 || !rest.StartsWith(row, StringComparison.Ordinal)) { return -1; }
            rest = rest[row.Length..].TrimStart(' ');
        }
        return rest.Length;
    }

    // Recovery's ownership, as the reply handoff's (owner decision 2026-12-06): exactly the text, on one drawn row.
    static bool Exact(CopilotInputBoxState box, string text) =>
        box.Lines == 1 && box.Rows[1].Text.Trim(' ') is var row && (row == "\u2503 " + text || row == "\u276F " + text);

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

using System.Collections.Concurrent;
using System.Diagnostics;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// #5865: Copilot doorbell keys: paste only into an empty composer the reply path would type into; Enter only on a fresh exact read.
// The one composer guard (InjectorArchitectureTests): with `agents`, Claude Code and Codex sessions are typed here too, under their own
// rules (CopilotDoorbellComposer.Agents.cs), and through this same Inject.
internal sealed partial class CopilotDoorbellComposer(Func<string, Session?> target, Func<string, SessionProcess?> process, IConsoleInjector injector, Func<bool>? live = null,
    Func<string, SessionProcess, bool, bool>? effect = null, bool agents = false) : IDoorbellComposer
{
    static readonly InjectionResult Unheld = new(InjectionStatus.NothingTyped, "composer-unverified") { SubmitWritten = false };
    static readonly InjectionResult Lost = Unheld with { Detail = "composer-lost" }; // a complete read of the box without its text
    static readonly TimeSpan Redraw = TimeSpan.FromSeconds(2);
    // #6191: text written whole into an incarnation's box with no Enter, owned on write evidence; recovery submits nothing else.
    readonly ConcurrentDictionary<string, (SessionProcess Process, string Text)> owned = new(StringComparer.Ordinal);
    // Owner P0 (Dec 14): text written whole whose Enter was sent; only ReenterOwn uses it, and only on a fresh exact read of it.
    readonly ConcurrentDictionary<string, (SessionProcess Process, string Text)> entered = new(StringComparer.Ordinal);

    // #6191: the session's bound process with a known start; every key holds it up to the key.
    (Session, SessionProcess)? Bound(string session) => target(session) is { ProcessId: { } id } now && process(session) is { StartedAt: not null } p && p.Id == id ? (now, p) : null;

    // #6191: each key freshly holds delivery-visible readiness and `effect`, the reply path's final effect fence.
    Func<bool> Held(string session, SessionProcess p, CopilotInputBoxState state, Func<bool> fence, bool paste = false) => () => fence() && process(session) == p &&
        target(session) is { } now && now.ProcessId == p.Id && SubmitGuard.Ready(now, state) && (effect?.Invoke(session, p, paste) ?? true);

    // Submit proves only one row, so the ASCII pointer and cursor must fit that row before journaling or paste.
    (SessionProcess, SubmitScreen)? Ready(string session, string text) =>
        Bound(session) is ({ } now, { } p) && Read(p.Id) is { Box: { } box, State: { } state } screen && SubmitGuard.Ready(now, state)
        && text.Length + 5 <= box.Rows[^1].Text.TrimEnd().Length && CopilotInputBoxReader.Fit(box)?.Invoke(text) == true ? (p, screen) : null;

    public bool CanType(string session, string text) => AgentBound(session) is not null ? AgentReady(session, text) is not null : Ready(session, text) is not null;

    // #6412: Ready's width rule alone, on a fresh read of the bound incarnation; unknown without one. Never types or relaxes Ready.
    public bool? Fits(string session, string text) => AgentBound(session) is not null ? AgentFits(session, text) :
        Bound(session) is (_, { } p) && Read(p.Id) is { Box: { } box } ? text.Length + 5 <= box.Rows[^1].Text.TrimEnd().Length : null;

    public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter)
    {
        if (AgentBound(session) is not null) { return AgentType(session, text, paste, enter); }
        owned.TryRemove(session, out _); entered.TryRemove(session, out _);
        if (Ready(session, text) is not ({ } p, { Box: { } box, State: { } state }))
        { return DoorbellKeys.NotTyped; }
        var footer = box.Rows[^1].Row + 1;
        var typed = Inject(p.Id, new KeySend(text, SubmitKey.None, 0, 0, box.Rows, [.. Mode(footer, state)]), Held(session, p, state, paste, paste: true));
        if (typed?.Status != InjectionStatus.Typed)
        {
            if (typed is { Status: InjectionStatus.Interrupted } && (typed.SubmitWritten ?? typed.EnterWritten) == false
                && typed.TextWritten == text.Length && typed.TextFingerprint == InjectionResult.Fingerprint(text)) { owned[session] = (p, text); }
            return typed?.Status switch { InjectionStatus.NothingTyped => DoorbellKeys.NotTyped, InjectionStatus.Interrupted => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain };
        }
        var sent = Submit(session, p, text, enter, recovery: false);
        if (sent?.Status == InjectionStatus.Typed && typed.TextWritten == text.Length && typed.TextFingerprint == InjectionResult.Fingerprint(text)) { entered[session] = (p, text); }
        if (sent is { Status: not InjectionStatus.Typed } && !ReferenceEquals(sent, Lost) && (sent.Status == InjectionStatus.NothingTyped || (sent.SubmitWritten ?? sent.EnterWritten) == false)
            && typed.TextWritten == text.Length && typed.TextFingerprint == InjectionResult.Fingerprint(text)) { owned[session] = (p, text); }
        return sent?.Status switch { InjectionStatus.Typed => DoorbellKeys.Submitted, InjectionStatus.NothingTyped => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain };
    }

    // A sure refusal keeps the evidence for a later try; a landed or unknown Enter, or a box not read back exactly, spends it.
    public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter)
    {
        if (AgentBound(session) is not null) { return AgentSubmitOwnPrefix(session, text, enter); }
        if (Bound(session) is not (_, { } p) || !owned.TryGetValue(session, out var mine) || mine != (p, text)) { return false; }
        var sent = Submit(session, p, text, enter, recovery: true);
        if (sent?.Status != InjectionStatus.NothingTyped || ReferenceEquals(sent, Lost)) { owned.TryRemove(session, out _); }
        if (sent?.Status == InjectionStatus.Typed) { entered[session] = (p, text); }
        return sent?.Status switch { InjectionStatus.Typed => true, InjectionStatus.NothingTyped => false, _ => null };
    }

    // The same exact one-row read and Enter as recovery, for text whose Enter already went; a box without it exactly spends the evidence.
    // `recovered`: a ring the journal recorded for an incarnation before a host restart lost `entered`. Only that same live incarnation
    // stands in for it; the exact read still gates the key, so a person's words, a longer line or a partial prefix get none. The restart
    // also lost `effect`'s paste anchor, so its Enter takes the paste's fresh final-effect proof, which anchors any later key.
    public bool? ReenterOwn(string session, string text, Func<bool> enter, (int Pid, long StartedAt)? recovered = null)
    {
        if (AgentBound(session) is not null) { return AgentReenterOwn(session, text, enter); }
        if (Bound(session) is not (_, { } p)) { return false; }
        if (recovered is { } ring ? ring.Pid != p.Id || ring.StartedAt != p.StartedAt!.Value.UtcTicks
            : !entered.TryGetValue(session, out var mine) || mine != (p, text)) { return false; }
        var sent = Submit(session, p, text, enter, recovery: true, anchor: recovered is not null);
        if (sent?.Status == InjectionStatus.Typed) { entered[session] = (p, text); }
        else if (sent?.Status != InjectionStatus.NothingTyped || ReferenceEquals(sent, Lost)) { entered.TryRemove(session, out _); }
        return sent?.Status switch { InjectionStatus.Typed => true, InjectionStatus.NothingTyped => false, _ => null };
    }

    // Unheld: no Enter sent; null is unknown. #6191: a box drawing a start of the text is read again up to Redraw; recovery reads once,
    // needs it exactly on one row, keeps ownership while a start is drawn ("incomplete") and spends it on any other box.
    InjectionResult? Submit(string session, SessionProcess p, string text, Func<bool> enter, bool recovery, bool anchor = false)
    {
        var started = Stopwatch.GetTimestamp(); CopilotInputBoxState? state;
        while ((state = Read(p.Id)?.State) is { Main: true, Complete: true, Shell: false } && !recovery && Left(state.Content, text) > 0
            && Stopwatch.GetElapsedTime(started) < Redraw) { Thread.Sleep(50); }
        if (state is not { Main: true, Complete: true, Shell: false }) { return recovery ? Lost : Unheld; }
        var inexact = !Exact(state, text);
        if (inexact || Left(state.Content, text) != 0)
        { return Left(string.Join('\n', state.Content.Split('\n').Where(r => r.Length > 0)), text) is var left && left >= (inexact ? 1 : 0) && left < text.Length ? Unheld : Lost; }
        var footer = state.Rows[^1].Row + 1; return Inject(p.Id, new KeySend("", SubmitKey.Enter, 0, 0, state.Rows,
            [.. Mode(footer, state, held: true), new(state.Rows[1].Row, ScreenCheck.NotStartingWith, CopilotInputBoxReader.Bang)]), Held(session, p, state, enter, paste: anchor));
    }

    // How much of `words` wrapped rows have yet to show: 0 all, -1 anything else or a blank row (ReplyService.Left).
    static int Left(string content, string words)
    {
        var rows = content.Split('\n'); var rest = words.AsSpan();
        foreach (var row in rows)
        {
            if (row.Length == 0 && rows.Length > 1 || !rest.StartsWith(row, StringComparison.Ordinal)) { return -1; }
            rest = rest[row.Length..].TrimStart(' ');
        }
        return rest.Length;
    }

    // Screen rows cannot prove a soft wrap rather than a person's newline: both Enters require one exact drawn row.
    static bool Exact(CopilotInputBoxState box, string text) => box.Lines == 1 && box.Rows[1].Text.Trim(' ') is var row && (row == "\u2503 " + text || row == "\u276F " + text);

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

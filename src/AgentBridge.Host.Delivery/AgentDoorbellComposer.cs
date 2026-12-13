using System.Collections.Concurrent;
using System.Diagnostics;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// Mailbox readers beyond Copilot (PR3), slice A: doorbell keys for Claude Code and Codex, under the rules the reply path's handoff already
// uses for them. Paste only into a positively empty box (Claude's suggested prompt cannot be told from typed words) at idle with
// no question, whose rows pass the handoff's dialog and turn checks, and only words that fit its first row. Enter only on a fresh read that
// shows exactly the doorbell's own words (ReplyService.AgentExact), under the same checks. INERT: mailbox routing still covers Copilot CLI
// only (MailboxRouting.Covers), so nothing rings through this yet.
internal sealed class AgentDoorbellComposer(Func<string, Session?> target, Func<string, SessionProcess?> process, IConsoleInjector injector,
    Func<bool>? live = null) : IDoorbellComposer
{
    static readonly InjectionResult Unheld = new(InjectionStatus.NothingTyped, "composer-unverified") { SubmitWritten = false };
    static readonly InjectionResult Lost = Unheld with { Detail = "composer-lost" };
    static readonly TimeSpan Redraw = TimeSpan.FromSeconds(2);
    // Text written whole into an incarnation's box with no Enter, owned on write evidence; recovery submits nothing else.
    readonly ConcurrentDictionary<string, (SessionProcess Process, string Text)> owned = new(StringComparer.Ordinal);

    (SessionProcess Process, AgentKind Agent)? Bound(string session) =>
        target(session) is { Agent: AgentKind.Claude or AgentKind.Codex, ProcessId: { } id } now && process(session) is { StartedAt: not null } p && p.Id == id
            ? (p, now.Agent) : null;

    bool Idle(string session, SessionProcess p) =>
        process(session) == p && target(session) is { Status: SessionStatus.Idle, Question: null } now && now.ProcessId == p.Id;

    static Composer? Find(AgentKind agent, IReadOnlyList<string> rows, int? max = null, string? reserved = null) =>
        agent == AgentKind.Claude ? ClaudeComposer.Find(rows, max, reserved) : CodexComposer.Find(rows, max, reserved);

    (SessionProcess, Composer)? Ready(string session, string text)
    {
        if (text.Length == 0 || text.IndexOfAny(['\n', '\r']) >= 0 || Bound(session) is not ({ } p, var agent) || !Idle(session, p)
            || Read(p.Id) is not { } rows || Find(agent, rows) is not { Empty: true } box || !SubmitGuard.ComposerReady(agent, box, strictClaude: true)
            || !OneRow(agent, rows, box, text)) { return null; }
        var pinned = box.ForHandoff(agent, rows, requireIdle: true);
        return pinned.Checks!.All(c => c.Passes(rows)) ? (p, pinned) : null;
    }

    // Enter needs an exact one-row readback (AgentExact), so the words and the cursor must fit the first input row, not merely the box.
    static bool OneRow(AgentKind agent, IReadOnlyList<string> rows, Composer box, string text) =>
        (agent == AgentKind.Claude ? box.Rows[^1].Text.TrimEnd().Length - 4 : rows.Max(r => r.TrimEnd().Length) - 3) is var columns
        && columns > 0 && text.Length + 1 <= columns && box.Fit(agent, rows)?.Invoke(text) == true;

    public bool CanType(string session, string text) => Ready(session, text) is not null;

    public bool? Fits(string session, string text) =>
        Bound(session) is ({ } p, var agent) && Read(p.Id) is { } rows && Find(agent, rows) is { } box ? OneRow(agent, rows, box, text) : null;

    public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter)
    {
        owned.TryRemove(session, out _);
        if (Ready(session, text) is not ({ } p, { } box) || Bound(session) is not (_, var agent)) { return DoorbellKeys.NotTyped; }
        var typed = Inject(p.Id, new KeySend(text, SubmitKey.None, 0, 0, box.Rows, box.Checks), () => paste() && Idle(session, p));
        bool Whole(InjectionResult r) => r.TextWritten == text.Length && r.TextFingerprint == InjectionResult.Fingerprint(text);
        if (typed?.Status != InjectionStatus.Typed)
        {
            if (typed is { Status: InjectionStatus.Interrupted } && (typed.SubmitWritten ?? typed.EnterWritten) == false && Whole(typed)) { owned[session] = (p, text); }
            return typed?.Status switch { InjectionStatus.NothingTyped => DoorbellKeys.NotTyped, InjectionStatus.Interrupted => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain };
        }
        var sent = Submit(session, p, agent, text, enter, recovery: false);
        if (sent is { Status: not InjectionStatus.Typed } && !ReferenceEquals(sent, Lost) && (sent.Status == InjectionStatus.NothingTyped || (sent.SubmitWritten ?? sent.EnterWritten) == false)
            && Whole(typed)) { owned[session] = (p, text); }
        return sent?.Status switch { InjectionStatus.Typed => DoorbellKeys.Submitted, InjectionStatus.NothingTyped => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain };
    }

    // A sure refusal keeps the evidence for a later try; a landed or unknown Enter, or a box not read back exactly, spends it.
    public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter)
    {
        if (Bound(session) is not ({ } p, var agent) || !owned.TryGetValue(session, out var mine) || mine != (p, text)) { return false; }
        var sent = Submit(session, p, agent, text, enter, recovery: true);
        if (sent?.Status != InjectionStatus.NothingTyped || ReferenceEquals(sent, Lost)) { owned.TryRemove(session, out _); }
        return sent?.Status switch { InjectionStatus.Typed => true, InjectionStatus.NothingTyped => false, _ => null };
    }

    // Unheld: no Enter sent, the words still ours; Lost: a whole read of the box without them. A box still drawing the start of the words
    // is read again up to Redraw (Codex takes keys in slowly while it streams); recovery reads once.
    InjectionResult? Submit(string session, SessionProcess p, AgentKind agent, string text, Func<bool> enter, bool recovery)
    {
        var started = Stopwatch.GetTimestamp();
        IReadOnlyList<string>? rows; Composer? box;
        while ((rows = Read(p.Id)) is not null && (box = Find(agent, rows, rows.Count, text)) is not null && !recovery && box.Begins(text)
            && Stopwatch.GetElapsedTime(started) < Redraw) { Thread.Sleep(50); }
        if (rows is null || Find(agent, rows, rows.Count, text) is not { } found) { return recovery ? Lost : Unheld; }
        if (found.Empty || !found.Holds(text)) { return found.Begins(text) ? Unheld : Lost; }
        if (!ReplyService.AgentExact(agent, found, text)) { return Unheld; }
        var pinned = found.ForHandoff(agent, rows, requireIdle: true);
        if (pinned.Checks!.Any(c => !c.Passes(rows))) { return Unheld; }
        return Inject(p.Id, new KeySend("", SubmitKey.Enter, 0, 0, pinned.Rows, pinned.Checks), () => enter() && Idle(session, p));
    }

    IReadOnlyList<string>? Read(int id)
    {
        try { return Task.Run(() => injector.ReadScreenAsync(id)).GetAwaiter().GetResult().Rows; }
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

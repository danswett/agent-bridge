using System.Collections.Concurrent;
using System.Diagnostics;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// Mailbox readers beyond Copilot (PR3), slice A: the one composer guard's keys for Claude Code and Codex, under the rules the reply
// path's handoff already uses for them, typed only through this guard's own Inject. Paste only into a positively empty box (Claude's
// suggested prompt cannot be told from typed words) at idle with no question, whose rows pass the handoff's dialog and turn checks, and
// only words whose ring and cursor fit the first input row. Enter only on a fresh read that shows exactly the doorbell's own words on one
// row (ReplyService.AgentExact), under the same checks. Every key also holds idle, the bound process and the reply path's final effect
// fence. Off unless constructed with `agents`; the lane constructs it so and mailbox routing covers Claude Code (Chief S54), not Codex.
internal sealed partial class CopilotDoorbellComposer
{
    // #8543 review: the session's latest turn when an agent's `entered` words got their Enter. A prompt the agent took since (those words,
    // or any later one) starts a new turn, so the words back in the box after it are a recall, not ours: they get no Enter.
    readonly ConcurrentDictionary<string, string?> enteredTurn = new(StringComparer.Ordinal);
    // #8543 review: the session's latest turn when an agent's `owned` words were pasted. A turn begun since means someone submitted them
    // (or another prompt), so the same line back in the box (restored after an interrupt, or recalled) is not ours: no recovery Enter.
    readonly ConcurrentDictionary<string, string?> ownedTurn = new(StringComparer.Ordinal);

    (SessionProcess Process, AgentKind Agent)? AgentBound(string session) =>
        agents && target(session) is { Agent: AgentKind.Claude or AgentKind.Codex, ProcessId: { } id } now
        && process(session) is { StartedAt: not null } p && p.Id == id ? (p, now.Agent) : null;

    bool AgentIdle(string session, SessionProcess p) =>
        process(session) == p && target(session) is { Status: SessionStatus.Idle, Question: null } now && now.ProcessId == p.Id;

    Func<bool> AgentHeld(string session, SessionProcess p, Func<bool> fence, bool paste, Func<bool>? same = null) =>
        () => fence() && AgentIdle(session, p) && (same?.Invoke() ?? true) && (effect?.Invoke(session, p, paste) ?? true);

    static Composer? AgentFind(AgentKind agent, IReadOnlyList<string> rows, int? max = null, string? reserved = null, ScreenCell? cursor = null) =>
        agent == AgentKind.Claude ? ClaudeComposer.Find(rows, max, reserved, cursor) : CodexComposer.Find(rows, max, reserved);

    // Enter needs an exact one-row readback (AgentExact), so the words and the cursor must fit the first input row, not merely the box.
    static bool AgentOneRow(AgentKind agent, IReadOnlyList<string> rows, Composer box, string text) =>
        (agent == AgentKind.Claude ? box.Rows[^1].Text.TrimEnd().Length - 4 : rows.Max(r => r.TrimEnd().Length) - 3) is var columns
        && columns > 0 && text.Length + 1 <= columns && box.Fit(agent, rows)?.Invoke(text) == true;

    (SessionProcess, Composer)? AgentReady(string session, string text)
    {
        if (text.Length == 0 || text.IndexOfAny(['\n', '\r']) >= 0 || AgentBound(session) is not ({ } p, var agent) || !AgentIdle(session, p)
            || ReadScreen(p.Id) is not { Rows: { } rows } screen || AgentFind(agent, rows, cursor: screen.Cursor) is not { Empty: true } box || !SubmitGuard.ComposerReady(agent, box, strictClaude: true)
            || !AgentOneRow(agent, rows, box, text)) { return null; }
        var pinned = box.ForHandoff(agent, rows, requireIdle: true);
        return pinned.Checks!.All(c => c.Passes(rows, screen.Cursor)) ? (p, pinned) : null;
    }

    bool? AgentFits(string session, string text) =>
        AgentBound(session) is ({ } p, var agent) && ReadRows(p.Id) is { } rows && AgentFind(agent, rows) is { } box ? AgentOneRow(agent, rows, box, text) : null;

    DoorbellKeys AgentType(string session, string text, Func<bool> paste, Func<bool> enter)
    {
        owned.TryRemove(session, out _); ownedTurn.TryRemove(session, out _); entered.TryRemove(session, out _); enteredTurn.TryRemove(session, out _);
        if (AgentReady(session, text) is not ({ } p, { } box) || AgentBound(session) is not (_, var agent)) { return DoorbellKeys.NotTyped; }
        var turn = target(session)?.Activity.Turn;
        var typed = Inject(p.Id, new KeySend(text, SubmitKey.None, 0, 0, box.Rows, box.Checks), AgentHeld(session, p, paste, paste: true));
        bool Whole(InjectionResult r) => r.TextWritten == text.Length && r.TextFingerprint == InjectionResult.Fingerprint(text);
        if (typed?.Status != InjectionStatus.Typed)
        {
            if (typed is { Status: InjectionStatus.Interrupted } && (typed.SubmitWritten ?? typed.EnterWritten) == false && Whole(typed)) { owned[session] = (p, text); ownedTurn[session] = turn; }
            return typed?.Status switch { InjectionStatus.NothingTyped => DoorbellKeys.NotTyped, InjectionStatus.Interrupted => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain };
        }
        var sent = AgentSubmit(session, p, agent, text, enter, recovery: false);
        if (sent?.Status == InjectionStatus.Typed && Whole(typed)) { entered[session] = (p, text); enteredTurn[session] = turn; }
        if (sent is { Status: not InjectionStatus.Typed } && !ReferenceEquals(sent, Lost) && (sent.Status == InjectionStatus.NothingTyped || (sent.SubmitWritten ?? sent.EnterWritten) == false)
            && Whole(typed)) { owned[session] = (p, text); ownedTurn[session] = turn; }
        return sent?.Status switch { InjectionStatus.Typed => DoorbellKeys.Submitted, InjectionStatus.NothingTyped => DoorbellKeys.Interrupted, _ => DoorbellKeys.Uncertain };
    }

    bool? AgentSubmitOwnPrefix(string session, string text, Func<bool> enter)
    {
        if (AgentBound(session) is not ({ } p, var agent) || !owned.TryGetValue(session, out var mine) || mine != (p, text)) { return false; }
        bool Same() => ownedTurn.TryGetValue(session, out var pasted) && target(session)?.Activity.Turn == pasted;
        if (!Same()) { owned.TryRemove(session, out _); ownedTurn.TryRemove(session, out _); return false; }
        var turn = target(session)?.Activity.Turn;
        // Held again inside the Enter fence, after the screen read, as AgentReenterOwn's is.
        var sent = AgentSubmit(session, p, agent, text, enter, recovery: true, Same);
        if (!Same() || sent?.Status != InjectionStatus.NothingTyped || ReferenceEquals(sent, Lost)) { owned.TryRemove(session, out _); ownedTurn.TryRemove(session, out _); }
        if (sent?.Status == InjectionStatus.Typed) { entered[session] = (p, text); enteredTurn[session] = turn; }
        return sent?.Status switch { InjectionStatus.Typed => true, InjectionStatus.NothingTyped => false, _ => null };
    }

    // #8543 review: Claude and Codex have no own-text clear, so words whose Enter went but which the agent left in its box are entered
    // once more, as Copilot's are, on the same exact one-row idle read. Only this host's `entered` evidence counts, never a journal ring.
    bool? AgentReenterOwn(string session, string text, Func<bool> enter)
    {
        if (AgentBound(session) is not ({ } p, var agent) || !entered.TryGetValue(session, out var mine) || mine != (p, text)) { return false; }
        bool Same() => enteredTurn.TryGetValue(session, out var turn) && target(session)?.Activity.Turn == turn;
        if (!Same()) { entered.TryRemove(session, out _); enteredTurn.TryRemove(session, out _); return false; }
        // Gz5rd: held again inside the Enter fence, after the screen read, so a turn begun meanwhile (a recall) gets no key.
        var sent = AgentSubmit(session, p, agent, text, enter, recovery: true, Same);
        if (!Same() || sent?.Status != InjectionStatus.Typed && (sent?.Status != InjectionStatus.NothingTyped || ReferenceEquals(sent, Lost)))
        { entered.TryRemove(session, out _); enteredTurn.TryRemove(session, out _); }
        return sent?.Status switch { InjectionStatus.Typed => true, InjectionStatus.NothingTyped => false, _ => null };
    }

    // Unheld: no Enter sent, the words still ours; Lost: a whole read of the box without them. A box still empty or drawing the start of
    // the words is read again up to Redraw (the agent may not have drawn the paste yet, and Codex takes keys in slowly while it streams);
    // recovery reads once.
    InjectionResult? AgentSubmit(string session, SessionProcess p, AgentKind agent, string text, Func<bool> enter, bool recovery, Func<bool>? same = null)
    {
        var started = Stopwatch.GetTimestamp();
        ConsoleScreen? screen; IReadOnlyList<string>? rows; Composer? found;
        // #8328 review: read with the cursor, as AgentReady did. Without it Claude's `Try "..."` hint, still on screen until the paste
        // is drawn, read as someone's words: the wait ended on the first read, no Enter followed and the box was left holding the ring.
        // A blank box whose cursor has already moved is waited out the same way; neither is ever taken for the words.
        while ((rows = (screen = ReadScreen(p.Id))?.Rows) is not null && (found = AgentFind(agent, rows, rows.Count, text, screen!.Cursor)) is not null && !recovery
            && (found.Empty || found.Content.Length == 0 || found.Begins(text)) && Stopwatch.GetElapsedTime(started) < Redraw) { Thread.Sleep(50); }
        if (rows is null || AgentFind(agent, rows, rows.Count, text, screen!.Cursor) is not { } box) { return recovery ? Lost : Unheld; }
        if (box.Empty || !box.Holds(text)) { return box.Begins(text) ? Unheld : Lost; }
        if (!ReplyService.AgentExact(agent, box, text)) { return Unheld; }
        var pinned = box.ForHandoff(agent, rows, requireIdle: true);
        if (pinned.Checks!.Any(c => !c.Passes(rows, screen.Cursor))) { return Unheld; }
        return Inject(p.Id, new KeySend("", SubmitKey.Enter, 0, 0, pinned.Rows, pinned.Checks), AgentHeld(session, p, enter, paste: false, same));
    }

    IReadOnlyList<string>? ReadRows(int id) => ReadScreen(id)?.Rows;

    ConsoleScreen? ReadScreen(int id)
    {
        try { return Task.Run(() => injector.ReadScreenAsync(id)).GetAwaiter().GetResult(); }
        catch (Exception) { return null; }
    }
}

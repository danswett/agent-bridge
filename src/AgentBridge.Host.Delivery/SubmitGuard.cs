using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

public sealed record SubmitScreen(CopilotInputBox? Box, string? Problem, bool Seen, CopilotInputBoxState? State)
{
    public bool? Empty => Box is not null ? true :
        State is { Main: true, Complete: true, Shell: false, Vim: not CopilotVimMode.Normal, Content.Length: > 0 } ? false : null;
    public string Footer => State is not { Main: true } ? "unknown" :
        State.BackgroundWait ? "background-wait" : State.BackgroundOnly ? "stop-agents" : State.Working ? "turn" : "idle";
    // #6307: a turn waiting for background work resumes on its own, redrawing the box mid-paste, so it is not idle here.
    public (bool? Idle, bool? Empty) Readings(Session session) =>
        (State is null ? null : SubmitGuard.Ready(session, State, allowWorkingWait: false), Empty);
}

public static class SubmitGuard
{
    public static bool Supports(AgentKind agent) => agent is AgentKind.Copilot or AgentKind.Claude or AgentKind.Codex;

    internal static Composer? ForStop(AgentKind agent, IReadOnlyList<string> rows)
    {
        if (agent != AgentKind.Copilot)
        {
            var other = agent == AgentKind.Claude ? ClaudeComposer.Find(rows) : agent == AgentKind.Codex ? CodexComposer.Find(rows) : null;
            return other is not null && ComposerReady(agent, other, strictClaude: true) ? other.ForHandoff(agent, rows, requireIdle: false) : null;
        }
        // A box read empty under its hint may be a torn redraw holding a draft, and '/exit' typed after it would go with it: no '/exit' there.
        if (ReadCopilot(rows).Box is not { Hint.Length: 0 } box) { return null; }
        var footer = box.Rows[^1].Row + 1;
        return new(box.Rows, "", true) { Checks = [
            new(footer, ScreenCheck.WithAny, CopilotInputBoxReader.FooterSigns),
            new(footer, ScreenCheck.WithoutParts, CopilotInputBoxReader.UnsafeFooter),
            .. CopilotInputBoxReader.Narrow(box) ? new[] { new ScreenRowCheck(footer, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns) } : [],
            new(footer + 1, ScreenCheck.BlankFrom, []),
        ] };
    }

    // What the screen shows in the session's one input box, whatever its state, or null when it holds nothing (an empty box, or the shell
    // placeholder): what an end that types nothing leaves there (Chief, Dec 15). Only Copilot's main box, anchored over its footer: one drawn
    // above it, or above a dialog, may be the agent's own output. Partial: the box's top is scrolled away, so the text is cut.
    internal static (string Text, bool Partial)? Draft(AgentKind agent, IReadOnlyList<string> rows)
    {
        if (agent == AgentKind.Copilot)
        {
            return ReadCopilot(rows).State is { Main: true, Content.Length: > 0 } state && !(state.Shell && state.Content == CopilotInputBoxReader.ShellPlaceholder)
                ? (state.Content, !state.Complete) : null;
        }
        var other = agent == AgentKind.Claude ? ClaudeComposer.Find(rows) : agent == AgentKind.Codex ? CodexComposer.Find(rows) : null;
        return other is { Empty: false, Content.Length: > 0 } ? (other.Content, false) : null;
    }

    public static (bool? Idle, bool? Empty) Read(Session session, IReadOnlyList<string> rows, ScreenCell? cursor = null)
    {
        if (session.Agent == AgentKind.Copilot) { return ReadCopilot(rows).Readings(session); }
        var box = session.Agent switch { AgentKind.Claude => ClaudeComposer.Find(rows, cursor: cursor), AgentKind.Codex => CodexComposer.Find(rows), _ => null };
        if (box is null) { return (null, null); }
        var empty = ComposerReady(session.Agent, box, strictClaude: true);
        // #5922: a stale Idle status is not readiness while the screen still shows a turn's interrupt/stop footer
        // (a dialog already makes Find return null); the handoff repeats these checks before it reserves anything.
        return (session.Question is null && session.Status == SessionStatus.Idle &&
            (!empty || box.ForHandoff(session.Agent, rows, requireIdle: true).Checks!.All(check => check.Passes(rows, cursor))), empty);
    }

    public static SubmitScreen ReadCopilot(IReadOnlyList<string> rows)
    {
        var (box, problem, seen, state) = CopilotInputBoxReader.Read(rows);
        return new(box, problem, seen, state);
    }

    public static bool BackgroundWaitCandidate(Session session) =>
        session is { Agent: AgentKind.Copilot, Question: null, Status: SessionStatus.Idle or SessionStatus.Working } &&
        session.Activity.Background is { Agents: > 0 } or { Shells: > 0 };

    public static bool Ready(Session session, CopilotInputBoxState? screen, bool allowWorkingWait = false) =>
        session.Agent == AgentKind.Copilot && session.Question is null && screen is not null &&
        (session.Status == SessionStatus.Idle && (!screen.Working || BackgroundWaitCandidate(session) && screen.BackgroundOnly
            && (allowWorkingWait || !screen.BackgroundWait)) ||
            allowWorkingWait && BackgroundWaitCandidate(session) && screen.BackgroundWait);

    // The same evidence admitted before typing must survive up to both the paste and submit key; held: the box holds text.
    public static ScreenRowCheck[] IdleChecks(CopilotInputBoxState? screen, int footer, bool? held = null) =>
        screen?.BackgroundWait == true ? CopilotInputBoxReader.BackgroundWaitChecks(footer, held ?? screen.Content.Length > 0) :
        // #6307: an idle stop-agents footer must not resume into a background wait before the keys.
        screen?.BackgroundOnly == true ? [.. CopilotInputBoxReader.BackgroundOnlyChecks(footer, held ?? screen.Content.Length > 0),
            new(footer, ScreenCheck.WithNone, ["Waiting for background agents", "Waiting for background commands"])] :
        [new(footer, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)];

    public static ReplyRefusal? ComposerRefusal(AgentKind agent, Composer box, bool strictClaude = false) =>
        (agent == AgentKind.Claude && (strictClaude || box.Labeled) || agent == AgentKind.Codex) && !box.Empty ? ReplyRefusal.Occupied :
        Invisible.First(box.Content) is '/' or '!' ? ReplyRefusal.Other : null;

    public static bool ComposerReady(AgentKind agent, Composer box, bool strictClaude = false) =>
        ComposerRefusal(agent, box, strictClaude) is null;

    public static string Cause(bool? idle, bool? empty) =>
        idle == false ? "busy" : empty == false ? "composerNotEmpty" : "other";
}

public sealed class SubmitDeferralLog(TimeProvider time, Action<string> log)
{
    readonly Dictionary<string, long> logged = new(StringComparer.Ordinal);

    public void Note(string session, bool? idle, bool? empty, string footer)
    {
        if (idle == true && empty == true) { return; }
        lock (logged)
        {
            if (logged.TryGetValue(session, out var last) && time.GetElapsedTime(last) < TimeSpan.FromMinutes(1)) { return; }
            logged[session] = time.GetTimestamp();
        }
        static string Reading(bool? value) => value?.ToString().ToLowerInvariant() ?? "unknown";
        var target = string.Concat(session.Take(64).Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        var cause = footer is "targetEnded" or "noBinding" ? footer : SubmitGuard.Cause(idle, empty);
        if (cause == "other") { cause = "screenUnreadable"; }
        log($"submit deferred: target {target} reason={cause} idle={Reading(idle)} composerEmpty={Reading(empty)} footer={footer}");
    }
}

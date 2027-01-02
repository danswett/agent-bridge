using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// FABLE-TURNS-REVIEW step 9 (owner decision 3, Dec 16: the automatic cancel for the provable case is wanted and on by default).
// A headless session's turn is cancelled by the host when it is provably stuck: its keeper's fresh report (KeeperChannels.TurnOf)
// says a turn is open with mail held behind it, and for Hold the session has shown nothing running: idle, no background agent or
// shell, no question. The rule as first worded ("a sub-agent reported completed but the turn is still open") is not provable:
// Copilot writes subagent.completed once, after an agent's first run, and a main agent may wake a finished agent again (the Dec 16
// incident's looping agent had reported completed before it ran for two more hours). A turn held open by running work is
// never cancelled here; it is reported (the keeper's turn age, the held count) and a lead may cancel it with turn.cancel.
// Each turn is cancelled at most once (a busy inbox is tried again at the next pass), as the host (OriginKind.Host), through the
// same fenced CancelTurn as turn.cancel, keyed by session, turn and epoch so a retry after a host restart is the same operation.
// The quiet clock is the host's own observation, so a host restart starts it again. agents.headless.cancelStuckTurns false turns it off.
internal sealed class StuckTurnCancelService(Func<IReadOnlyList<(Session Session, bool Read)>> sessions, Func<string, bool> owns,
    Func<string, DateTimeOffset, KeeperTurn?> turnOf, Func<bool> enabled, Func<string, Guid, string, Guid, Origin, ReplyResult> cancel,
    TimeProvider time, Action<string> log)
{
    public static readonly TimeSpan Hold = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(30);
    // #7705 (B9): the loop waits for a session change or the nearest cancel's deadline, never less than Poll apart; Bound catches
    // what raises no change (a turn newly held behind in the inbox, the settings switch), so a cancel is at most Bound late.
    public static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);
    static readonly Origin Host = new(OriginKind.Host, "local", null);

    sealed record Watch(string Turn, Guid Epoch, long QuietFrom)
    {
        public bool Done { get; set; }
    }

    // S59 (#10771): how many of a session's held prompts are the host's own Chief wake; a turn held only by those is never stuck (the wake
    // would otherwise make a quiet open turn of the Chief's own cancellable). Ordinary mail still counts.
    // Null when they cannot be counted: then nothing is cancelled and the session's quiet is observed again from the next count.
    internal Func<string, int?>? HostWakesHeld { get; set; }

    readonly Dictionary<string, Watch> watched = new(StringComparer.OrdinalIgnoreCase);
    bool offSaid;

    public async Task RunAsync(ChangeWake wake, CancellationToken ct)
    {
        using (wake)
        {
            while (!ct.IsCancellationRequested)
            {
                wake.Begin();
                TimeSpan? due;
                try { due = Pass(); }
                catch (Exception e) when (e is not OperationCanceledException) { log($"stuck turn: pass failed: {e.GetType().Name}"); due = TimeSpan.Zero; }
                if (!await wake.WaitAsync(due, ct)) { return; }
            }
        }
    }

    internal TimeSpan? Pass()
    {
        if (!enabled())
        {
            if (!offSaid) { offSaid = true; log("stuck turn: off (agents.headless.cancelStuckTurns is false, or the agent settings are unreadable); no turn is cancelled"); }
            watched.Clear(); return null;
        }
        offSaid = false;
        var (now, at) = (time.GetUtcNow(), time.GetTimestamp());
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        TimeSpan? due = null;
        void Due(TimeSpan left) { if (due is not { } d || left < d) { due = left; } }
        foreach (var (session, read) in sessions())
        {
            if (!owns(session.Id) || turnOf(session.Id, now) is not { Held: > 0, Epoch: { } epoch } turn) { continue; }
            if ((HostWakesHeld is null ? 0 : HostWakesHeld(session.Id)) is not { } wakes) { watched.Remove(session.Id); continue; }
            if (turn.Held <= wakes) { continue; }
            seen.Add(session.Id);
            if (!watched.TryGetValue(session.Id, out var watch) || watch.Turn != turn.Turn || watch.Epoch != epoch) { watched[session.Id] = watch = new(turn.Turn, epoch, at); }
            if (watch.Done) { continue; }
            // A failed replay keeps the last good build, so its Idle is not evidence (#10267 Q33); the hold starts at the first clean read.
            if (!read) { watched.Remove(session.Id); continue; }
            if (!Quiet(session)) { watched[session.Id] = new(turn.Turn, epoch, at); continue; }
            var left = new[] { Hold - time.GetElapsedTime(watch.QuietFrom, at), Hold - (now - turn.Since), Hold - (now - session.StatusSince) }.Max();
            if (left > TimeSpan.Zero) { Due(left); continue; }
            var result = cancel(session.Id, Key(session.Id, turn.Turn, epoch), turn.Turn, epoch, Host);
            watch.Done = result.Outcome != AnswerOutcome.Busy;
            if (!watch.Done) { Due(TimeSpan.Zero); }
            log($"stuck turn: {Short(session.Id)} turn {turn.Turn} open {(int)(now - turn.Since).TotalMinutes} min with {turn.Held} held and nothing running: cancel {result.Outcome}{(result.Reason is { } why ? $" ({why})" : "")}");
        }
        foreach (var gone in watched.Keys.Where(id => !seen.Contains(id)).ToList()) { watched.Remove(gone); }
        return due;
    }

    // Nothing running: the agent is idle at its prompt with no background agent or shell, no task agent working (Copilot can end the main
    // turn while a sync one still runs; running ones are listed first) and no question waiting on the person. A shell
    // aged out of Activity.Background (past Limits.BackgroundShellStale) may still run, so the unaged view counts (as DeafSessionWatch).
    // An agent error's attention does not hold it (the turn ended on the error and nothing is left to finish it).
    static bool Quiet(Session s) => s.Status == SessionStatus.Idle && (s.BackgroundUnaged ?? s.Activity.Background) is null && s.Question is null
        && s.Subagents?.Any(a => a.Status == SubagentStatus.Working) != true
        && (s.Attention is null || s.Attention.Kind == AttentionKind.Error);

    internal static Guid Key(string session, string turn, Guid epoch)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"stuck-turn\n{session.ToLowerInvariant()}\n{turn}\n{epoch:D}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    static string Short(string id) => id.Length > 8 ? id[..8] : id;
}

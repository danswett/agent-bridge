using System.Collections.Concurrent;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// #8504: a Claude or Codex lane handoff that stops part way (its reserved text no longer proven, or the injector
// interrupted) used to leave the words typed so far in the input box, where the next text typed there, the owner's
// own included, was submitted on the end of them. Owner (A), Dec 12: the host may take out only its own
// never-submitted text, read back as such; anything else in the box is left alone and marked so nothing joins it.
public sealed partial class ReplyService
{
    // How many stopped handoffs in a row may each be offered again per session before the send stays unconfirmed.
    internal const int MaxWithdrawals = 2;
    const int WithdrawRounds = 16;
    // Sessions whose box may still hold words of a stopped handoff that could not be taken out, with the process they
    // were typed into: every later send to that process is refused as occupied until its box reads empty.
    readonly ConcurrentDictionary<string, (int Pid, string Words)> fragments = new(StringComparer.Ordinal);
    // Stopped handoffs per session since its last whole one, which bounds the stop, take out and offer again loop.
    readonly ConcurrentDictionary<string, int> withdrawals = new(StringComparer.Ordinal);

    // The one injector site for the keys a lane resume types into a Claude or Codex box: the recovery Enter and taking a
    // stopped handoff back out. Both are one fenced send held to the pinned box (#6337 ratchet: no new sites).
    Task<InjectionResult> ResumeKeysAsync(int pid, KeyPlan plan) => injector.InjectAsync(pid, plan);

    // Takes the typed start of `owned` back out of the box with end-of-line then clear-to-start, read back before
    // every press and after it, under the fence and screen checks the handoff was typed under, until the box reads
    // empty. Null when it does; "foreign-draft" when the box holds anything that is not the start of these words;
    // "composer-unverified" when it cannot be shown either way.
    async Task<string?> WithdrawAsync(AgentKind agent, int pid, string owned, Func<string?> fence, bool requireIdle, IReadOnlyList<ScreenRow> was)
    {
        for (var round = 0; round < WithdrawRounds; round++)
        {
            ConsoleScreen screen;
            try { screen = await injector.ReadScreenAsync(pid); }
            catch (Exception e) { log($"could not read the screen to take back a stopped handoff: {e.GetType().Name}"); return "composer-unverified"; }
            if (screen.Rows is not { } rows || Find(agent, rows, rows.Count, owned, screen.Cursor) is not { } box) { return "composer-unverified"; }
            if (box.Empty) { return null; }
            if (!box.Holds(owned) && !box.Begins(owned)) { return "foreign-draft"; }
            // Codex draws no rules round its box, so one that moved may have taken in rows above it: it is left alone.
            if (agent == AgentKind.Codex && was.Count > 0 && box.Rows[0].Row != was[0].Row) { return "composer-unverified"; }
            if (fence() is not null) { return "composer-unverified"; }
            var pinned = box.ForHandoff(agent, rows, requireIdle);
            if (pinned.Checks!.Any(c => !c.Passes(rows, screen.Cursor))) { return "composer-unverified"; }
            var plan = new KeyPlan([new KeySend("\u0005\u0015", false, 0, 0, pinned.Rows, pinned.Checks)]) { Proceed = fence };
            InjectionResult result;
            try { result = await ResumeKeysAsync(pid, plan); }
            catch (Exception e) { log($"the injector failed taking back a stopped handoff: {e.GetType().Name}"); return "composer-unverified"; }
            if (result.Status != InjectionStatus.Typed) { return "composer-unverified"; }
            await Task.Delay(options.PollInterval, options.Time);
        }
        return "composer-unverified";
    }

    // The lane's resume for a stopped handoff: "cleared" once its words are out of the box, so Parked offers the send
    // again under a fresh id; otherwise the reason it stays parked, retried under the delivery gate and typing slot.
    Func<Task<string?>> AgentWithdraw(Session session, string requestId, int pid, string owned, bool cleared, Func<string?> fence, bool requireIdle, IReadOnlyList<ScreenRow> was)
    {
        return async () =>
        {
            if (cleared) { return ReplyResult.ResumeCleared; }
            using var admission = gate.TryEnterDelivery();
            if (admission is null) { return "composer-unverified"; }
            var key = Guid.Parse(requestId);
            if (!gate.TryClaim(session.Id, key)) { return "composer-unverified"; }
            try
            {
                await gate.WaitToTypeAsync();
                try
                {
                    if (gate.HasUncertainWorker) { return "composer-unverified"; }
                    if (await WithdrawAsync(session.Agent, pid, owned, fence, requireIdle, was) is { } left) { return left; }
                    cleared = true;
                    fragments.TryRemove(session.Id, out _);
                    log($"took back a stopped lane handoff {requestId} from {Short(session.Id)}");
                    return ReplyResult.ResumeCleared;
                }
                finally { gate.DoneTyping(); }
            }
            finally { gate.Release(session.Id, key); }
        };
    }
}

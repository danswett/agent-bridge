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
    // P1: the box read empty before the host pressed anything, so its words may have been sent (a person's Enter, or the
    // agent taking the prompt): nothing was taken out, so the send is never offered again.
    internal const string EmptiedUnpressed = "emptied-unpressed";
    // #8527: the transcript moved past the handoff's boundary while it was being taken out, so an empty box no longer proves
    // the host's press emptied it (a queued Enter may have sent the words): nothing more is pressed or offered again.
    internal const string TranscriptAdvanced = "transcript-advanced";
    internal const string ForeignDraft = "foreign-draft";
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
    // empty. Null when it does after a press of its own; EmptiedUnpressed when it was empty before any; ForeignDraft when
    // the box holds anything that is not, character for character, the start of the `typed` characters of these words the
    // sends put there (or ever did, once `revoked`); TranscriptAdvanced when the transcript moved past the handoff's boundary
    // before a press or before an empty box could be credited to one; "composer-unverified" when it cannot be shown either way.
    // Codex ignores control characters sent as characters (only real key events edit its box), so its words come out with
    // the same two keys pressed as real Ctrl+E and Ctrl+U (SubmitKey.Clear); a box that ignores those too stays marked.
    async Task<string?> WithdrawAsync(AgentKind agent, int pid, string owned, int typed, Func<string?> fence, Func<bool> unchanged, bool revoked, bool requireIdle, IReadOnlyList<ScreenRow> was)
    {
        var pressed = false;
        for (var round = 0; round < WithdrawRounds; round++)
        {
            ConsoleScreen screen;
            try { screen = await injector.ReadScreenAsync(pid); }
            catch (Exception e) { log($"could not read the screen to take back a stopped handoff: {e.GetType().Name}"); return "composer-unverified"; }
            if (screen.Rows is not { } rows || Find(agent, rows, rows.Count, owned, screen.Cursor) is not { } box) { return "composer-unverified"; }
            if (box.Empty) { return !pressed ? EmptiedUnpressed : unchanged() ? null : TranscriptAdvanced; }
            // #8527: once the box held someone else's words it is never pressed on again, whatever it shows later.
            if (revoked) { return ForeignDraft; }
            // #8527 review (r4987542642): a box showing every planned word still claims only what was provably written.
            // #8742 P1 (Q17): Codex too needs the exact written words; a respaced or longer box is a person's edit.
            if (!box.BeginsExactly(agent, owned, typed)) { return ForeignDraft; }
            // Codex draws no rules round its box, so one that moved may have taken in rows above it: it is left alone.
            if (agent == AgentKind.Codex && was.Count > 0 && box.Rows[0].Row != was[0].Row) { return "composer-unverified"; }
            if (fence() is not null) { return "composer-unverified"; }
            if (!unchanged()) { return TranscriptAdvanced; }
            var pinned = box.ForHandoff(agent, rows, requireIdle);
            if (pinned.Checks!.Any(c => !c.Passes(rows, screen.Cursor))) { return "composer-unverified"; }
            var send = agent == AgentKind.Codex
                ? new KeySend("", SubmitKey.Clear, 0, 0, pinned.Rows, pinned.Checks)
                : new KeySend("\u0005\u0015", false, 0, 0, pinned.Rows, pinned.Checks);
            var plan = new KeyPlan([send]) { Proceed = fence, Final = fence };
            InjectionResult result;
            try { result = await ResumeKeysAsync(pid, plan); }
            catch (Exception e) { log($"the injector failed taking back a stopped handoff: {e.GetType().Name}"); return "composer-unverified"; }
            if (result.Status != InjectionStatus.Typed) { return "composer-unverified"; }
            pressed = true;
            await Task.Delay(options.PollInterval, options.Time);
        }
        return "composer-unverified";
    }

    // The lane's resume for a stopped handoff: "cleared" once its words are out of the box, so Parked offers the send
    // again under a fresh id; otherwise the reason it stays parked, retried under the delivery gate and typing slot.
    Func<Task<string?>> AgentWithdraw(Session session, string requestId, int pid, string owned, int typed, bool cleared, bool revoked, Func<string?> fence, Func<bool> unchanged, bool requireIdle, IReadOnlyList<ScreenRow> was)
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
                    var left = await WithdrawAsync(session.Agent, pid, owned, typed, fence, unchanged, revoked, requireIdle, was);
                    revoked |= left == ForeignDraft;
                    // P1: emptied without a press, its words may have been sent: the lane goes on unconfirmed, nothing offered again.
                    if (left == EmptiedUnpressed)
                    {
                        fragments.TryRemove(session.Id, out _);
                        log($"a stopped lane handoff {requestId} left {Short(session.Id)}'s box without the host taking it out; not offered again");
                        return null;
                    }
                    // #8527: the transcript moved, so what is or was in the box may have been sent: it stays marked, never offered again.
                    if (left == TranscriptAdvanced)
                    {
                        log($"a stopped lane handoff {requestId} for {Short(session.Id)} met a transcript that moved on; not offered again");
                        return null;
                    }
                    if (left is not null) { return left; }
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

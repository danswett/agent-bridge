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
    // Sessions whose box may still hold words of a stopped handoff that could not be taken out, with the process they
    // were typed into: every later send to that process is refused as occupied until its box reads empty.
    readonly ConcurrentDictionary<string, (int Pid, string Words)> fragments = new(StringComparer.Ordinal);
    // Stopped handoffs per session since its last whole one, which bounds the stop, take out and offer again loop.
    readonly ConcurrentDictionary<string, int> withdrawals = new(StringComparer.Ordinal);

    // The one injector site for the keys a lane resume types into a Claude or Codex box: the recovery Enter and taking a
    // stopped handoff back out. Both are one fenced send held to the pinned box (#6337 ratchet: no new sites).
    Task<InjectionResult> ResumeKeysAsync(int pid, KeyPlan plan) => injector.InjectAsync(pid, plan);

    // One stopped handoff's take-back, shared by the first try and every resume: Owned is only what the host proved it
    // typed; Unchanged holds the transcript to where the handoff began; Pressed survives a failed look after a clear; Lost,
    // once the box showed anything else or the transcript moved, means nothing is ever pressed for it again.
    internal sealed class Taking(AgentKind agent, int pid, string owned, Func<string?> fence, Func<bool> unchanged, bool requireIdle, IReadOnlyList<ScreenRow> was)
    {
        public AgentKind Agent { get; } = agent;
        public int Pid { get; } = pid;
        public string Owned { get; } = owned;
        public Func<string?> Fence { get; } = fence;
        public Func<bool> Unchanged { get; } = unchanged;
        public bool RequireIdle { get; } = requireIdle;
        public IReadOnlyList<ScreenRow> Was { get; } = was;
        public bool Pressed;
        public bool Lost;
    }

    // Whether the box shows exactly a start of `owned`, spaces and wraps as typed (Claude). Codex is never pressed.
    static bool OwnsStart(AgentKind agent, Composer box, string owned)
    {
        if (agent != AgentKind.Claude) { return box.Holds(owned) || box.Begins(owned); }
        static int Dense(string text) => text.Count(c => !char.IsWhiteSpace(c));
        var dense = Dense(box.Content);
        for (int n = owned.Length, seen = Dense(owned); n > 0 && seen >= dense; seen -= char.IsWhiteSpace(owned[--n]) ? 0 : 1)
        {
            if (seen == dense && box.HoldsExactly(agent, owned[..n])) { return true; }
        }
        return false;
    }

    // Takes the typed start of `Owned` back out of the box with end-of-line then clear-to-start, read back before
    // every press and after it (a last look follows the last press), under the fence, the transcript boundary and the
    // screen checks the handoff was typed under, until the box reads empty. Null when it does after a press of the host's
    // and the transcript has not moved; EmptiedUnpressed when it empties otherwise, so its words may have been sent;
    // "foreign-draft" when the box holds anything but a start of these words, or did once; "transcript-advanced" when the
    // transcript moved; "composer-unverified" when it cannot be shown either way. Codex is never pressed: it ignores control
    // characters sent as characters (only real key events edit its box), so its words are left marked instead.
    async Task<string?> WithdrawAsync(Taking t)
    {
        for (var round = 0; round <= WithdrawRounds; round++)
        {
            ConsoleScreen screen;
            try { screen = await injector.ReadScreenAsync(t.Pid); }
            catch (Exception e) { log($"could not read the screen to take back a stopped handoff: {e.GetType().Name}"); return "composer-unverified"; }
            if (screen.Rows is not { } rows || Find(t.Agent, rows, rows.Count, t.Owned, screen.Cursor) is not { } box) { return "composer-unverified"; }
            if (box.Empty) { return t.Pressed && !t.Lost && t.Unchanged() ? null : EmptiedUnpressed; }
            if (t.Lost) { return "foreign-draft"; }
            if (!t.Unchanged()) { t.Lost = true; return "transcript-advanced"; }
            if (!OwnsStart(t.Agent, box, t.Owned)) { t.Lost = true; return "foreign-draft"; }
            // Codex draws no rules round its box, so one that moved may have taken in rows above it: it is left alone.
            if (t.Agent == AgentKind.Codex && t.Was.Count > 0 && box.Rows[0].Row != t.Was[0].Row) { return "composer-unverified"; }
            if (round == WithdrawRounds || t.Agent == AgentKind.Codex || t.Fence() is not null) { return "composer-unverified"; }
            var pinned = box.ForHandoff(t.Agent, rows, t.RequireIdle);
            if (pinned.Checks!.Any(c => !c.Passes(rows, screen.Cursor))) { return "composer-unverified"; }
            string? Fenced() => t.Fence() ?? (t.Unchanged() ? null : "the transcript moved");
            var plan = new KeyPlan([new KeySend("\u0005\u0015", false, 0, 0, pinned.Rows, pinned.Checks)]) { Proceed = Fenced, Final = Fenced };
            InjectionResult result;
            try { result = await ResumeKeysAsync(t.Pid, plan); }
            catch (Exception e) { log($"the injector failed taking back a stopped handoff: {e.GetType().Name}"); return "composer-unverified"; }
            if (result.Status != InjectionStatus.Typed) { return "composer-unverified"; }
            t.Pressed = true;
            await Task.Delay(options.PollInterval, options.Time);
        }
        return "composer-unverified";
    }

    // The lane's resume for a stopped handoff: "cleared" once its words are out of the box, so Parked offers the send
    // again under a fresh id; otherwise the reason it stays parked, retried under the delivery gate and typing slot.
    Func<Task<string?>> AgentWithdraw(Session session, string requestId, Taking taking, bool cleared)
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
                    var left = await WithdrawAsync(taking);
                    // P1: emptied without a press, its words may have been sent: the lane goes on unconfirmed, nothing offered again.
                    if (left == EmptiedUnpressed)
                    {
                        fragments.TryRemove(session.Id, out _);
                        log($"a stopped lane handoff {requestId} left {Short(session.Id)}'s box without the host taking it out; not offered again");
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

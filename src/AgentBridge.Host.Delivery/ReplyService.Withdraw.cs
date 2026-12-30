using System.Collections.Concurrent;
using AgentBridge.Host.Core;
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
    // Past Codex's paste buffering, two to four seconds (docs/host-replies.md).
    static readonly TimeSpan CodexPasteSettle = TimeSpan.FromSeconds(5);
    // P1: the box read empty before the host pressed anything, so its words may have been sent (a person's Enter, or the
    // agent taking the prompt): nothing was taken out, so the send is never offered again.
    internal const string EmptiedUnpressed = "emptied-unpressed";
    // #8527: the transcript moved past the handoff's boundary while it was being taken out, so an empty box no longer proves
    // the host's press emptied it (a queued Enter may have sent the words): nothing more is pressed or offered again.
    internal const string TranscriptAdvanced = "transcript-advanced";
    internal const string ForeignDraft = "foreign-draft";
    // Sessions whose box may still hold words of a stopped handoff that could not be taken out, with the process they
    // were typed into (its start when known): every later send to that process is refused as occupied until its box reads empty.
    readonly ConcurrentDictionary<string, (int Pid, DateTimeOffset? Started, string Words)> fragments = new(StringComparer.Ordinal);
    // #8623: the marks are kept on disk so a host restart does not forget them; one read back is obeyed only for the same
    // process (id and start time) and only to refuse, and is dropped otherwise.
    IFragmentMarks? kept;
    readonly ConcurrentDictionary<string, FragmentMark> restored = new(StringComparer.Ordinal);

    public void UseMarks(IFragmentMarks marks)
    {
        kept = marks;
        IReadOnlyList<FragmentMark> all;
        try { all = marks.All(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"stopped-handoff marks could not be read back: {e.GetType().Name}"); return; }
        foreach (var mark in all)
        {
            // Copilot review (#9132): marks never expire by age; one whose process is confirmed gone is dropped on read back.
            if (Gone(AgentKind.Claude, mark.ProcessId, mark.ProcessStarted) && Gone(AgentKind.Codex, mark.ProcessId, mark.ProcessStarted))
            {
                try { marks.Drop(mark.Session); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"a stopped handoff's mark for {Short(mark.Session)} could not be removed: {e.GetType().Name}"); }
                continue;
            }
            restored[mark.Session] = mark;
        }
    }

    // #9132 review: the identity the handoff was fenced on, never a later lookup (a lost binding, or a reused process id).
    void Mark(string session, int pid, string words, SessionProcess? process)
    {
        var started = process is { StartedAt: { } s } && process.Id == pid ? s : (DateTimeOffset?)null;
        fragments[session] = (pid, started, words);
        restored.TryRemove(session, out _);
        if (kept is null) { return; }
        if (started is null)
        { log($"a stopped handoff's mark for {Short(session)} is kept in memory only: its process start is not known"); return; }
        try { kept.Save(new FragmentMark(session, pid, started.Value)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"a stopped handoff's mark for {Short(session)} could not be kept: {e.GetType().Name}"); }
    }

    void Unmark(string session)
    {
        if (!(fragments.TryRemove(session, out _) | restored.TryRemove(session, out _)) || kept is null) { return; }
        try { kept.Drop(session); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"a stopped handoff's mark for {Short(session)} could not be removed: {e.GetType().Name}"); }
    }

    // Whether pid's box is marked, judged on the one process snapshot the reply's stale check used (Copilot review, #9132: a
    // second lookup could see a rebind and drop the new process's mark). A mark for another process is dropped only once that
    // process is confirmed gone or its id reused with another start; while the live start is not known it holds, and one read
    // back after a restart is adopted once its start matches.
    bool Marked(string session, int pid, AgentKind agent, SessionProcess? snapshot)
    {
        var live = snapshot is { Id: var id, StartedAt: { } now } && id == pid ? now : (DateTimeOffset?)null;
        bool Ended(int recPid, DateTimeOffset? recStart) =>
            snapshot is { Id: var sid, StartedAt: { } at } && sid == recPid && recStart is { } r && at.UtcTicks != r.UtcTicks
            || Gone(agent, recPid, recStart);
        if (fragments.TryGetValue(session, out var f))
        {
            if (f.Pid == pid && (f.Started is not { } s || live is not { } n || n.UtcTicks == s.UtcTicks)) { return true; }
            if (Ended(f.Pid, f.Started)) { Unmark(session); }
            return false;
        }
        if (!restored.TryGetValue(session, out var mark)) { return false; }
        if (mark.ProcessId != pid || live is { } at2 && at2.UtcTicks != mark.ProcessStarted.UtcTicks)
        {
            if (Ended(mark.ProcessId, mark.ProcessStarted)) { Unmark(session); }
            return false;
        }
        if (live is null) { return true; }
        fragments[session] = (pid, mark.ProcessStarted, "");
        restored.TryRemove(session, out _);
        log($"a stopped handoff's mark for {Short(session)} was restored after a host restart");
        return true;
    }

    // Whether the process a mark was made for is confirmed no longer running: the agent's processes were listed in full and
    // none has its id with its start (an unknown start matches any). A list that cannot be read never confirms it, and an
    // unidentified runtime (its command line not read, which Windows lists while Known) with that id and start still holds it.
    bool Gone(AgentKind agent, int recPid, DateTimeOffset? recStart)
    {
        try
        {
            var observed = processes.Observe(agent);
            return observed.Known && !observed.Processes.Concat(observed.Unidentified)
                .Any(p => p.Id == recPid && (recStart is not { } r || p.StartedAt is not { } s || s.UtcTicks == r.UtcTicks));
        }
        catch (Exception e) { log($"stopped-handoff marks: could not list {agent} processes: {e.GetType().Name}"); return false; }
    }
    // Stopped handoffs per session since its last whole one, which bounds the stop, take out and offer again loop.
    readonly ConcurrentDictionary<string, int> withdrawals = new(StringComparer.Ordinal);

    // The one injector site for the keys a lane resume types into a Claude or Codex box: the recovery Enter, taking a
    // stopped handoff back out and the end-of-line look on a box one left marked. Each is one fenced send held to the pinned box (#6337 ratchet: no new sites).
    Task<InjectionResult> ResumeKeysAsync(int pid, KeyPlan plan) => injector.InjectAsync(pid, plan);

    // One stopped handoff's take-back, shared by the first try and every resume: Owned is what the handoff planned and
    // Typed how many of its characters the sends provably put there; Unchanged holds the transcript to where the handoff
    // began; Pressed survives a failed look after a clear; Lost, once the box showed anything else, means nothing is ever
    // pressed for it again; Probed, once the end-of-line look went (#8962 review), means the host's words are out and the box is
    // never cleared again, whichever take-back looks next.
    internal sealed class Taking(AgentKind agent, int pid, string owned, int typed, Func<string?> fence, Func<bool> unchanged, bool requireIdle, IReadOnlyList<ScreenRow> was, string? placeholder)
    {
        public AgentKind Agent { get; } = agent;
        public int Pid { get; } = pid;
        public string Owned { get; } = owned;
        public int Typed { get; } = typed;
        public Func<string?> Fence { get; } = fence;
        public Func<bool> Unchanged { get; } = unchanged;
        public bool RequireIdle { get; } = requireIdle;
        public IReadOnlyList<ScreenRow> Was { get; } = was;
        public string? Placeholder { get; } = placeholder;
        public bool Pressed;
        public bool Lost;
        public bool Probed;
    }

    // Takes the typed start of `Owned` back out of the box with clear-to-start, held to the cursor that proved where the
    // host's words end (#8962 review: a person's space after it reads as none, so it is never erased), read back before
    // every press and after it (a last look follows the last press), under the fence and screen checks the handoff was
    // typed under, until the box reads empty, then once more after an end-of-line that shows nothing is left past the cursor.
    // Null when it does after a press of the host's; EmptiedUnpressed when it was
    // empty before any; ForeignDraft when the box holds anything that is not, character for character, the start of the
    // `Typed` characters of these words the sends put there (or ever did); TranscriptAdvanced when the transcript moved past
    // the handoff's boundary before a press or before an empty box could be credited to one; "composer-unverified" when it
    // cannot be shown either way. Codex ignores control characters sent as characters (only real key events edit its box), so
    // its Ctrl+U is the real key (SubmitKey.Clear, #8504). Its footer's "? for shortcuts" is taken to show only while nothing is
    // typed, but that is not probed live, so an empty Codex box is credited only while its row is still the placeholder it
    // showed before the sends (#10593 review, Q40, Q37); words of a person's or ours under that footer stay unverified.
    async Task<string?> WithdrawAsync(Taking t)
    {
        long? emptySince = null;
        for (var round = 0; round <= WithdrawRounds + 1; round++)
        {
            ConsoleScreen screen;
            try { screen = await injector.ReadScreenAsync(t.Pid); }
            catch (Exception e) { log($"could not read the screen to take back a stopped handoff: {e.GetType().Name}"); return "composer-unverified"; }
            // #9003: Claude's box is proven against what the sends provably wrote, so a dialog phrase inside it is its own words.
            var reserved = t.Agent == AgentKind.Claude ? t.Owned[..Math.Clamp(t.Typed, 0, t.Owned.Length)] : t.Owned;
            if (screen.Rows is not { } rows) { return "composer-unverified"; }
            if (Find(t.Agent, rows, rows.Count, reserved, screen.Cursor) is not { } box)
            {
                // #9061 review: a Claude box hidden only by a dialog phrase among its words that are not, character for character,
                // the start of what was written (the whole plan, or the written start and one character more) is someone else's
                // now. Reading its words that way only marks that loss; nothing is ever pressed through it.
                if (t.Agent == AgentKind.Claude && ClaudeComposer.Find(rows, rows.Count, reserved, screen.Cursor, anyWords: true) is { Empty: false } seen
                    && !seen.BeginsExactly(t.Agent, t.Owned, t.Typed, screen.Cursor)) { t.Lost = true; return ForeignDraft; }
                return "composer-unverified";
            }
            // CCR r4987534367: Codex shows a pasted burst only after buffering it (two to four seconds, docs/host-replies.md), so
            // an empty box it was never pressed on is believed only once it has stayed empty past that.
            if (box.Empty && t.Agent == AgentKind.Codex && !t.Pressed)
            {
                emptySince ??= options.Time.GetTimestamp();
                if (options.Time.GetElapsedTime(emptySince.Value) < CodexPasteSettle) { round--; await Task.Delay(options.PollInterval, options.Time); continue; }
            }
            else { emptySince = null; }
            if (box.Empty && (!t.Pressed || t.Lost)) { return EmptiedUnpressed; }
            if (box.Empty && !t.Unchanged()) { return TranscriptAdvanced; }
            // #10593 review (Copilot): the placeholder alone on its row, the row under it blank and the caret on its first cell.
            if (box.Empty && t.Agent == AgentKind.Codex)
            {
                return box.Rows[0].Text == t.Placeholder && (box.Rows.Count < 2 || string.IsNullOrWhiteSpace(box.Rows[1].Text))
                    && screen.Cursor == new ScreenCell(2, box.Rows[0].Row) ? null : "composer-unverified";
            }
            // #8962 review: trimmed rows hide a person's space past the cursor, so after the Ctrl+E look only a known cursor on the
            // box's first cell credits the clear (Find already reads any other known cursor as a box not empty).
            if (box.Empty && t.Probed) { return screen.Cursor == new ScreenCell(2, box.Rows[1].Row) ? null : "composer-unverified"; }
            // Copilot review (#8962): Ctrl+U erased only up to the cursor, so a person's space after it still reads as an empty
            // box. Ctrl+E alone, held to the empty box's first cell, moves past any such space; a box no longer empty is not ours.
            if (box.Empty && (round > WithdrawRounds || screen.Cursor != new ScreenCell(2, box.Rows[1].Row) || t.Fence() is not null)) { return "composer-unverified"; }
            // #8527: once the box held someone else's words it is never pressed on again, whatever it shows later.
            if (!box.Empty && t.Lost) { return ForeignDraft; }
            // Copilot review (#8962): the end-of-line look follows a box already read empty, so words shown after it were typed by
            // someone else, even ones that match the handoff's start.
            if (!box.Empty && t.Probed) { t.Lost = true; return ForeignDraft; }
            // #8527 review (r4987542642): a box showing every planned word still claims only what was provably written.
            // #8742 P1 (Q17): Codex too, now that it is pressed: a respaced or longer box is a person's edit.
            if (!box.Empty && !box.BeginsExactly(t.Agent, t.Owned, t.Typed, screen.Cursor)) { t.Lost = true; return ForeignDraft; }
            // #8527 review (GsvUR): read before any reason not to press (a moved box or fence, the last round), so words
            // that may have been sent are never parked as unverified and offered again.
            if (!t.Unchanged()) { return TranscriptAdvanced; }
            // Codex draws no rules round its box, so one that moved may have taken in rows above it: it is left alone.
            if (t.Agent == AgentKind.Codex && t.Was.Count > 0 && box.Rows[0].Row != t.Was[0].Row) { return "composer-unverified"; }
            if (!box.Empty && (round >= WithdrawRounds || t.Fence() is not null)) { return "composer-unverified"; }
            var pinned = box.ForHandoff(t.Agent, rows, t.RequireIdle);
            // Copilot review (#8962): the cursor BeginsExactly accepted is held at the keys, as AgentClearOwn's, so a space typed
            // after this read moves it and nothing is pressed; Ctrl+U then erases only up to it, never Ctrl+E first.
            if (screen.Cursor is { } cursor) { pinned = pinned with { Checks = [.. pinned.Checks!, ScreenRowCheck.Cursor(cursor)] }; }
            if (pinned.Checks!.Any(c => !c.Passes(rows, screen.Cursor))) { return "composer-unverified"; }
            string? Fenced() => t.Fence() ?? (t.Unchanged() ? null : "the transcript moved");
            var key = box.Empty ? new KeySend("\u0005", false, 0, 0, pinned.Rows, pinned.Checks)
                : t.Agent == AgentKind.Codex ? new KeySend("", SubmitKey.Clear, 0, 0, pinned.Rows, pinned.Checks)
                : new KeySend("\u0015", false, 0, 0, pinned.Rows, pinned.Checks);
            var plan = new KeyPlan([key]) { Proceed = Fenced, Final = Fenced };
            InjectionResult result;
            try { result = await ResumeKeysAsync(t.Pid, plan); }
            catch (Exception e) { log($"the injector failed taking back a stopped handoff: {e.GetType().Name}"); return "composer-unverified"; }
            // #8624: a press its own fence stopped because the transcript moved meets a moved transcript, never offered again.
            if (result.Status != InjectionStatus.Typed) { return t.Unchanged() ? "composer-unverified" : TranscriptAdvanced; }
            if (box.Empty) { t.Probed = true; } else { t.Pressed = true; }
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
                        Unmark(session.Id);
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
                    Unmark(session.Id);
                    log($"took back a stopped lane handoff {requestId} from {Short(session.Id)}");
                    return ReplyResult.ResumeCleared;
                }
                finally { gate.DoneTyping(); }
            }
            finally { gate.Release(session.Id, key); }
        };
    }
}

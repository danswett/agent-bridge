using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

public sealed partial class ReplyService
{
    // `choose` (#6154), given the post-paste box, picks the submit key at this final fence; Idle adds the idle checks to its Enter.
    async Task<InjectionResult> InjectHandoffAsync(string session, int pid, KeyPlan keys, string words, bool requireIdle, bool allowBackgroundWait,
        Func<CopilotInputBoxState, (SubmitKey Key, bool Idle)?>? choose = null, string hint = "")
    {
        keys = keys with { Final = keys.Final ?? keys.Proceed };
        var pasted = await injector.InjectAsync(pid, keys with { Sends = [keys.Sends[0]] });
        if (pasted.Status != InjectionStatus.Typed) { return pasted; }
        // #6110: Copilot draws a paste over several frames. While the box passes every check and shows the start of the words,
        // it is read again within this safe point until it holds them all; anything else, or too long, sends no Enter.
        var started = options.Time.GetTimestamp();
        CopilotInputBoxState? box; bool noTurn; int left;
        while (true)
        {
            (_, _, _, box) = await InputBoxAsync(pid);
            noTurn = box is not null && CopilotInputBoxReader.Narrow(new(box.Rows, box.Content));
            left = box is not { Main: true, Complete: true, Shell: false, Vim: not CopilotVimMode.Normal }
                || noTurn && box.Working
                || requireIdle && (source.GetForDelivery(session) is not { } live || !SubmitGuard.Ready(live, box, allowBackgroundWait))
                // The CLI's hint, still drawn until the paste's first frame, is words not yet shown; a draft that stays is refused at the deadline.
                ? -1 : hint.Length > 0 && box.Content == hint ? words.Length : Left(box.Content, words);
            if (left <= 0 || options.Time.GetElapsedTime(started) >= TimeSpan.FromSeconds(2)) { break; }
            await Task.Delay(TimeSpan.FromMilliseconds(50), options.Time);
        }
        if (left != 0 || box is null || !Exact(box, words) && !SoftWrapped(box, words, initialSubmit: true))
        { return pasted with { Status = InjectionStatus.Interrupted, Detail = WorkerInjector.ScreenChangedPartway }; }

        var footerShift = box.Rows[^1].Row - keys.Sends[0].Expect![^1].Row;
        var (key, idle) = choose?.Invoke(box) ?? (keys.Sends[1].Submit, false);
        var submit = keys.Sends[1] with
        {
            Submit = key,
            Expect = box.Rows,
            Checks =
            [
                .. keys.Sends[1].Checks!.Select(c => c with
                { Row = c.Kind == ScreenCheck.NotStartingWith ? box.Rows[1].Row : c.Row + footerShift }),
                .. requireIdle || idle ? SubmitGuard.IdleChecks(box, box.Rows[^1].Row + 1) : Array.Empty<ScreenRowCheck>(),
                .. noTurn ? [new ScreenRowCheck(box.Rows[^1].Row + 1, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)] : Array.Empty<ScreenRowCheck>(),
            ],
        };
        var sent = await injector.InjectAsync(pid, keys with { Sends = [submit] });
        // A host-side fence refusal returns NothingTyped without worker records; it still proves no submit key went.
        var result = sent with { TextWritten = pasted.TextWritten, TextFingerprint = pasted.TextFingerprint, SubmitWritten = sent.Status == InjectionStatus.NothingTyped ? false : sent.SubmitWritten };
        return result.Status == InjectionStatus.Typed ? result : result with
        {
            Status = InjectionStatus.Interrupted,
            Detail = result.Detail is WorkerInjector.ScreenChanged or WorkerInjector.ScreenChangedPartway
                ? WorkerInjector.ScreenChangedPartway : result.Status == InjectionStatus.NothingTyped
                    ? "the final delivery check stopped Enter after the reply text was pasted; no further keys will be typed"
                    : "the Enter attempt ended after the reply text was pasted; submission is uncertain and no further keys will be typed",
        };
    }

    static bool Holds(string content, string words) => Left(content, words) == 0;

    // How much of the words a box still drawing them has yet to show: 0 when it holds them all, -1 when it shows anything else.
    static int Left(string content, string words)
    {
        var remaining = words.AsSpan();
        foreach (var row in content.Split('\n'))
        {
            if (!remaining.StartsWith(row, StringComparison.Ordinal)) { return -1; }
            // The screen reader removes renderer padding at wrap edges only, not spaces inside a row.
            remaining = remaining[row.Length..].TrimStart(' ');
        }
        return remaining.Length;
    }

    // Tests only: runs between opening the transcript and validating it in the unrecorded-handoff fence.
    internal Action? TranscriptOpened;

    static readonly TimeSpan RefusalRelog = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);

    // #6401: where interrupted pastes' proof is kept across a host restart; null keeps it in memory only.
    public IPasteResidues? Residues { get; set; }

    // #6401: a clear-only recovery for words an earlier host run left in this same process's box. It takes out only exactly those words,
    // with the existing fenced Ctrl+End, Ctrl+U and every screen, question and worker check; never Enter or a redelivery, and the original
    // send stays unconfirmed. Null, with the record dropped, once the session is seen in another process (or not as Copilot).
    // Unseen: the session or its process is not known yet, so the record is kept and may be tried again once it is.
    public (Func<Task<string?>>? Resume, bool Unseen) ResumeResidue(PasteResidue residue)
    {
        // Not seen yet (the lane can open before the first full session scan): kept for a later look, never dropped on absence alone.
        if (source.GetForDelivery(residue.Session) is not { } live || source.ProcessOf(residue.Session) is not { } process) { return (null, true); }
        if (live is not { Agent: AgentKind.Copilot, ProcessId: { } pid } session || pid != residue.ProcessId || process.Id != residue.ProcessId
            || process.StartedAt is not { } started || started.UtcTicks != residue.ProcessStarted.UtcTicks
            || !Guid.TryParseExact(residue.Request, "D", out _) || residue.Words.Length == 0)
        {
            try { Residues?.Drop(residue.Session, residue.Request); }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"lane resume {residue.Request} stale proof not removed from disk ({e.GetType().Name})"); }
            return (null, false);
        }
        var write = new InjectionResult(InjectionStatus.Interrupted, "restored after a host restart")
        { TextWritten = residue.Words.Length, TextFingerprint = InjectionResult.Fingerprint(residue.Words), SubmitWritten = false };
        log($"lane resume {residue.Request} restored after a host restart: {residue.Words.Length} owned characters");
        // The same target fences a live send's final effect checks, at every look and both key fences: that session, as Copilot with no
        // question, in this very process (id and start time, still running), and no launch hold, target guard or agent-ha-bridge probe.
        bool Same() => source.GetForDelivery(residue.Session) is { ProcessId: { } p } && p == residue.ProcessId
            && source.ProcessOf(residue.Session) is { Id: var id, StartedAt: { } s } && id == residue.ProcessId && s.UtcTicks == residue.ProcessStarted.UtcTicks;
        string? Fence(bool _) => probe.Active() is not null || LaunchHeld?.Invoke(residue.Session) is not null || guard.Refuse(residue.ProcessId) is not null
            || source.GetForDelivery(residue.Session) is not { Agent: AgentKind.Copilot, Question: null } || !Same()
            || !processes.GetAgentProcesses(AgentKind.Copilot).Any(p => p.Id == residue.ProcessId && p.StartedAt is { } t && t.UtcTicks == residue.ProcessStarted.UtcTicks)
            ? "the session's process or state changed since the host restarted" : null;
        var resume = ResumeHandoff(session, new ReplyRequest { Id = residue.Session, Request = residue.Request }, residue.Words, write, Fence, () => false, clearOnly: true);
        // A session seen in another process since lets this proof go for good, so the lane is never held for words no longer in that box.
        return (async () =>
        {
            if (source.GetForDelivery(residue.Session) is null || source.ProcessOf(residue.Session) is null || Same()) { return await resume(); }
            log($"lane resume {residue.Request} released: the session is in another process since the host restarted");
            try { Residues?.Drop(residue.Session, residue.Request); }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"lane resume {residue.Request} stale proof not removed from disk ({e.GetType().Name})"); }
            return null;
        }, false);
    }

    // The recovery Enter's ownership (owner decision 2026-12-06): the box must show exactly the typed words. One drawn row
    // only, so no hard newline can hide in a wrap, and only the renderer's glyph and one padding space may go, so typed
    // leading spaces count. A trailing space draws as nothing, so words ending in one are never owned.
    static bool Exact(CopilotInputBoxState box, string words) => box.Lines == 1 && words.Length > 0
        && words.IndexOfAny(['\n', '\r']) < 0 && !char.IsWhiteSpace(words[^1])
        && box.Rows[1].Text.Trim(' ') is var row && (row == "\u2503 " + words || row == "\u276F " + words);

    // #6199 review: fewer rows than the smallest line cap the window can have (#6110 Fit), so nothing scrolled out of sight
    // above. The footer's row bounds the window from below, so a capped box never reads as whole.
    static bool UnderCap(CopilotInputBoxState box) =>
        box.Rows[^1].Row + 2 is var height && box.Lines < Math.Min(Math.Max(3, (height - 4) / 2), height - 3);

    // #6199 review: the whole words a full paste left, soft-wrapped over rows, each row read back exactly in order. A break
    // drops one space only where the next word could not fit, or cuts a word only on a full row with no space. A person's
    // hard newline exactly at a wrap point draws the same; Ctrl+U then leaves the rows above it, and the next look parks them.
    // `owned` (owner A, Dec 12): the host's own never-submitted text in a plain box, read back exactly, may be taken back out.
    internal static bool SoftWrapped(CopilotInputBoxState box, string words, bool initialSubmit = false, bool owned = false)
    {
        var (rows, columns) = (box.Content.Split('\n'), box.Rows[^1].Text.TrimEnd().Length - 4);
        var framed = box.Rows[0].Text.TrimStart(' ').StartsWith('\u257B');
        if (rows.Length < 2 || rows.Length != box.Lines || columns <= 0
            || !framed && !initialSubmit && !owned
            || words.Length == 0 || char.IsWhiteSpace(words[0]) || char.IsWhiteSpace(words[^1]) || words.IndexOfAny(['\n', '\r']) >= 0 || Composer.Cells(words) < 0)
        { return false; }
        static int Cells(ReadOnlySpan<char> text) => Composer.Cells(text.ToString());
        var rest = words.AsSpan();
        // Owner A's plain box: continuation rows must start at exactly the first row's text column, so a person's added
        // indentation (which Trim would forgive) is never read as ours.
        var plainOwned = !framed && !initialSubmit && owned;
        var start = plainOwned ? box.Rows[1].Text.IndexOf('\u276F') + 2 : 0;
        for (var i = 0; i < rows.Length; i++)
        {
            // Framed rows retain leading edits; a plain box's continuation rows have renderer indentation.
            var prefix = framed ? "\u2503 " : i == 0 ? "\u276F " : "";
            if (rows[i].Length == 0 || box.Rows[1 + i].Text.Trim(' ') != prefix + rows[i] || !rest.StartsWith(rows[i], StringComparison.Ordinal)) { return false; }
            if (plainOwned && i > 0 && (start < 2 || box.Rows[1 + i].Text.TrimEnd(' ') != new string(' ', start) + rows[i])) { return false; }
            rest = rest[rows[i].Length..];
            if (i == rows.Length - 1 || rest.IsEmpty) { return rest.IsEmpty && i == rows.Length - 1; }
            // A cut word fills its row. CLI 1.0.127's plain box cuts one cell short of the rule's columns (the cursor's cell), seen live.
            if (rest[0] != ' ') { if (!initialSubmit && rows[i].Contains(' ') || Cells(rows[i]) < (framed ? columns : columns - 1)) { return false; } continue; }
            // Initial submit preserves legacy full-row wraps and padding between batched frames; recovery stays stricter.
            var spaces = initialSubmit ? rest.Length - rest.TrimStart(' ').Length : 1;
            rest = rest[spaces..];
            var word = rest.IndexOf(' ') is var end && end < 0 ? rest : rest[..end];
            // The cursor keeps a cell, so a word one cell short of the row still wraps.
            if (word.IsEmpty || Cells(rows[i]) is var used && (used < 0 || used + spaces + Cells(word) < columns)) { return false; }
        }
        return false;
    }

    // `unrecorded` marks a whole handoff whose Enter went without a recorded prompt: only its whole text, read back exactly,
    // is owned; any transcript advance seen at any step gives it up for good, and the transcript is checked again just
    // before the one Enter so a late record never gets a second submit. `recorded` (#6110): true, false once it never will, null not yet.
    Func<Task<string?>> ResumeHandoff(Session session, ReplyRequest request, string words, InjectionResult write,
        Func<bool, string?> authority, Func<bool?> recorded, Func<bool>? unrecorded = null, bool clearOnly = false)
    {
        string? owned = unrecorded is not null
            ? write.Status == InjectionStatus.Typed && write.TextWritten == words.Length && words.Length > 0
                && write.TextFingerprint == InjectionResult.Fingerprint(words) ? words : null
            : write.TextWritten is int length && length > 0 && length <= words.Length
            && (write.SubmitWritten ?? write.EnterWritten) == false && write.TextFingerprint == InjectionResult.Fingerprint(words[..length]) ? words[..length] : null;
        var reason = "composer-unverified";
        // #6401: a partial paste's proof is kept on disk too, so a host restart that loses this closure can still take ours back out of
        // the same process's box (ResumeResidue, clear-only). Dropped as soon as the proof is spent; a failed write only loses that.
        var residue = owned is not null && unrecorded is null && Residues is not null
            && source.ProcessOf(session.Id) is { Id: > 0, StartedAt: { } started } process && process.Id == session.ProcessId
            ? new PasteResidue(session.Id, process.Id, started, request.Request, owned) : null;
        if (residue is not null)
        {
            try { Residues!.Save(residue); }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"lane resume {request.Request} proof not kept on disk ({e.GetType().Name})"); }
        }
        // A proven-unsent owner steer must not sit pasted for the rest of a turn after a redraw.
        // An unrecorded Enter is uncertain, not unsent, and keeps its existing idle-only recovery.
        var workingSubmit = request is { Urgent: true, Sender.Owner: true, RequireIdle: false }
            && unrecorded is null && !clearOnly && owned == words;
        // Readiness comes from this recovery's fresh screen and live state; the original send's readiness read a pre-paste screen.
        bool Current(bool ready, bool allowWorking = false) => authority(false) is null && (!ready || !gate.HasUncertainWorker
            && source.GetForDelivery(session.Id) is { Question: null } live
            && (live.Status == SessionStatus.Idle || allowWorking && live.Status == SessionStatus.Working));
        // #6110: a refused look logs why, once per reason; one that keeps ownership leaves the Enter to the next safe point.
        // The same reason is logged again every ten minutes, so a lane held for hours shows in the log, not only its first look.
        string? refused = null;
        long refusedLogged = 0;
        int? drawing = null;
        // P0 (Dec 13, host log 20:11): a long paste whose read-back timed out draws over several frames, so a look that already shows the whole
        // words may come while the agent is still taking the paste in; an Enter then lands inside it. When the whole paste went and only its
        // Enter was withheld, the recovery Enter needs the same whole box on two looks at least SettleTime apart. And an Enter the transcript never records, with ours still in the box after it,
        // was absorbed: ours stays owned for one fenced clear at idle, never a second Enter.
        (string Content, long At)? settled = null;
        var mustSettle = unrecorded is null && owned == words; // the whole paste went, its Enter withheld when the read-back gave up
        var absorbed = false;
        // An absorbed Enter that was let go under a turn (an owner's steer): Copilot may have taken it, recorded only at its next model round,
        // so ours is taken back out only once no turn runs (by then a taken steer is recorded), never by an owner's preemption under the turn.
        var absorbedSteer = false;
        string? sentWords = null;
        string Refuse(string why, bool keep = false, string? shape = null)
        {
            if (!keep) { owned = null; }
            // Any look that does not see the settled whole box (a frame still drawing, a busy turn, a fence) starts the window over.
            if (why != "settling") { settled = null; }
            if (why != refused || options.Time.GetElapsedTime(refusedLogged) >= RefusalRelog)
            { log($"lane resume {request.Request} refused={why}{(why == refused ? " still" : "")}{(shape is null ? "" : " " + shape)}"); refusedLogged = options.Time.GetTimestamp(); }
            refused = why; return reason;
        }
        // #6110: the transcript is read first, keyless, so a record behind a person's draft delivers; once released, only it is read.
        var released = false;
        // Owner (A): ours was taken back out with no Enter ever sent; an empty box with nothing recorded since may be offered again.
        var takenBack = false;
        string? Observed(bool? seen) => seen switch { true => ReplyResult.ResumeDelivered, null => ReplyResult.ResumeWatching, false => null };
        // Each way a park lets go of its proof is logged once, with why: a release on a box read empty mid-turn, whose words a redraw then
        // shows again, leaves only composerNotEmpty behind, and without this line the cause cannot be told apart later.
        var releaseLogged = false;
        void Released(string why)
        {
            if (releaseLogged) { return; }
            releaseLogged = true;
            log($"lane resume {request.Request} released: {why}; session {source.GetForDelivery(session.Id)?.Status.ToString().ToLowerInvariant() ?? "unknown"}");
        }
        return async () =>
        {
            var result = await Next();
            if (owned is null && residue is not null)
            {
                try { Residues!.Drop(residue.Session, residue.Request); residue = null; }
                catch (Exception e) when (e is not OutOfMemoryException) { log($"lane resume {request.Request} spent proof not removed from disk ({e.GetType().Name})"); }
            }
            return result;
        };
        async Task<string?> Next()
        {
            if (recorded() is var seen && (seen == true || released))
            {
                // Recorded: the agent took ours, so nothing is left to own here, on disk either.
                if (seen == true) { owned = null; Released("recorded in the transcript"); }
                return Observed(seen);
            }
            return await Look(seen);
        }
        async Task<string?> Look(bool? seen)
        {
            using var admission = gate.TryEnterDelivery();
            if (admission is null) { return Refuse("lifecycle", keep: true); }
            // Latched before any busy or claim return: an advance later truncated away still relinquishes.
            if (unrecorded is not null && (seen == false || !unrecorded())) { owned = null; }
            var key = Guid.Parse(request.Request);
            if (!gate.TryClaim(session.Id, key)) { return Refuse("claim", keep: true); }
            try
            {
                await gate.WaitToTypeAsync();
                try
                {
                    if (gate.HasUncertainWorker) { return Refuse("uncertain", keep: true); }
                    var screen = await InputBoxAsync(session.ProcessId!.Value);
                    // An empty box: the words went, and the transcript says whether the agent took them.
                    if (screen.Box is not null)
                    {
                        var since = recorded();
                        // An empty box under a turn does not spend the proof: the box read empty mid-turn and then showed ours again
                        // (live, Dec 13, 00:49), and once let go, nothing could take ours back out. Ours stays owned until the box
                        // reads empty at idle, the transcript records it, or we took it out ourselves; if ours shows again, the
                        // next look takes it back out as before.
                        if (owned is not null && since != true && screen.State is { Working: true })
                        { return Refuse("emptied-under-turn", keep: true); }
                        owned = null; released = true;
                        Released($"the box read empty{(takenBack ? " after ours was taken out" : "")}{(screen.State?.Working == true ? " under a turn" : "")}, recorded {(since switch { true => "yes", false => "no", null => "not yet" })}");
                        return takenBack && since is null ? ReplyResult.ResumeCleared : Observed(since);
                    }
                    // Anything drawn after ours went (a restored draft, an unreadable box) spends the proof that the box was emptied by us.
                    takenBack = false;
                    if (screen.State is not { Main: true, Complete: true, Shell: false,
                        Vim: not CopilotVimMode.Normal, Content.Length: > 0 } box)
                    {
                        // #6307: a whole box over a row the reader does not know (a picker, a notice) still draws ours. Dropping
                        // them here parked the lane for good once the row went: keep them, type nothing, and let the next look
                        // that reads the box again check everything before taking them out.
                        return Refuse("unreadable", keep: owned is not null
                            && screen.State is { Main: false, Complete: true, Content.Length: > 0 } drawn && Left(drawn.Content, owned) >= 0);
                    }
                    if (owned is null) { return Refuse("not-owned"); }
                    // A box still drawing shows only the start of the words: they stay owned for the next look (#6110). The
                    // same start on two looks is not drawing (#6307): that prefix alone is ours and is taken back out below.
                    // It only names what this look's clear may take; `owned` stays the whole proof until a clear happens, so the
                    // whole words drawn again later are still ours. An unrecorded handoff owns only its whole words and never clears.
                    var text = owned;
                    if (Left(box.Content, owned) is var left && left > 0)
                    {
                        if (left != drawing || unrecorded is not null) { drawing = left; return Refuse("incomplete", keep: true); }
                        text = owned[..^left].TrimEnd(' ');
                    }
                    if (left < 0) { reason = "foreign-draft"; return Refuse("not-holds"); }
                    // Holds forgives wrap padding; the recovery Enter does not, so an unexact or ambiguous box fails closed.
                    if (unrecorded is not null && !Exact(box, owned)) { return Refuse("inexact"); }
                    if (unrecorded?.Invoke() == false) { return Refuse("recorded"); }
                    if (request.RequireSoftWrap && box.Lines > 1 && !SoftWrapped(box, text)) { return Refuse("inexact"); }
                    // A lapse may keep ours owned, but never undo a keyless observation of replacement text.
                    if (!Current(false)) { return Refuse("authority", keep: true); }
                    var footer = box.Rows[^1].Row + 1;
                    var workingReady = workingSubmit && text == words && Exact(box, words)
                        && !CopilotInputBoxReader.Narrow(new(box.Rows, box.Content));
                    // A partial paste is never a complete message, and a Queue attempt never falls back to Enter.
                    if (clearOnly || absorbed || text.Length < words.Length || box.Working && !workingReady || !Current(true, workingReady))
                    {
                        // Words an Enter may have put in under a turn are never preempted: only an idle box (or a background wait) clears them.
                        var preempt = box.Working && !absorbedSteer && request.OwnerWaiting?.Invoke() == true;
                        // #6199: an interrupted paste left waiting for idle merged with a person's later words. While no turn
                        // generates, or a current owner needs the box, only ours is taken out: one row or soft-wrapped, no Enter,
                        // never ESC. Ctrl+End then Ctrl+U deletes the whole unbroken line, however it wraps (ClearAsync), so a
                        // box at its line cap, whose rows above may hide a person's words, is never cleared, one row or many.
                        // Under 80 columns a turn's or background wait's footer drops the shell and vim labels, so no mode is proven.
                        // Each hold names its own cause; the box's shape is counts only, never its words.
                        var shape = $"lines={box.Lines} height={box.Rows[^1].Row + 2} owned={text.Length}";
                        if (unrecorded is not null) { return Refuse("unrecorded", keep: true); }
                        if (box.Working && !box.BackgroundWait && !box.BackgroundOnly && !preempt) { return Refuse("busy", keep: true); }
                        if (!UnderCap(box)) { return Refuse("capped", keep: true, shape); }
                        if (!Exact(box, text) && !SoftWrapped(box, text, owned: true)) { return Refuse("wrap-unmatched", keep: true, shape); }
                        if ((box.Working || box.BackgroundWait || box.BackgroundOnly) && CopilotInputBoxReader.Narrow(new(box.Rows, box.Content)))
                        { return Refuse("narrow", keep: true); }
                        string? Fenced() => Current(false) && !gate.HasUncertainWorker && source.GetForDelivery(session.Id) is { Question: null }
                            && (!preempt || request.OwnerWaiting?.Invoke() == true)
                            ? null : "recovery authority changed";
                        var clear = new KeyPlan([new KeySend("\u001b[1;5F\u0015", false, 0, 0, box.Rows,
                        [
                            new(footer, ScreenCheck.WithAny, CopilotInputBoxReader.FooterSigns),
                            new(footer, ScreenCheck.WithoutParts, CopilotInputBoxReader.UnsafeFooter),
                            .. !preempt ? SubmitGuard.IdleChecks(box, footer, held: true) : Array.Empty<ScreenRowCheck>(),
                            new(footer + 1, ScreenCheck.BlankFrom, []),
                            new(box.Rows[1].Row, ScreenCheck.NotStartingWith, CopilotInputBoxReader.Bang),
                        ])]) { Proceed = Fenced, Final = Fenced };
                        var held = owned; owned = null;
                        var cleared = await injector.InjectAsync(session.ProcessId!.Value, clear);
                        // Nothing reached the console, so ours is still exactly in the box for the next safe look; any other
                        // failure may have sent part of the keys, and ownership is gone.
                        if (cleared.Status == InjectionStatus.NothingTyped) { owned = held; return Refuse("fence", keep: true); }
                        if (cleared.Status != InjectionStatus.Typed) { return Refuse("fence"); }
                        log($"lane resume {request.Request} removed {text.Length} owned characters");
                        takenBack = true;
                        return reason;
                    }
                    if (mustSettle && (settled is not { } first || first.Content != box.Content || options.Time.GetElapsedTime(first.At) < options.RecoverySettle))
                    {
                        if (settled?.Content != box.Content) { settled = (box.Content, options.Time.GetTimestamp()); }
                        Refuse("settling", keep: true);
                        return ReplyResult.ResumeSettling;
                    }
                    // Asked before the worker starts and again by the attached worker just before the Enter (#5993).
                    string? Fence() => !Current(true, workingReady) ? "recovery authority changed" : unrecorded?.Invoke() == false ? "the reply was recorded meanwhile" : null;
                    var plan = new KeyPlan([new KeySend("", SubmitKey.Enter, 0, 0, box.Rows,
                    [
                        new(footer, ScreenCheck.WithAny, CopilotInputBoxReader.FooterSigns),
                        new(footer, ScreenCheck.WithoutParts, CopilotInputBoxReader.UnsafeFooter),
                        .. !workingReady ? [new ScreenRowCheck(footer, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)] : Array.Empty<ScreenRowCheck>(),
                        new(footer + 1, ScreenCheck.BlankFrom, []),
                        new(box.Rows[1].Row, ScreenCheck.NotStartingWith, CopilotInputBoxReader.Bang),
                    ])]) { Proceed = Fence, Final = Fence };
                    var unsent = owned; owned = null;
                    sentWords = unsent;
                    // Only a workingReady Enter goes without the idle footer check, so only it may have gone in under a turn.
                    absorbedSteer = workingReady;
                    var sent = await injector.InjectAsync(session.ProcessId!.Value, plan);
                    if (sent.Status == InjectionStatus.NothingTyped && workingSubmit) { owned = unsent; return Refuse("fence", keep: true); }
                    if (sent.Status != InjectionStatus.Typed) { return Refuse("fence"); }
                    log($"lane recovered {request.Request}");
                }
                finally { gate.DoneTyping(); }
            }
            finally { gate.Release(session.Id, key); }
            // Await a late record keylessly, retaining admission but releasing typing and the claim.
            var taken = recorded();
            for (var entered = options.Time.GetTimestamp(); taken is null && options.Time.GetElapsedTime(entered) < options.ConfirmTimeout; taken = recorded())
            { await Task.Delay(options.PollInterval, options.Time); }
            // Not recorded: the Enter may have been absorbed by a paste still arriving. Ours stays owned for one fenced clear at idle (the
            // clear branch above), never a second Enter; an unrecorded handoff, whose whole Enter already went, keeps its no-clear rule.
            // An owner's Enter let go under a turn keeps ours too, but only for a clear once no turn runs (absorbedSteer).
            if (taken != true && unrecorded is null) { (owned, absorbed) = (sentWords, true); }
            return taken == true ? ReplyResult.ResumeDelivered : reason;
        }
    }

    // MSGREL-4B: the Claude/Codex recovery Enter owns only one drawn input row reading exactly the prompt glyph, one
    // padding space and the whole words, so no wrap, hard newline or trailing space can hide a difference.
    internal static bool AgentExact(AgentKind agent, Composer box, string words) => words.Length > 0
        && words.IndexOfAny(['\n', '\r']) < 0 && !char.IsWhiteSpace(words[^1])
        && (agent == AgentKind.Claude
            ? box.Rows.Count == 3 && box.Rows[1].Text.Trim(' ') is { Length: > 2 } row && row[0] is '>' or '\u276F'
                && row[1] is ' ' or '\u00A0' && row[2..] == words
            : box.Rows.Count == 1 && box.Rows[0].Text.Trim(' ') == "\u203A " + words);

    // The Claude/Codex form of ResumeHandoff's unrecorded case (#5977): a lane handoff whose whole words were typed and
    // whose Enter went with nothing recorded since may press one more fenced Enter, once, while the box shows exactly them.
    // `confirm` watches the transcript from the original boundary, as the send's own confirmation did.
    Func<Task<string?>> AgentResumeHandoff(Session session, string requestId, string words, Func<string?> authority, Func<bool> unrecorded,
        Func<Task<ReplyResult>> confirm)
    {
        var agent = session.Agent;
        string? owned = words.Length > 0 ? words : null;
        var reason = "composer-unverified";
        bool Current(bool ready) => authority() is null && (!ready || !gate.HasUncertainWorker
            && source.GetForDelivery(session.Id) is { Status: SessionStatus.Idle, Question: null });
        return async () =>
        {
            using var admission = gate.TryEnterDelivery();
            if (admission is null) { return reason; }
            if (!unrecorded()) { owned = null; }
            var key = Guid.Parse(requestId);
            if (!gate.TryClaim(session.Id, key)) { return reason; }
            try
            {
                await gate.WaitToTypeAsync();
                try
                {
                    if (gate.HasUncertainWorker) { return reason; }
                    ConsoleScreen screen;
                    try { screen = await injector.ReadScreenAsync(session.ProcessId!.Value); }
                    catch (Exception e) { log($"could not read the screen for lane recovery {requestId}: {e.GetType().Name}"); owned = null; return reason; }
                    if (screen.Rows is not { } rows || Find(agent, rows, rows.Count, owned) is not { } box) { owned = null; return reason; }
                    if (box.Empty) { owned = null; return null; }
                    if (!Current(false)) { owned = null; return reason; }
                    if (owned is null || !box.Holds(owned))
                    { if (owned is not null) { reason = "foreign-draft"; } owned = null; return reason; }
                    if (!AgentExact(agent, box, owned) || !unrecorded()) { owned = null; return reason; }
                    var pinned = box.ForHandoff(agent, rows, requireIdle: true);
                    if (pinned.Checks!.Any(c => !c.Passes(rows)) || !Current(true)) { return reason; }
                    string? Fence() => !Current(true) ? "recovery authority changed" : !unrecorded() ? "the reply was recorded meanwhile" : null;
                    var plan = new KeyPlan([new KeySend("", SubmitKey.Enter, 0, 0, pinned.Rows, pinned.Checks)]) { Proceed = Fence, Final = Fence };
                    owned = null;
                    if ((await injector.InjectAsync(session.ProcessId!.Value, plan)).Status != InjectionStatus.Typed) { return reason; }
                    log($"lane recovered {requestId}");
                }
                finally { gate.DoneTyping(); }
            }
            finally { gate.Release(session.Id, key); }
            // #4791 item 4: the fence held nothing recorded since the boundary up to the Enter, so the agent recording these
            // words now took that Enter: the send is delivered. Watched after typing is released; unseen leaves it parked.
            return await confirm() is { Outcome: AnswerOutcome.Delivered, Stage: not ReplyStage.Queued } ? ReplyResult.ResumeDelivered : reason;
        };
    }
}

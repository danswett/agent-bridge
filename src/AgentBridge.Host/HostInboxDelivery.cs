using System.Collections.Concurrent;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// L5 activation cut 2 and the inbox side of headless launch L3c-2 (session-adoption.md section 7; Eng's L5 ruling: InboxHost runs in the
// keeper). Where an inbox-owned session's input goes on this host: a person's reply and an agent's mail (ReplyOptions.InboxReply and
// LiteDeliver.InboxReply) and its launch's first prompt are each one append to the signed-in account's store (InboxReplies), after which
// the session's keeper is woken. A wake is a hint: the keeper's drain also runs on its timer, so a lost wake (no keeper connected yet, a
// failed send) loses nothing. Custody is taken only for a session that store affirmatively records as inbox-owned, and never while the host
// is read-only (as for typed replies); anything uncertain is busy, retried by the sender, and never typed.
// The first prompt is held from the launch (HeadlessLauncher.HoldFirstPrompt), with the account it launched under, until keeper.session
// commits the session as inbox-owned (DeliverFirstPrompt, on every ack), and is appended under the launch's request id to that account's
// store only, so a repeat is the same operation, never a second turn. It is held in memory only (no store schema change; NATIVE and
// MESSAGING, Dec 14): a host restart between the launch and keeper.session loses it, and that session starts with an empty inbox.
// A reply's attachments are claimed from the console's AttachmentStore (the same uploads, limits and peer binding as a typed reply), staged
// privately, and named in the appended prompt (InboxPrompt) for the keeper to hand the agent; they are consumed once the store takes custody and
// released otherwise. A retry of a reply that was taken finds its staged files again (Staged), so its envelope is the same bytes and the store
// reports the first operation instead of a conflict.
internal sealed class HostInboxDelivery(HostInbox inbox, Func<string?> account, Func<string?> readOnly, Func<string, CancellationToken, Task<bool>> wake,
    Func<DateTimeOffset> clock, Action<string> log) : IDisposable
{
    // As many held prompts as the store keeps launches (InboxStore.MaxLaunches); one never committed is let go at once when its
    // launch is refused (Release), or after HeldFor otherwise.
    // One whose keeper committed its session is kept until the store decides, retried in the background while busy for up to RetryFor.
    internal const int MaxHeld = 128;
    internal static readonly TimeSpan HeldFor = TimeSpan.FromHours(1);
    internal static readonly TimeSpan RetryFor = TimeSpan.FromHours(24);
    internal TimeSpan BusyRetry { get; init; } = TimeSpan.FromSeconds(2);
    internal TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromMinutes(1);
    const int BusyTries = 3;
    internal const string Unavailable = "inbox:unavailable";
    internal const string AppendUnknown = "inbox:append-unknown";
    internal const string HandingOver = "host:handing-over";
    // True once this host accepted a supervisor's hand-over (#8403): new replies, answers and held first prompts are then busy, for the next host.
    internal Func<bool>? Leaving { get; set; }
    // Where a reply's attachments come from; null on a host that takes none (hello does not offer sessions.attach).
    internal AttachmentStore? Attachments { get; set; }
    // An attachment reply's staged files, by session and request key, for its retries: as many as MaxStaged (the oldest goes first), each for
    // StagedFor, well inside the staged copies' own AttachmentOptions.KeepStagedFor. Pending: the claim of an append that failed part way, so
    // the store may or may not hold it; a retry with the same files settles it, and one never retried is taken as sent when it goes.
    internal const int MaxStaged = 256;
    internal static readonly TimeSpan StagedFor = TimeSpan.FromHours(1);
    sealed record Staged(string Peer, string Ids, string? Text, IReadOnlyList<InboxPromptFile> Files, DateTimeOffset At, Claim? Pending);
    readonly Dictionary<(string Session, Guid Request), Staged> staged = []; // under `staging`
    readonly SemaphoreSlim staging = new(1, 1);
    // A launch's first prompt, held from the launch until its session's store takes it. Bytes: its append's payload, for the room check;
    // Attached: its attachments (#8288 row 11), claimed and staged when it was held, consumed once the store takes it, released otherwise.
    sealed record Attached(AttachmentStore Store, Claim Claim, IReadOnlyList<AttachmentRef> Refs, IReadOnlyList<InboxPromptFile> Files);
    readonly ConcurrentDictionary<Guid, (string Prompt, string Peer, string Account, DateTimeOffset At, DateTimeOffset? Committed, long Bytes, Attached? Files)> held = new();
    readonly object holding = new(); // Hold's room check and add (#8568)
    readonly Dictionary<Guid, Task> retries = [];
    readonly CancellationTokenSource stopping = new();

    // How long the session's current turn has run, or null when none is open; a queued reply then tells its sender it is held behind that
    // turn (an ACP session takes one prompt per turn, so mail waits for the turn to end), not merely queued.
    internal Func<string, TimeSpan?>? TurnAge { get; set; }
    // #10374 (A): told of each person's message the store took, so a session an update holds is given back to read it; agent mail waits.
    internal Action<string>? PersonWrote { get; set; }

    public async Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer, CancellationToken ct)
    {
        var result = await AppendAsync(account(), request, peer, ct, first: false);
        // Only a sender marked the owner's (Eng R8): agent mail can come without a Sender (LiteDeliver's typed path when the session turns
        // inbox-owned under it, ReplyService routing it to the inbox), and must not wake. Unmarked person paths wait for MaxHeld.
        // Not on a host handing over, where a retry only replays its outcome (Copilot on #10794).
        if (request.Sender is { Owner: true } && result.Outcome == AnswerOutcome.Queued && Leaving?.Invoke() != true)
        {
            try { PersonWrote?.Invoke(request.Id); }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"inbox: a held session could not be woken for a person's message ({e.GetType().Name})"); }
        }
        // Only mail still queued waits for the turn: an admitted one (an injected steer), one being cancelled, or one the dispatcher holds
        // for good (revision-limit, no-effect retries spent: it does not run when the turn ends) is not held behind it.
        return result is { Outcome: AnswerOutcome.Queued, Reason: { } reason } && reason.StartsWith(ReplyResult.InboxQueued, StringComparison.Ordinal) &&
            reason is not (ReplyResult.InboxQueued + "provider-admitted" or ReplyResult.InboxQueued + "cancel-requested") &&
            !reason.StartsWith(ReplyResult.InboxQueued + InboxHost.Held, StringComparison.Ordinal) &&
            Held(request.Id) is { } age ? result with { Reason = $"{reason}; held behind a turn running {(int)age.TotalMinutes} min" } : result;
    }

    TimeSpan? Held(string session)
    {
        try { return TurnAge?.Invoke(session); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    // Headless ask_user Q3: the open form a session's keeper reported (keeper.question), by session and bridge question id; null: not reported.
    internal Func<string, Guid, KeeperQuestions.Asked?>? OpenQuestion { get; set; }

    // A person's answer to an inbox-owned session's form (AnswerOptions.InboxAnswer): one Answer append to the signed-in account's store, fenced
    // on the epoch and turn its keeper reported, then the keeper woken. A form its keeper has not reported (yet, or since a host restart) is
    // busy, retried by the sender, never typed.
    public Task<AnswerResult> AnswerAsync(AnswerRequest request, string? peer, CancellationToken ct)
    {
        if (readOnly() is { } off) { return Task.FromResult(new AnswerResult(AnswerOutcome.Refused, off)); }
        if (account() is not { Length: > 0 } owner) { return Task.FromResult(new AnswerResult(AnswerOutcome.Busy, Unavailable)); }
        try
        {
            if (inbox.OrCreate() is not { } store) { return Task.FromResult(new AnswerResult(AnswerOutcome.Busy, Unavailable)); }
            var question = request.ToolCall is { Length: > 0 } call ? CopilotAcpAdapter.PermissionQuestionId(request.Id, call) : CopilotAcpAdapter.FormQuestionId(request.Id, request.Question);
            var replies = new InboxReplies(owner, () => store, session => _ = WakeAsync(session), clock);
            if (replies.Answered(request, peer, question) is { } known) { return Task.FromResult(known); }
            // After the retained outcome (Copilot on #10794): a retry of an answer taken is told it; only new work is busy.
            if (Leaving?.Invoke() == true) { return Task.FromResult(new AnswerResult(AnswerOutcome.Busy, HandingOver)); }
            if (store.OwnerOf(request.Id) != InputOwner.Inbox) { return Task.FromResult(new AnswerResult(AnswerOutcome.Busy, "inbox:not-owned")); }
            if (OpenQuestion?.Invoke(request.Id, question) is not { } open) { return Task.FromResult(new AnswerResult(AnswerOutcome.Busy, "inbox:question-not-open")); }
            return Task.FromResult(replies.Answer(request, peer, question, open.Epoch, open.Turn));
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"inbox: an answer for {request.Id} did not complete ({e.GetType().Name})");
            return Task.FromResult(new AnswerResult(AnswerOutcome.Busy, Unavailable));
        }
    }

    // An answer this host already admitted under that request (AnswerOptions.InboxAnswered): its retained outcome, read before the form's
    // own checks, so a retry after its form closed (or a host restart) is told what happened, never stale; null for one not admitted here.
    public AnswerResult? Answered(AnswerRequest request, string? peer)
    {
        if (account() is not { Length: > 0 } owner) { return null; }
        try
        {
            return inbox.OrCreate() is not { } store ? null
                : new InboxReplies(owner, () => store, _ => { }, clock).Answered(request, peer, request.ToolCall is { Length: > 0 } call
                    ? CopilotAcpAdapter.PermissionQuestionId(request.Id, call) : CopilotAcpAdapter.FormQuestionId(request.Id, request.Question));
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"inbox: an answer's outcome for {request.Id} could not be read ({e.GetType().Name})");
            return null;
        }
    }

    // The envelope names the account, and the store refuses another account's (busy), so a sign-in change never moves input across accounts.
    async Task<ReplyResult> AppendAsync(string? owner, ReplyRequest request, string? peer, CancellationToken ct, bool first, IReadOnlyList<InboxPromptFile>? files = null)
    {
        // Read-only refuses a reply as typed replies are refused; a held first prompt waits for it to lift instead.
        if (readOnly() is { } off) { return new(first ? AnswerOutcome.Busy : AnswerOutcome.Refused, off); }
        if (string.IsNullOrEmpty(owner)) { return new(AnswerOutcome.Busy, Unavailable); }
        InboxStore? store;
        try { store = inbox.OrCreate(); }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        { log($"inbox: the store for {request.Id} did not open ({e.GetType().Name})"); return new(AnswerOutcome.Busy, Unavailable); }
        if (store is null) { return new(AnswerOutcome.Busy, Unavailable); }
        try
        {
            // New work is busy on a host that is leaving. Copilot on #10794: a retry of a reply already taken is told its retained outcome
            // instead, and one that may be held but cannot be matched here is unconfirmed: busy would tell its sender nothing was sent. Q43
            // on #10796: a launch's first prompt is appended all the same (its launch answered Started, so nobody would retry it), unwoken.
            if (Leaving?.Invoke() == true && !first) { return LeavingReply(store, owner, request, peer); }
            // Read before the store finds a request it already took (a replay across an ownership flip): unconfirmed, never a busy its sender
            // vouches nothingSent; only InboxReplies' gate, after that lookup, is a not-owned busy (#10727 review). A held first prompt stays busy
            // for its own retry; a reply behind it is then first-prompt-pending busy, which is vouched, and rightly: that reply reached no store.
            if (store.OwnerOf(request.Id) != InputOwner.Inbox) { return new(first ? AnswerOutcome.Busy : AnswerOutcome.Unconfirmed, "inbox:not-owned"); }
            // The launch answers Started before its first prompt is appended: a reply that comes first appends that prompt first, so the keeper
            // (draining in admission order) never runs a follow-up before its instructions.
            if (!first && store.LaunchOf(request.Id) is { } launch && held.ContainsKey(launch) &&
                await DeliverHeldAsync(launch, request.Id, ct) is { Outcome: AnswerOutcome.Busy })
            { return new(AnswerOutcome.Busy, "inbox:first-prompt-pending"); }
            var replies = new InboxReplies(owner, () => store, session => { if (Leaving?.Invoke() != true) { _ = WakeAsync(session); } }, clock);
            // A launch's attachments were staged when its first prompt was held: that append names them as staged then.
            return request.Attachments is { Count: > 0 } && !first
                ? await AttachedAsync(replies, request, peer, ct) : await replies.ReplyAsync(request, peer, ct, files);
        }
        // A store closed by a sign-out racing it, a locked or unreadable file, or a read after the store took it: custody is unknown, so busy for
        // a retry under the same key (which finds the first), never vouched as nothing taken (#10727 review: a new id would duplicate it).
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"inbox: an append for {request.Id} did not complete ({e.GetType().Name})");
            return new(AnswerOutcome.Busy, AppendUnknown);
        }
    }

    ReplyResult LeavingReply(InboxStore store, string owner, ReplyRequest request, string? peer)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var key) || store.Sent(key) is null) { return new(AnswerOutcome.Busy, HandingOver); }
        // An attachment reply is matched with the files it was staged with, which a retry's staged claim holds: not looked up here.
        return (request.Attachments is { Count: > 0 } ? null : new InboxReplies(owner, () => store, _ => { }, clock).Replied(request, peer))
            ?? new(AnswerOutcome.Unconfirmed, HandingOver);
    }

    // A host-admitted turn cancel (InboxReplies.Cancel) for an inbox-owned session, under the same read-only, account and custody checks as a reply.
    public ReplyResult Cancel(string session, Guid key, string turn, Guid epoch, Origin origin)
    {
        if (readOnly() is { } off) { return new(AnswerOutcome.Refused, off); }
        if (account() is not { Length: > 0 } owner) { return new(AnswerOutcome.Busy, Unavailable); }
        try
        {
            if (inbox.OrCreate() is not { } store) { return new(AnswerOutcome.Busy, Unavailable); }
            // Copilot on #10796: a host handing over admits no new cancel; one it already took is told its outcome, as a reply is.
            if (Leaving?.Invoke() == true) { return InboxReplies.Replay(store, key, session, origin) ?? new(AnswerOutcome.Busy, HandingOver); }
            if (store.OwnerOf(session) != InputOwner.Inbox) { return new(AnswerOutcome.Busy, "inbox:not-owned"); }
            return new InboxReplies(owner, () => store, s => _ = WakeAsync(s), clock).Cancel(session, key, turn, epoch, origin);
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"inbox: a turn cancel for {session} did not complete ({e.GetType().Name})");
            return new(AnswerOutcome.Busy, Unavailable);
        }
    }

    // A retry of a turn cancel first admitted under this request key, by the same caller for the same session (TurnCancelOp): it reports that
    // first cancel's retained outcome even after its turn ended, and with no read-only gate or wake, since it admits nothing new. Null when the
    // key is not such a cancel (or its row is gone), so the caller fences a new one on the current turn; busy when the store cannot be read, as
    // no custody is known. The envelope and receipt come from one read, so a sweep between them cannot send a retry through Cancel (#8174 review).
    public ReplyResult? CancelRetry(Guid key, string session, Origin origin)
    {
        try
        {
            if (inbox.OrCreate() is not { } store) { return new(AnswerOutcome.Busy, Unavailable); }
            return InboxReplies.Replay(store, key, session, origin);
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"inbox: a turn cancel retry for {session} did not complete ({e.GetType().Name})");
            return new(AnswerOutcome.Busy, Unavailable);
        }
    }

    // A reply with attachments: its files staged and named in the append, or why not. One at a time, so a retry racing its first try never
    // claims the same attachments twice.
    async Task<ReplyResult> AttachedAsync(InboxReplies replies, ReplyRequest request, string? peer, CancellationToken ct)
    {
        if (Replies.Check(request) is { } invalid) { return new(AnswerOutcome.Refused, invalid); }
        // What InboxReplies refuses whatever the files, refused before any claim is touched.
        if (request.Clear is not null || !Guid.TryParseExact(request.Request, "D", out var key)) { return await replies.ReplyAsync(request, peer, ct); }
        if (Attachments is not { } files) { return new(AnswerOutcome.Refused, "this host does not take attachments; send the reply without them"); }
        var from = peer ?? "";
        // A signed send's file facts are part of what it is: different facts under the same ids claim afresh, so the store checks them.
        var ids = string.Join("\n", request.Attachments!.Select(a => a.Signed is { } s
            ? $"{a.Id.ToLowerInvariant()}\0{s.Size}\0{s.Sha256}\0{s.Name}" : a.Id.ToLowerInvariant()));
        await staging.WaitAsync(ct);
        try
        {
            var now = clock();
            foreach (var (old, entry) in staged.Where(x => now - x.Value.At > StagedFor).ToArray()) { Forget(files, old, entry); }
            var at = (request.Id, key);
            Claim claim;
            IReadOnlyList<InboxPromptFile> prompt;
            var pending = false;
            // Only the same words, files and device are the same reply; anything else under its key claims afresh, and the store judges it.
            if (staged.TryGetValue(at, out var earlier) && earlier.Peer == from && earlier.Ids == ids && earlier.Text == request.Text)
            {
                if (earlier.Pending is null) { return await replies.ReplyAsync(request, peer, ct, earlier.Files); }
                (claim, prompt, pending) = (earlier.Pending, earlier.Files, true);
                staged.Remove(at);
            }
            else
            {
                var (claimed, problem) = files.Claim(from, request.Attachments!);
                if (claimed is null) { return new(AnswerOutcome.Refused, problem); }
                claim = claimed;
                try { prompt = Stage(files, claim); }
                catch (Exception e)
                {
                    files.Release(claim);
                    if (e is InvalidDataException) { return new(AnswerOutcome.Refused, e.Message); }
                    if (e is not (IOException or UnauthorizedAccessException or InvalidOperationException)) { throw; }
                    log($"inbox: could not stage {claim.Count} attachment(s) for {request.Id} ({e.GetType().Name})");
                    return new(AnswerOutcome.Refused, "could not stage attachments");
                }
            }
            ReplyResult result;
            try { result = await replies.ReplyAsync(request, peer, ct, prompt); }
            catch
            {
                Remember(files, at, new(from, ids, request.Text, prompt, now, claim));
                throw;
            }
            switch (result.Outcome)
            {
                // Still unknown whether the failed append was taken: kept for the next retry, its files with it.
                case AnswerOutcome.Busy or AnswerOutcome.Refused when pending:
                    Remember(files, at, new(from, ids, request.Text, prompt, now, claim));
                    break;
                // No custody: the staged copies go and the attachments stay for another try.
                case AnswerOutcome.Busy or AnswerOutcome.Refused:
                    files.Release(claim);
                    break;
                // Taken but never to be delivered (the session ended, or the store judged it stale): the attachments stay for another reply, and
                // a retry still finds this one's outcome.
                case AnswerOutcome.Stale:
                    files.Release(claim);
                    Remember(files, at, new(from, ids, request.Text, prompt, now, null));
                    break;
                default:
                    files.Consume(claim);
                    Remember(files, at, new(from, ids, request.Text, prompt, now, null));
                    break;
            }
            return result;
        }
        finally { staging.Release(); }
    }

    // A claim's files, staged privately, as the prompt names them. Throws, leaving nothing staged, as AttachmentStore.Stage does.
    // Their paths travel in JSON, not a typed @ mention, so a spaced folder keeps its long name.
    static List<InboxPromptFile> Stage(AttachmentStore files, Claim claim) =>
        // A staged name is 32 hex digits, a dash, then the safe name the person sees.
        [.. files.Stage(claim, mentionable: false).Select(path => new InboxPromptFile(Path.GetFullPath(path), Path.GetFileName(path)[33..],
            AttachmentFiles.MimeType(path), new FileInfo(path).Length))];

    // Under `staging`. At the cap the oldest entry makes room. A pending entry another reply displaces under its key is settled: released when
    // the store took the new one (so it never had the old), else taken as sent.
    void Remember(AttachmentStore files, (string, Guid) at, Staged entry)
    {
        if (staged.GetValueOrDefault(at) is { Pending: { } displaced } && displaced != entry.Pending)
        {
            if (entry.Pending is null) { files.Release(displaced); } else { files.Consume(displaced); }
        }
        if (!staged.ContainsKey(at) && staged.Count >= MaxStaged && staged.MinBy(x => x.Value.At) is var (oldest, gone)) { Forget(files, oldest, gone); }
        staged[at] = entry;
    }

    // Under `staging`. A pending claim nobody retried is taken as sent: its staged copies stay for the keeper until the sweep.
    void Forget(AttachmentStore files, (string, Guid) at, Staged entry)
    {
        staged.Remove(at);
        if (entry.Pending is { } claim) { files.Consume(claim); }
    }

    const string AgentPeer = "agent:";

    // Before the keeper is spawned, for a non-empty prompt. A request already held keeps its first prompt. False: nothing is held for this
    // launch, and the launcher refuses it (#7803) instead of starting a session whose instructions can never arrive: no account, too many
    // held, or no room in the store for the new session's first append (#8568).
    public bool Hold(Guid launch, string prompt, string peer) => Hold(launch, prompt, peer, null, out _);

    // #8288 row 11: a launch with attachments holds them with its first prompt, claimed now from the launching device's uploads (as a typed
    // launch claims them) and staged privately, so they are the launch's from here and its append names them (InboxPrompt). Null when held;
    // else why not, nothing claimed, and the launcher refuses the launch before a keeper is started.
    public string? Hold(Guid launch, string prompt, string peer, IReadOnlyList<AttachmentRef> attachments) =>
        Hold(launch, prompt, peer, attachments, out var why) ? null : why;

    bool Hold(Guid launch, string prompt, string peer, IReadOnlyList<AttachmentRef>? attachments, out string why)
    {
        why = HeadlessLauncher.NotHeld;
        var now = clock();
        foreach (var (key, old) in held)
        {
            if (old.Committed is null && now - old.At > HeldFor && held.TryRemove(new(key, old))) { old.Files?.Store.Release(old.Files.Claim); }
        }
        if (held.ContainsKey(launch)) { return true; } // a repeat is not refused for a prompt that is held
        if (account() is not { Length: > 0 } owner) { log($"inbox: launch {launch:D}'s first prompt was not held: no account is signed in"); return false; }
        if (held.Count >= MaxHeld) { log($"inbox: launch {launch:D}'s first prompt was not held: {MaxHeld} launches are waiting for their keepers"); return false; }
        // #8568: a store with no room for a new session's first append would refuse the keeper's append for good, so the launch is refused
        // now (NotHeld) rather than answered Started. The room is checked for this prompt plus every prompt already held for the account and not
        // yet appended, and the hold is added under the same lock, so two launches cannot both be held on room for one. A store that cannot be
        // read here is left to the append, as before.
        lock (holding)
        {
            if (held.ContainsKey(launch)) { return true; }
            Attached? files = null;
            if (attachments is { Count: > 0 })
            {
                if (Attachments is not { } store) { why = "this host does not take attachments"; return false; }
                var (claim, problem) = store.Claim(peer, attachments);
                if (claim is null) { why = problem!; return false; }
                try { files = new(store, claim, attachments, Stage(store, claim)); }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    store.Release(claim);
                    log($"inbox: could not stage {claim.Count} attachment(s) for launch {launch:D} ({e.GetType().Name})");
                    why = e is InvalidDataException ? e.Message : "could not stage attachments";
                    return false;
                }
            }
            long bytes = files is null ? System.Text.Encoding.UTF8.GetByteCount(prompt) : InboxPrompt.Encode(prompt, files.Files).Length;
            var prompts = held.Values.Where(h => h.Account == owner).Select(h => h.Bytes).Append(bytes).ToArray();
            string? full = null;
            try { full = inbox.OrCreate()?.Headroom(prompts); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            if (full is not null)
            {
                if (files is not null) { files.Store.Release(files.Claim); }
                log($"inbox: launch {launch:D}'s first prompt was not held: {full}");
                why = full;
                return false;
            }
            held.TryAdd(launch, (prompt, peer, owner, now, null, bytes, files));
            return true;
        }
    }

    // #8257 review: whether a first prompt is held for the launch now, by the rule Hold prunes by (an unexpired or committed hold), so the
    // launcher knows a refused attempt took the hold itself and lets it go.
    public bool IsHeld(Guid launch) => held.TryGetValue(launch, out var first) && (first.Committed is not null || clock() - first.At <= HeldFor);

    // #8257 review: a launch refused after its prompt was held lets the hold go now, rather than counting against the account's room for
    // HeldFor, and gives its attachments' claim back (#10373 review). A hold its keeper already committed is kept: that prompt is still owed
    // to the session.
    public void Release(Guid launch)
    {
        if (held.TryGetValue(launch, out var first) && first.Committed is null && held.TryRemove(new(launch, first)))
        {
            first.Files?.Store.Release(first.Files.Claim);
        }
    }

    // After keeper.session commits the session, on each ack (a retry's too). Null when nothing is held for the launch. Busy is retried a few
    // times here, then in the background with backoff (and on the next ack or the session's next reply); any other outcome means the store
    // decided, and the prompt is let go.
    public async Task<ReplyResult?> DeliverFirstPromptAsync(Guid launch, string session, CancellationToken ct)
    {
        if (!held.TryGetValue(launch, out var first))
        {
            if (!Sent(launch)) { log($"inbox: no first prompt is held for launch {launch:D} (none was given, or the host restarted since it launched)"); }
            return null;
        }
        if (first.Committed is null) { held.TryUpdate(launch, first with { Committed = clock() }, first); }
        var result = await DeliverHeldAsync(launch, session, ct);
        for (var tries = 1; result?.Outcome == AnswerOutcome.Busy && tries < BusyTries; tries++)
        {
            await Task.Delay(BusyRetry, ct);
            result = await DeliverHeldAsync(launch, session, ct);
        }
        if (result?.Outcome == AnswerOutcome.Busy)
        {
            log($"inbox: launch {launch:D}'s first prompt is still held ({result.Reason}); retrying in the background");
            Retry(launch, session);
        }
        return result;
    }

    // Tests: the background retry of a launch's first prompt, while one runs.
    internal Task? RetryOf(Guid launch) { lock (retries) { return retries.GetValueOrDefault(launch); } }

    void Retry(Guid launch, string session)
    {
        lock (retries)
        {
            if (stopping.IsCancellationRequested || retries.ContainsKey(launch)) { return; }
            retries[launch] = RetryAsync(launch, session);
        }
    }

    async Task RetryAsync(Guid launch, string session)
    {
        await Task.Yield(); // registered before its first attempt can finish and unregister it
        try
        {
            for (var delay = RetryAfter; ; delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryAfter.Ticks)))
            {
                await Task.Delay(delay, stopping.Token);
                if (held.TryGetValue(launch, out var first) && first.Committed is { } at && clock() - at > RetryFor)
                {
                    log($"inbox: launch {launch:D}'s first prompt is still busy {RetryFor.TotalHours:0} h after its keeper started; it stays held for the session's next ack or reply");
                    return;
                }
                if (await DeliverHeldAsync(launch, session, stopping.Token) is not { Outcome: AnswerOutcome.Busy }) { return; }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"inbox: launch {launch:D}'s first-prompt retry stopped ({e.GetType().Name})"); }
        finally { lock (retries) { retries.Remove(launch); } }
    }

    // One attempt at the held prompt; null when it is no longer held (another ack or a reply delivered it).
    async Task<ReplyResult?> DeliverHeldAsync(Guid launch, string session, CancellationToken ct)
    {
        if (!held.TryGetValue(launch, out var first)) { return null; }
        // An agent's launch keeps its authenticated agent origin on the first prompt (the #7218 verdict's follow-up), as its later mail does.
        // Urgent whoever launched it: owner mail is urgent (steering contract §4b), and the keeper sweeps urgent before normal, so a normal
        // first prompt could follow a reply sent after it. No turn runs yet, so nothing is steered.
        var request = new ReplyRequest { Id = session, Request = launch.ToString("D"), Text = first.Prompt, Urgent = true, Attachments = first.Files?.Refs,
            Sender = first.Peer.StartsWith(AgentPeer, StringComparison.Ordinal) ? new DeliverySender(first.Peer[AgentPeer.Length..]) : null };
        var result = await AppendAsync(first.Account, request, first.Peer, ct, first: true, first.Files?.Files);
        if (result.Outcome == AnswerOutcome.Busy) { return result; }
        if (!held.TryRemove(new(launch, first))) { return result; }
        // Taken: the attachments are the session's now (their staged copies stay for the keeper). Not taken: they stay for another send.
        if (first.Files is { } files)
        {
            if (result.Outcome is AnswerOutcome.Refused or AnswerOutcome.Stale) { files.Store.Release(files.Claim); } else { files.Store.Consume(files.Claim); }
        }
        if (result.Outcome is AnswerOutcome.Refused or AnswerOutcome.Stale)
        { log($"inbox: launch {launch:D}'s first prompt was not taken for {session}: {result.Reason ?? result.Outcome.ToString()}"); }
        return result;
    }

    bool Sent(Guid launch)
    {
        try { return inbox.OrCreate()?.Sent(launch) is not null; }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    async Task WakeAsync(string session)
    {
        try { await wake(session, CancellationToken.None); }
        catch (Exception e) { log($"inbox: waking {session}'s keeper failed ({e.GetType().Name}); its timer drains"); }
    }

    // The host's end stops the background retries; a prompt still held is lost with the host, as before keeper.session.
    public void Dispose()
    {
        lock (retries) { stopping.Cancel(); }
    }
}
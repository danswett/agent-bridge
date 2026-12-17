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
    Func<DateTimeOffset> clock, Action<string> log)
{
    // As many held prompts as the store keeps launches (InboxStore.MaxLaunches); one never committed (a refused launch) is let go after HeldFor.
    internal const int MaxHeld = 128;
    internal static readonly TimeSpan HeldFor = TimeSpan.FromHours(1);
    internal TimeSpan BusyRetry { get; init; } = TimeSpan.FromSeconds(2);
    const int BusyTries = 3;
    const string Unavailable = "inbox:unavailable";
    readonly ConcurrentDictionary<Guid, (string Prompt, string Peer, string Account, DateTimeOffset At)> held = new();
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

    public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer, CancellationToken ct) => AppendAsync(account(), request, peer, ct, first: false);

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
            var question = CopilotAcpAdapter.FormQuestionId(request.Id, request.Question);
            var replies = new InboxReplies(owner, () => store, session => _ = WakeAsync(session), clock);
            if (replies.Answered(request, peer, question) is { } known) { return Task.FromResult(known); }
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
                : new InboxReplies(owner, () => store, _ => { }, clock).Answered(request, peer, CopilotAcpAdapter.FormQuestionId(request.Id, request.Question));
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"inbox: an answer's outcome for {request.Id} could not be read ({e.GetType().Name})");
            return null;
        }
    }

    // The envelope names the account, and the store refuses another account's (busy), so a sign-in change never moves input across accounts.
    async Task<ReplyResult> AppendAsync(string? owner, ReplyRequest request, string? peer, CancellationToken ct, bool first)
    {
        // Read-only refuses a reply as typed replies are refused; a held first prompt waits for it to lift instead.
        if (readOnly() is { } off) { return new(first ? AnswerOutcome.Busy : AnswerOutcome.Refused, off); }
        if (string.IsNullOrEmpty(owner)) { return new(AnswerOutcome.Busy, Unavailable); }
        try
        {
            if (inbox.OrCreate() is not { } store) { return new(AnswerOutcome.Busy, Unavailable); }
            if (store.OwnerOf(request.Id) != InputOwner.Inbox) { return new(AnswerOutcome.Busy, "inbox:not-owned"); }
            // The launch answers Started before its first prompt is appended: a reply that comes first appends that prompt first, so the keeper
            // (draining in admission order) never runs a follow-up before its instructions.
            if (!first && store.LaunchOf(request.Id) is { } launch && held.ContainsKey(launch) &&
                await DeliverHeldAsync(launch, request.Id, ct) is { Outcome: AnswerOutcome.Busy })
            { return new(AnswerOutcome.Busy, "inbox:first-prompt-pending"); }
            var replies = new InboxReplies(owner, () => store, session => _ = WakeAsync(session), clock);
            return request.Attachments is { Count: > 0 } && !first
                ? await AttachedAsync(replies, request, peer, ct) : await replies.ReplyAsync(request, peer, ct);
        }
        // A store closed by a sign-out racing it, a locked or unreadable file: no custody is known, so busy and retried.
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"inbox: an append for {request.Id} did not complete ({e.GetType().Name})");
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
        var ids = string.Join(",", request.Attachments!.Select(a => a.Id.ToLowerInvariant()));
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
    static List<InboxPromptFile> Stage(AttachmentStore files, Claim claim) =>
        // A staged name is 32 hex digits, a dash, then the safe name the person sees.
        [.. files.Stage(claim).Select(path => new InboxPromptFile(Path.GetFullPath(path), Path.GetFileName(path)[33..],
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

    // Before the keeper is spawned, for a non-empty prompt. A request already held keeps its first prompt.
    public void Hold(Guid launch, string prompt, string peer)
    {
        var now = clock();
        foreach (var (key, old) in held) { if (now - old.At > HeldFor) { held.TryRemove(new(key, old)); } }
        if (account() is not { Length: > 0 } owner) { log($"inbox: launch {launch:D}'s first prompt was not held: no account is signed in"); return; }
        if (held.Count >= MaxHeld) { log($"inbox: launch {launch:D}'s first prompt was not held: {MaxHeld} launches are waiting for their keepers"); return; }
        held.TryAdd(launch, (prompt, peer, owner, now));
    }

    // After keeper.session commits the session, on each ack (a retry's too). Null when nothing is held for the launch. Busy is retried, then
    // kept for the next ack or the session's next reply; any other outcome means the store decided, and the prompt is let go.
    public async Task<ReplyResult?> DeliverFirstPromptAsync(Guid launch, string session, CancellationToken ct)
    {
        if (!held.TryGetValue(launch, out var first))
        {
            if (!Sent(launch)) { log($"inbox: no first prompt is held for launch {launch:D} (none was given, or the host restarted since it launched)"); }
            return null;
        }
        var result = await DeliverHeldAsync(launch, session, ct);
        for (var tries = 1; result?.Outcome == AnswerOutcome.Busy && tries < BusyTries; tries++)
        {
            await Task.Delay(BusyRetry, ct);
            result = await DeliverHeldAsync(launch, session, ct);
        }
        if (result?.Outcome == AnswerOutcome.Busy) { log($"inbox: launch {launch:D}'s first prompt is still held ({result.Reason})"); }
        return result;
    }

    // One attempt at the held prompt; null when it is no longer held (another ack or a reply delivered it).
    async Task<ReplyResult?> DeliverHeldAsync(Guid launch, string session, CancellationToken ct)
    {
        if (!held.TryGetValue(launch, out var first)) { return null; }
        // An agent's launch keeps its authenticated agent origin on the first prompt (the #7218 verdict's follow-up), as its later mail does.
        var request = new ReplyRequest { Id = session, Request = launch.ToString("D"), Text = first.Prompt,
            Sender = first.Peer.StartsWith(AgentPeer, StringComparison.Ordinal) ? new DeliverySender(first.Peer[AgentPeer.Length..]) : null };
        var result = await AppendAsync(first.Account, request, first.Peer, ct, first: true);
        if (result.Outcome == AnswerOutcome.Busy) { return result; }
        held.TryRemove(new(launch, first));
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
}
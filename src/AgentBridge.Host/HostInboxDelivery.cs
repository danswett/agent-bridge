using System.Collections.Concurrent;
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
internal sealed class HostInboxDelivery(HostInbox inbox, Func<string?> account, Func<string?> readOnly, Func<string, CancellationToken, Task<bool>> wake,
    Func<DateTimeOffset> clock, Action<string> log) : IDisposable
{
    // As many held prompts as the store keeps launches (InboxStore.MaxLaunches); one never committed (a refused launch) is let go after HeldFor.
    // One whose keeper committed its session is kept until the store decides, retried in the background while busy for up to RetryFor.
    internal const int MaxHeld = 128;
    internal static readonly TimeSpan HeldFor = TimeSpan.FromHours(1);
    internal static readonly TimeSpan RetryFor = TimeSpan.FromHours(24);
    internal TimeSpan BusyRetry { get; init; } = TimeSpan.FromSeconds(2);
    internal TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromMinutes(1);
    const int BusyTries = 3;
    const string Unavailable = "inbox:unavailable";
    readonly ConcurrentDictionary<Guid, (string Prompt, string Peer, string Account, DateTimeOffset At, DateTimeOffset? Committed)> held = new();
    readonly Dictionary<Guid, Task> retries = [];
    readonly CancellationTokenSource stopping = new();

    public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer, CancellationToken ct) => AppendAsync(account(), request, peer, ct, first: false);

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
            return await new InboxReplies(owner, () => store, session => _ = WakeAsync(session), clock).ReplyAsync(request, peer, ct);
        }
        // A store closed by a sign-out racing it, a locked or unreadable file: no custody is known, so busy and retried.
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            log($"inbox: an append for {request.Id} did not complete ({e.GetType().Name})");
            return new(AnswerOutcome.Busy, Unavailable);
        }
    }

    // Before the keeper is spawned, for a non-empty prompt. A request already held keeps its first prompt.
    public void Hold(Guid launch, string prompt, string peer)
    {
        var now = clock();
        foreach (var (key, old) in held) { if (old.Committed is null && now - old.At > HeldFor) { held.TryRemove(new(key, old)); } }
        if (account() is not { Length: > 0 } owner) { log($"inbox: launch {launch:D}'s first prompt was not held: no account is signed in"); return; }
        if (held.Count >= MaxHeld) { log($"inbox: launch {launch:D}'s first prompt was not held: {MaxHeld} launches are waiting for their keepers"); return; }
        held.TryAdd(launch, (prompt, peer, owner, now, null));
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
        var request = new ReplyRequest { Id = session, Request = launch.ToString("D"), Text = first.Prompt };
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

    // The host's end stops the background retries; a prompt still held is lost with the host, as before keeper.session.
    public void Dispose()
    {
        lock (retries) { stopping.Cancel(); }
    }
}
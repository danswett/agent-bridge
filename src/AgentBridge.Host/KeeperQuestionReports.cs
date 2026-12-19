using AgentBridge.Inbox.Contract;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Headless ask_user Q3, the keeper's side of keeper.question: each form its runtime opens (the adapter's "question" event, with the turn it is
// bound to) is reported to the host with the keeper's runtime epoch, so a person's answer can be addressed and fenced (KeeperQuestionOp).
// Kept until the form closes or resolves, and reported again over every connection the session is named on (ReportAllAsync, run by the
// naming KeeperLink reapplies on reconnect), so a host restart forgets nothing still open. A report that fails (the connection going, a
// form opened while a reconnect was naming) is tried again while the form is open; a refusal is logged and not retried. Nothing is reported
// on close: the host keeps the entry, and an answer that comes late is settled stale by this keeper's fence, never left waiting.
// L2: a form the adapter cancelled (question-refused:<reason>) is reported once, as its reason alone, never its content: held (bounded) until
// the session is named and a report is recorded or refused, then dropped, so a reconnect never repeats it.
internal sealed class KeeperQuestionReports(Guid request, Func<string?> session, Guid epoch, Func<IClientChannel> current, Action<string> log, TimeProvider? time = null)
{
    internal TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(1);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Lock gate = new();
    readonly Dictionary<Guid, string> open = [];
    internal const int RefusedCapacity = 16;
    readonly Queue<string> refused = new();
    readonly SemaphoreSlim flushing = new(1, 1);

    public async Task RunAsync(IAsyncEnumerable<RuntimeEvent> events, CancellationToken ct)
    {
        try
        {
            await foreach (var e in events.WithCancellation(ct))
            {
                if (e is { Kind: "question", QuestionId: { } q, TurnId: { Length: > 0 } turn })
                {
                    lock (gate) { open[q] = turn; }
                    _ = ReportUntilAsync(q, turn, ct);
                }
                else if (e is { Kind: "question-closed" or "question-resolved", QuestionId: { } done }) { lock (gate) { open.Remove(done); } }
                else if (e.Kind.StartsWith(RefusedKind, StringComparison.Ordinal) && e.Kind[RefusedKind.Length..] is { Length: > 0 } reason)
                {
                    lock (gate)
                    {
                        refused.Enqueue(reason);
                        while (refused.Count > RefusedCapacity) { refused.Dequeue(); }
                    }
                    _ = RefuseUntilAsync(ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (!ct.IsCancellationRequested) { log($"keeper: question reports stopped ({e.GetType().Name})"); }
    }

    // Every form still open, over a connection the session was just named on. A connection lost here is the naming's to handle (thrown).
    public async Task ReportAllAsync(IClientChannel over, CancellationToken ct)
    {
        KeyValuePair<Guid, string>[] all;
        lock (gate) { all = [.. open]; }
        foreach (var (q, turn) in all) { await ReportAsync(over, q, turn, ct); }
        await FlushRefusedAsync(over, ct);
    }

    const string RefusedKind = "question-refused:";

    async Task RefuseUntilAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await FlushRefusedAsync(current(), ct);
                    return;
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or TimeoutException or InvalidOperationException && !ct.IsCancellationRequested)
                {
                    log($"keeper: a cancelled form could not be reported to the host yet ({e.GetType().Name}); retrying");
                    await Task.Delay(Retry, clock, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { log($"keeper: a cancelled form was not reported to the host ({e.GetType().Name})"); }
    }

    // One flush at a time, so no refusal is sent twice; each leaves the queue once the host has recorded or refused it.
    async Task FlushRefusedAsync(IClientChannel over, CancellationToken ct)
    {
        if (session() is not { Length: > 0 } named) { return; }
        await flushing.WaitAsync(ct);
        try
        {
            while (true)
            {
                string reason;
                lock (gate) { if (!refused.TryPeek(out reason!)) { return; } }
                try
                {
                    var reply = await over.CallAsync(KeeperQuestionOp.Op, new
                    {
                        request = request.ToString("D"), session = named, epoch = epoch.ToString("D"), state = KeeperQuestionOp.RefusedState, reason,
                    }, ct: ct);
                    if (KeeperCommand.Refusal(reply, "recorded") is { } no) { log($"keeper: the host refused a cancelled form's report ({no})"); }
                }
                catch (Exception no) when (no is LocalRefusedException or HostErrorException)
                { log($"keeper: the host refused a cancelled form's report ({no.GetType().Name})"); }
                lock (gate) { if (refused.TryPeek(out var head) && ReferenceEquals(head, reason)) { refused.Dequeue(); } }
            }
        }
        finally { flushing.Release(); }
    }

    async Task ReportUntilAsync(Guid question, string turn, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && Opened(question, turn))
            {
                try
                {
                    await ReportAsync(current(), question, turn, ct);
                    return;
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or TimeoutException or InvalidOperationException && !ct.IsCancellationRequested)
                {
                    log($"keeper: a form could not be reported to the host yet ({e.GetType().Name}); retrying");
                    await Task.Delay(Retry, clock, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { log($"keeper: a form was not reported to the host ({e.GetType().Name})"); }
    }

    bool Opened(Guid question, string turn) { lock (gate) { return open.TryGetValue(question, out var t) && t == turn; } }

    // Before the session is named there is no session to report it for; the naming reports it.
    async Task ReportAsync(IClientChannel over, Guid question, string turn, CancellationToken ct)
    {
        if (session() is not { Length: > 0 } named) { return; }
        try
        {
            var reply = await over.CallAsync(KeeperQuestionOp.Op, new
            {
                request = request.ToString("D"), session = named, question = question.ToString("D"), epoch = epoch.ToString("D"), turn,
            }, ct: ct);
            if (KeeperCommand.Refusal(reply, "recorded") is { } refused) { log($"keeper: the host refused a form's report ({refused})"); }
        }
        catch (Exception refused) when (refused is LocalRefusedException or HostErrorException)
        { log($"keeper: the host refused a form's report ({refused.GetType().Name})"); }
    }
}

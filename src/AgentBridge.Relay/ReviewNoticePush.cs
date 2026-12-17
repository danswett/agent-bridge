namespace AgentBridge.Relay;

// S5b (review-records.md S5, proposal A, dark): outstanding owner notices to the owner's host. A notice goes only to a connection of the
// bound device that asked for them in hello, and every push, first or replay, re-checks that the device is admitted now, publishes the
// owner session and the account is not killed; the binding's currency and expiry come from the store's fresh read. It never claims,
// arms, merges or posts. It carries the record's identity only (Engineering's S5 ruling): never its summary or model, which the owner
// reads through review-read's owner view; session routes it. Sends are best effort: an outstanding notice is pushed again on the next
// trigger until it is acknowledged.
internal sealed class ReviewNoticePush(TableReviewRecordStore store, Func<string, IEnumerable<ReviewNoticePush.Target>> hosts,
    Func<string, string, string, bool> publishes, Func<string, CancellationToken, Task<bool>> killed)
{
    // One connection of a host device: its own admission check, and its sender, which asks still() once it holds its send slot.
    internal sealed record Target(string Device, Func<CancellationToken, Task<bool>> Admitted, Func<object, Func<Task<bool>>, Task<bool>> SendIf);

    // Sent: notices handed to a connection. Unpublished: notices skipped because the owner's device did not publish its session.
    // Incomplete: the store could not answer, or a check ran out of time, so the pass proves nothing about what is left.
    internal readonly record struct Outcome(int Sent, int Unpublished, int Incomplete = 0)
    {
        public bool Done => Unpublished == 0 && Incomplete == 0;
    }

    // The most the checks may take while the connection's send slot is held: every other frame to that device waits behind them.
    internal static readonly TimeSpan CheckBudget = TimeSpan.FromSeconds(5);

    // At most one pass per account at a time: a trigger meanwhile folds into one more pass after it, so notice work stays bounded
    // however often verdicts, binds or reconnects fire. A pass covers every outstanding notice of the account.
    readonly Lock gate = new();
    readonly Dictionary<string, bool> running = new(StringComparer.Ordinal);

    public async Task TriggerAsync(string account, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (running.ContainsKey(account)) { running[account] = true; return; }
            running[account] = false;
        }
        while (true)
        {
            try { await PushAsync(account, ct: ct); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            lock (gate)
            {
                if (!running[account]) { running.Remove(account); return; }
                running[account] = false;
            }
        }
    }

    // pr: only that pull request's notices (after its verdict or bind); device: only that device's bindings (its hello). Returns pushes made.
    public async Task<Outcome> PushAsync(string account, string? device = null, (string Repository, int Pr)? pr = null, CancellationToken ct = default)
    {
        if (await store.NoticesAsync(account, device, ct) is not { } notices) { return new(0, 0, 1); }
        var (sent, unpublished, incomplete) = (0, 0, 0);
        foreach (var n in notices.Where(n => pr is not { } p || n.Record.Key.Pr == p.Pr && string.Equals(n.Record.Key.Repository, p.Repository, StringComparison.OrdinalIgnoreCase)))
        {
            if (n.Holder.Split('/', 2) is not [var owner, var session]) { continue; }
            if (!publishes(account, owner, session)) { unpublished++; continue; }
            foreach (var target in hosts(account).Where(h => h.Device == owner))
            {
                // Judged once the connection's send slot is held, moments before the write, within CheckBudget: admitted now, still publishing
                // the session, the account not killed, and the notice still outstanding to this very holder (the binding may have moved).
                async Task<bool> Still()
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(CheckBudget);
                    try
                    {
                        if (!await target.Admitted(budget.Token) || !publishes(account, owner, session) || await killed(account, budget.Token)) { return false; }
                        if (await store.NoticesAsync(account, owner, budget.Token) is not { } now) { incomplete++; return false; }
                        return now.Any(c => c.Id == n.Id && c.Holder == n.Holder);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { incomplete++; return false; }
                }
                var r = n.Record;
                try
                {
                    if (await target.SendIf(new { t = "review-notice", notice = n.Id, repository = r.Key.Repository, pr = r.Key.Pr, head = r.Key.Head, family = r.Key.Family, verdict = r.Verdict, session }, Still))
                    { sent++; }
                }
                catch (Exception e) when (e is not OutOfMemoryException) { }
            }
        }
        return new(sent, unpublished, incomplete);
    }
}

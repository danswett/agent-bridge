namespace AgentBridge.Host.Lite;

// e-s (docs/protocol/inbox-contract.md §7.2): what the target host's update-independent supervisor answered about it. Only Updating, a
// matching authenticated open update generation, changes a sender's answer; everything else keeps today's path, never fabricated updating.
public enum LiteAvailability { Unknown, Updating, Overdue, Refused }

// The sender's view of that supervisor's QueryAvailability over the existing authenticated transport: the transport proves the account
// and device, never a body. INERT: no production transport implements it yet (the supervisor process is a later f-u cut).
public interface ILiteAvailability { Task<LiteAvailabilityAnswer> QueryAsync(string account, string targetDevice, CancellationToken ct); }

// RetryAfter: how long until the open generation's deadline, as the supervisor answered it; a hint for the caller, never acceptance.
public readonly record struct LiteAvailabilityAnswer(LiteAvailability State, TimeSpan? RetryAfter = null);

internal static class LiteAvailabilityQuery
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
    // The contract's whole restart window (inbox-contract §7, InboxHost.MaxRestartWindow): past it the supervisor answers overdue.
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(120);

    // Whole seconds, rounded up and bounded by the restart window; none, zero or negative gives none.
    internal static int? Seconds(TimeSpan? retryAfter) =>
        retryAfter is { } r && r > TimeSpan.Zero ? (int)Math.Ceiling(Math.Min(r.TotalSeconds, MaxRetryAfter.TotalSeconds)) : null;

    // A missing, slow or failing responder is Unknown: it never claims updating and never delays a send beyond Limit.
    internal static async Task<LiteAvailabilityAnswer> AskAsync(ILiteAvailability? availability, string account, string device, TimeProvider time, CancellationToken ct)
    {
        if (availability is null) { return new(LiteAvailability.Unknown); }
        using var limit = new CancellationTokenSource(Limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try { return await availability.QueryAsync(account, device, linked.Token).WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(LiteAvailability.Unknown); }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { return new(LiteAvailability.Unknown); }
    }
}

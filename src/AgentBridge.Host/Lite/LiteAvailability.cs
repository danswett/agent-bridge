namespace AgentBridge.Host.Lite;

// e-s (docs/protocol/inbox-contract.md §7.2): what the target host's update-independent supervisor answered about it. Only Updating, a
// matching authenticated open update generation, changes a sender's answer; everything else keeps today's path, never fabricated updating.
public enum LiteAvailability { Unknown, Updating, Overdue, Refused }

// The sender's view of that supervisor's QueryAvailability over the existing authenticated transport: the transport proves the account
// and device, never a body. INERT: no production transport implements it yet (the supervisor process is a later f-u cut).
public interface ILiteAvailability { Task<LiteAvailability> QueryAsync(string account, string targetDevice, CancellationToken ct); }

internal static class LiteAvailabilityQuery
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    // A missing, slow or failing responder is Unknown: it never claims updating and never delays a send beyond Limit.
    internal static async Task<LiteAvailability> AskAsync(ILiteAvailability? availability, string account, string device, TimeProvider time, CancellationToken ct)
    {
        if (availability is null) { return LiteAvailability.Unknown; }
        using var limit = new CancellationTokenSource(Limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try { return await availability.QueryAsync(account, device, linked.Token).WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return LiteAvailability.Unknown; }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { return LiteAvailability.Unknown; }
    }
}

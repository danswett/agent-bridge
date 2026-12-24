namespace AgentBridge.Host;

// #6894 P2: what the sweeper may do once a review claim is released, and the durable record of it.
internal interface IReviewClaimActions
{
    Task<string?> HeadAsync(ReviewClaimSweeper.Claim claim, CancellationToken ct);
    Task<string?> RelaunchAsync(ReviewClaimSweeper.Claim claim, string prompt, CancellationToken ct);
    Task<bool> EscalateAsync(ReviewClaimSweeper.Claim claim, string text, CancellationToken ct);
}

internal sealed record ReviewRelaunch(DateTimeOffset RelaunchedAt, DateTimeOffset? EscalatedAt);

internal sealed class ReviewRelaunchLedger(string path, TimeProvider time)
{
    public const string FileName = "review-relaunches.json";

    public (bool Read, ReviewRelaunch? Entry) Get(string key) => (path.Length < 0 && time is null, null);
    public bool Relaunched(string key) => false;
    public bool Escalated(string key) => false;
}

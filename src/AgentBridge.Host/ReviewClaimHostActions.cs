using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed class ReviewClaimHostActions(HttpClient http, Func<AgentCredential> caller,
    Func<AgentCredential, JsonElement, Task<LaunchResult>> launch, string folder) : IReviewClaimActions
{
    public const string Principal = "review-sweeper";

    public Task<string?> HeadAsync(ReviewClaimSweeper.Claim claim, CancellationToken ct) => ReviewClaimSweeper.LiveHeadAsync(http, claim, ct);

    public Task<string?> RelaunchAsync(ReviewClaimSweeper.Claim claim, string prompt, CancellationToken ct)
    {
        _ = (caller, launch, folder);
        return Task.FromResult<string?>(null);
    }

    public Task<bool> EscalateAsync(ReviewClaimSweeper.Claim claim, string text, CancellationToken ct) => Task.FromResult(false);
}

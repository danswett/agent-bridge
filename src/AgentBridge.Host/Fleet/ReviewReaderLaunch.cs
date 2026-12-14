namespace AgentBridge.Host.Fleet;

// review-records.md S4b-3 (Eng ruling Dec 14, option A): how ReviewReaders starts a reader. The host's own principal, with no credential,
// through the same ungranted fleet path an agent's launch takes (AgentPipeLaunch.LaunchReviewerAsync): its admission, kill switch,
// agent launch switch, approved workspace and request store, so the idle-reviewer end covers the reader. Only ReviewReaders calls it,
// only for a family its coordinator has just claimed, and only while that coordinator still holds this host's chief seat, checked
// before the launch and again at dispatch. It starts only a reviewer, only with a review.models model, only in review.workspace, at
// most PerHour times an hour.
public sealed class ReviewReaderLaunch(Func<FleetLaunchInput, Func<string?>, Task<FleetLaunchReceipt>> launch,
    Func<Guid, DateTimeOffset, CancellationToken, Task<string?>> registered, Func<string?> chief, string workspace,
    IReadOnlyDictionary<string, string> models, TimeProvider? time = null, Action<string>? log = null)
{
    // The subject's session name. A ':' is in no agent session's id, so no agent's principal is this one.
    public const string Session = "host:review-reader";
    public const int PerHour = 16;
    // A start not yet registered is waited for this long, the window a handover is tried in.
    public static readonly TimeSpan Registration = ReviewReaders.HandoverWindow;
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Queue<DateTimeOffset> recent = new();

    public async Task<string?> LaunchAsync(ReviewReaders.Launch reader, CancellationToken ct)
    {
        string? Holds() => chief() is { } held && held == reader.Coordinator ? null : "policy";
        if (Holds() is not null || !models.TryGetValue(reader.Family, out var model) || model != reader.Model)
        { log?.Invoke($"review readers: {reader.Family} reader not started (the coordinator no longer holds the chief seat, or the model is not review.models')"); return null; }
        if (!Take()) { log?.Invoke($"review readers: {reader.Family} reader not started ({PerHour} started in the last hour)"); return null; }
        var request = Guid.NewGuid();
        var receipt = await launch(new(1, request, Guid.Empty, Name(reader), workspace, "copilot", Model: model, Prompt: reader.Prompt,
            DisplayRole: "reviewer", EndWhenIdle: true), Holds);
        if (receipt is { Registered: true, Result.Session: { } session }) { return session; }
        // Not yet registered: it may still start, so its own request record is watched for the session it registers.
        if (receipt.Result.Outcome == AgentBridge.Protocol.LaunchOutcome.Unconfirmed && receipt.Reason != "audit-unavailable")
        { return await registered(request, clock.GetUtcNow() + Registration, ct); }
        log?.Invoke($"review readers: {reader.Family} reader not started ({receipt.Reason ?? receipt.Result.Outcome.ToString()})");
        return null;
    }

    bool Take()
    {
        lock (recent)
        {
            var now = clock.GetUtcNow();
            while (recent.TryPeek(out var at) && now - at >= TimeSpan.FromHours(1)) { recent.Dequeue(); }
            if (recent.Count >= PerHour) { return false; }
            recent.Enqueue(now);
            return true;
        }
    }

    // A fleet name: 1 to 64 of A-Za-z0-9 space _.+()-, from the validated family, number and head only.
    internal static string Name(ReviewReaders.Launch reader) => $"review-{reader.Family}-{reader.Pr}-{reader.Head[..12]}";
}

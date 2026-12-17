using AgentBridge.App.Core.Feedback;

namespace AgentBridge.App.Core;

public sealed class RecoveryOffer(PreviousRun? previous, Func<FeedbackAvailability>? availability = null)
{
    PreviousRun? pending = previous is { Unclean: true } ? previous : null;

    public PreviousRun? Take(bool isForeground, bool dialogReady)
    {
        if (pending is null || !isForeground || !dialogReady
            || availability?.Invoke() is FeedbackAvailability.NoRelay or FeedbackAvailability.RelayNotAccepting) { return null; }
        var run = pending;
        pending = null;
        return run;
    }

    public void Retry(PreviousRun run)
    {
        if (run.Unclean) { pending ??= run; }
    }
}

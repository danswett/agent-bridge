using AgentBridge.App.Core.Feedback;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public sealed class RecoveryOffer(PreviousRun? previous, Func<FeedbackAvailability>? availability = null)
{
    PreviousRun? pending = previous is { Unclean: true } ? previous : null;

    public bool Pending => pending is not null;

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

    // The recovery dialog's first line: the report is being sent (or, with automatic crash reports off, waits for Send),
    // or the plain reason it was not.
    public static string Notice(bool sending, FeedbackAvailability availability, string? component = null, bool autoSend = true, bool pressed = false) =>
        (component switch
        {
            HostCrashOffer.Component => $"The {Product.Name} host stopped unexpectedly. ",
            HostCrashOffer.HookComponent => $"The {Product.Name} agent hook failed. ",
            _ => "The app did not close cleanly. ",
        }) + (sending
        ? (autoSend ? "A short report about it is being sent automatically" : pressed ? "You chose to send a short report about it" : "A short report about it is ready to send if you choose Send")
            + ": the app version, the error type and when it happened. Messages, names, paths and logs are not included."
        : "The report was not sent" + availability switch
        {
            FeedbackAvailability.NoRecipientKey => " because this version of the app can't send crash reports yet (its feedback key hasn't been issued).",
            FeedbackAvailability.UploadOff => " because feedback upload is turned off in Settings.",
            FeedbackAvailability.Available => "; the reason is shown below.",
            _ => " because the feedback service can't be reached right now.",
        });
}

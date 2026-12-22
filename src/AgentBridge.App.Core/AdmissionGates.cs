using AgentBridge.Host.Core.Updates;

namespace AgentBridge.App.Core;

// U5 of #6367 (no-restart-update-architecture.md section 5 step 1, "Gates"): what an update's admission checks besides the
// durable records. The halt policy (halt-policy-without-github-api.md) gates admission, never staging: a release a verified
// policy halts is refused, even when that policy is no longer fresh; without a fresh verified policy nothing is admitted,
// as an unasked install holds (AutoUpdater.PolicyHold). A person's confirmed exception for one machine is a later slice.
public static class AdmissionGates
{
    // Two failed activations of one release durably block further activation of it (section 5 step 7, U5): never
    // last-healthy recovery, which is no activation. A journal whose history was lost counts as one failure for every
    // release, so one more failure locks a release out rather than forgetting, without holding every update for good. A
    // journal that is there but cannot be read yet may record two failures, so it refuses until it can be read.
    public static string? Lockout(string root, string release)
    {
        try
        {
            var (failed, lost) = ObserverRecovery.FailuresOf(root, release);
            return failed + (lost ? 1 : 0) >= 2 ? "release-failed-twice" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "failure-journal-unreadable"; }
    }

    // The trigger's eligibility: an explicit trigger is never held by the install window or the person's hold (as the app
    // never holds a press); one the window started is admitted only while that window is open and nothing is held, so a
    // window that closed or a hold set while it waited refuses it. Settings that cannot be read, or an unknown trigger,
    // refuse it too; absent settings are the defaults (any time, not held). The time is taken once they are read, so a read
    // that outlasts the window's end refuses.
    public static string? Window(string trigger, string settingsFile, TimeProvider time)
    {
        if (trigger == UpdateRequest.Explicit) { return null; }
        if (trigger != UpdateRequest.Window) { return "trigger-unknown"; }
        if (AppPreferences.TryLoad(settingsFile) is not { } prefs) { return "settings-unreadable"; }
        var window = InstallWindow.Of(prefs);
        return window.Held ? "updates-held" : window.IsOpen(time.GetUtcNow()) ? null : "outside-install-window";
    }

    public static string? Halt(HaltPolicySnapshot policy, string release) =>
        policy.Policy?.Halted.Contains(release, StringComparer.Ordinal) == true ? "release-halted"
        : policy is not { Fresh: true, Policy: not null } ? "halt-policy-unavailable"
        : null;
}

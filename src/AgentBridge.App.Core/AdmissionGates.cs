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
    // release, so one more failure locks a release out rather than forgetting, without holding every update for good.
    public static string? Lockout(string root, string release)
    {
        var (failed, lost) = ObserverRecovery.FailuresOf(root, release);
        return failed + (lost ? 1 : 0) >= 2 ? "release-failed-twice" : null;
    }

    // U8b of #6640 (no-restart-update-architecture.md section 4): a host switch is held while an app it no longer serves
    // runs, or is the last-healthy app a launch would pin to while the switch's health is pending: the slot's floor
    // (SlotFloor) against each live app lease and the pointer's current release (legacy current without a pointer). A
    // release that is not 0.1.N is never taken for new enough; a floor, lease or pointer that cannot be read holds too.
    public static string? AppsServed(string root, SlotPreparation.Prepared next, Func<int, long, bool> running)
    {
        string? floor;
        try { floor = SlotFloor.Of(root, next.RelativePath); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { return "slot-manifest-unreadable"; }
        if (!AgentBridge.Protocol.ReleaseVersions.TryRun(floor, out var oldest) || oldest == 0) { return null; }
        string? healthy;
        try { healthy = new SlotPointer(root).CurrentRelease() ?? LegacyRelease(root); }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { return "pointer-unreadable"; }
        IReadOnlyList<string> live;
        try { live = AppLease.LiveVersions(root, running); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { return "app-lease-unreadable"; }
        foreach (var app in healthy is null ? live : live.Prepend(healthy))
        {
            var release = AgentBridge.Local.UpdateVersions.Identity(app) ?? app;
            if (!AgentBridge.Protocol.ReleaseVersions.TryRun(release, out var run) || run < oldest) { return $"app-older-than-slot: {release} < {floor}"; }
        }
        return null;
    }

    static string? LegacyRelease(string root)
    {
        var exe = Path.Combine(Path.GetFullPath(root), "current", "AgentBridge.exe");
        SlotPointer.NoLinks(exe);
        if (!File.Exists(exe)) { return null; }
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
        return info.ProductVersion ?? info.FileVersion ?? "unknown";
    }

    // The trigger's eligibility: an explicit trigger is never held by the install window or the person's hold (as the app
    // never holds a press); one the window started is admitted only while that window is open and nothing is held, so a
    // window that closed or a hold set while it waited refuses it. Settings that cannot be read, or an unknown trigger,
    // refuse it too; absent settings are the defaults (any time, not held).
    public static string? Window(string trigger, string settingsFile, DateTimeOffset at)
    {
        if (trigger == UpdateRequest.Explicit) { return null; }
        if (trigger != UpdateRequest.Window) { return "trigger-unknown"; }
        if (AppPreferences.TryLoad(settingsFile) is not { } prefs) { return "settings-unreadable"; }
        var window = InstallWindow.Of(prefs);
        return window.Held ? "updates-held" : window.IsOpen(at) ? null : "outside-install-window";
    }

    public static string? Halt(HaltPolicySnapshot policy, string release) =>
        policy.Policy?.Halted.Contains(release, StringComparer.Ordinal) == true ? "release-halted"
        : policy is not { Fresh: true, Policy: not null } ? "halt-policy-unavailable"
        : null;
}

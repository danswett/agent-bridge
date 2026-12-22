using System.Text.Json;
using AgentBridge.Host.Core.Updates;

namespace AgentBridge.Host;

// U7d of #6367 (no-restart-update-architecture.md, U7): with the app closed, the host installs an update by itself, as the
// app's AutoUpdater does when When an update is ready is Install between turns. Only then: "Download updates
// automatically" on and Install between turns for this profile (the app's own settings; unset is Install between turns
// since the owner's Dec 14 ruling, so only a person's explicit Restart to update keeps it from installing), and no app running for this profile (while one runs its AutoUpdater does this). Nothing
// waits on sessions or questions: the switch re-attaches them (epic #6362). It checks, downloads, renews the verified halt
// policy (admission reads only the shared cached one, which goes stale after six hours), and asks the installation's root
// launcher for the host-only switch with --trigger window, so admission holds it outside the install window or under the
// person's hold, and refuses a halted or locked-out release. It never installs in place:
// with slot activation off, or no root launcher, nothing is installed. Outside the install window or under the hold the
// launcher stages nothing and says not now: no failure, so the next look tries again. A refused switch is tried again after
// InstallAgainAfter, doubling to AtMost.
sealed class HeadlessInstall(Func<CancellationToken, Task<UpdateRelease?>> check, Func<UpdateRelease, CancellationToken, Task> download,
    Func<UpdateRelease, Task<string?>> switchTo, Func<CancellationToken, Task<HaltPolicySnapshot>> renewHalt, Func<string?> notNow, Action<string> log,
    TimeProvider? time = null)
{
    public static readonly TimeSpan FirstAfter = TimeSpan.FromMinutes(2), CheckEvery = TimeSpan.FromMinutes(30),
        InstallAgainAfter = TimeSpan.FromHours(1), AtMost = TimeSpan.FromHours(8);

    readonly TimeProvider time = time ?? TimeProvider.System;
    int failures;
    DateTimeOffset retryAt = DateTimeOffset.MinValue;
    string? said;

    // One look: "published" once the switch moved the pointer (the update observer restarts this host), otherwise why
    // nothing was installed. A reason is logged when it changes.
    public async Task<string> LookAsync(CancellationToken ct)
    {
        if (notNow() is { } why) { return Say(why); }
        if (time.GetUtcNow() < retryAt) { return Say("backing-off"); }
        if (await check(ct) is not { } release) { return Say("current"); }
        await download(release, ct);
        // The download may have taken minutes: the person or the app may have arrived meanwhile. An app that
        // starts after this look finds the switch under way: admission takes one transaction at a time and a pending one
        // refuses another commit or stage, and nothing here installs in place.
        // Renewed now, as the app's unasked install does. Admission takes a verified policy while it is fresh (six hours
        // from its last verification), so a renewal that failed with one still fresh goes on, exactly as admission would.
        HaltPolicySnapshot policy;
        try { policy = await renewHalt(ct); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        { return Say($"halt-policy-unavailable: {e.GetType().Name}"); }
        if (policy is not { Fresh: true, Policy: { } verified }) { return Say("halt-policy-unavailable"); }
        if (verified.Halted.Contains(release.Version, StringComparer.Ordinal)) { return Say("release-halted"); }
        // Last, after the download and the renewal, which may each have taken a while: the person or the app may have
        // arrived meanwhile.
        if (notNow() is { } late) { return Say(late); }
        string? unpublished;
        try { unpublished = await switchTo(release); }
        catch (InvalidOperationException e)
        {
            failures++;
            var wait = TimeSpan.FromTicks(Math.Min(AtMost.Ticks, InstallAgainAfter.Ticks << Math.Min(failures - 1, 16)));
            retryAt = time.GetUtcNow() + wait;
            return Say($"switch-refused: {e.Message}");
        }
        // No root launcher, activation off, or not now (the window closed or held): no failure, so no backoff.
        if (unpublished is not null) { return Say(unpublished); }
        failures = 0;
        log($"update: {release.Version} installed by the host through the host-only switch, with the app closed");
        return said = "published";
    }

    string Say(string why)
    {
        if (why != said) { log($"update: nothing installed unasked: {why}"); }
        return said = why;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(FirstAfter, time, ct);
            while (true)
            {
                try { await LookAsync(ct); }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                { Say($"look-failed: {e.GetType().Name}: {e.Message}"); }
                await Task.Delay(CheckEvery, time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    // The app's settings for this profile, as it reads them (web defaults: any case): null when an unasked install is
    // chosen ("Download updates automatically" on and When an update is ready Install between turns, each the default);
    // otherwise why not. Only an explicit Restart to update, or a value the app reads as it (an unknown one), refuses.
    // Settings that cannot be read choose nothing.
    public static string? Chosen(string settingsFile)
    {
        try
        {
            if (!File.Exists(settingsFile)) { return null; }
            using var doc = JsonDocument.Parse(File.ReadAllText(settingsFile));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { return "settings-unreadable"; }
            bool auto = true, between = true;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(p.Name, "autoUpdate", StringComparison.OrdinalIgnoreCase)) { auto = p.Value.ValueKind != JsonValueKind.False; }
                if (string.Equals(p.Name, "whenUpdateReady", StringComparison.OrdinalIgnoreCase))
                {
                    // As the app's TolerantEnumConverterFactory reads it: the exact name, or unset; any other value (another
                    // case, a number) is unknown, which the app reads as Restart to update.
                    between = p.Value.ValueKind == JsonValueKind.Null
                        || p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == "installBetweenTurns";
                }
            }
            return !auto ? "download-off" : between ? null : "restart-to-update";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return "settings-unreadable"; }
    }

    // Whether this profile's app runs: each running app holds its run marker's lock (RunMarker, UserLock: no sharing, gone
    // with the process). A lock that cannot be opened for any other reason counts as running: not knowing is no permission.
    public static bool AppRuns(string runsFolder)
    {
        try
        {
            if (!Directory.Exists(runsFolder)) { return false; }
            foreach (var path in Directory.EnumerateFiles(runsFolder, "run-marker.*.json.lock"))
            {
                try { using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
                catch (FileNotFoundException) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
}

using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// What restarting to update would interrupt on this machine (#516): Restart to update says so
// first, and goes ahead only once the person has read it. Restarting stops the host for a moment;
// the agents' consoles keep running, but a question or approval the host was carrying for them
// may then have to be answered at the machine (host-hooks.md, "Approvals across an outage").
public static class RestartWarning
{
    // Null when nothing here is waiting on the person, or the host is not running (it carries
    // nothing then, and the new version starts it). A host still running but not connected now
    // (reconnecting after its pipe dropped, or refusing this app) may be carrying questions the
    // app can't see: not knowing is said, as for a list still being read.
    public static string? For(HostConnection host)
    {
        if (host.State == LinkState.NotRunning) { return null; }
        if (host.State != LinkState.Connected)
        {
            return "This machine's bridge isn't connected right now, so whether a session is waiting on you can't be told. "
                + "Restarting stops the host for a moment, and a question or approval waiting may then have to be answered at the machine.";
        }
        // A list still being read may be missing the busy session (as AutoUpdater.Idle): not
        // knowing is said, not taken for nothing waiting.
        if (!host.Sessions.Complete || host.Sessions.Unsure)
        {
            return "This machine's sessions are still being read, so whether one is waiting on you can't be told yet. "
                + "Restarting stops the host for a moment, and a question or approval waiting may then have to be answered at the machine.";
        }
        return For(host.Sessions.All);
    }

    public static string? For(IEnumerable<Session> sessions)
    {
        var all = sessions.ToList();
        var asking = all.Count(s => s.Question is not null || s.Status == SessionStatus.Waiting);
        var working = all.Count(s => s.Question is null && s.Status == SessionStatus.Working);
        if (asking == 0 && working == 0) { return null; }
        var parts = new List<string>();
        if (asking > 0) { parts.Add($"{Count(asking)} {(asking == 1 ? "is" : "are")} waiting on you"); }
        if (working > 0) { parts.Add($"{(asking > 0 ? working.ToString(System.Globalization.CultureInfo.InvariantCulture) : Count(working))} {(working == 1 ? "has" : "have")} a turn running"); }
        return $"{string.Join(", and ", parts)}. Restarting stops this machine's bridge for a moment: the agents keep running, "
            + "but a question or approval waiting may then have to be answered at the machine.";
    }

    static string Count(int n) => n == 1 ? "1 session here" : $"{n} sessions here";
}

// The app and the host on different releases (#2869 G2, #2833), said in the update banner and nothing
// more: the owner chose "banner only", so this shows the skew and never repairs it (the one thing done
// unasked is AutoUpdater's restart of the host onto files already installed, once quiet, #2869), and the
// person's own press is the other action: Restart to update, which a release that is ready already has
// (or Settings' host Restart) (the Ready words
// take the banner then). This is the other case: no release downloaded to install, so no button, only
// what differs and where the next step is. VersionSkewHeal decides what is skew; a version that is not
// known, or cannot be ordered, is not.
public static class SkewNote
{
    public static string? For(string? app, string? host)
    {
        var decision = VersionSkewHeal.Decide(app, host, verifiedCached: null, failures: 0, lastAttempt: null, now: DateTimeOffset.UtcNow);
        if (decision.Kind != SkewHealKind.Hold || decision.Reason != "no-verified-package") { return null; }
        // Decide has read both as releases, so these parse.
        var a = UpdateVersions.Identity(app)!;
        var h = UpdateVersions.Identity(host)!;
        ReleaseVersions.TryRun(a, out var appRun);
        ReleaseVersions.TryRun(h, out var hostRun);
        var same = $"The bridge host is on version {h} and this app on {a}.";
        return hostRun < appRun
            ? $"{same} Restart the host in Settings to bring it to {a}."
            : $"{same} Check for updates in Settings to bring the app to {h}.";
    }
}

// This machine's update once it is downloaded (#516): the app's banner, over every page, with
// Restart to update. It stays while the release waits, and nothing restarts until they press
// it. It is the only signal: no toast says an update is ready, as one can wait (Creative, #719).
public sealed class AppUpdateViewModel : Observable
{
    readonly Func<string?> ready;
    readonly Func<Func<string, Task<bool>>?, Task<string?>> restart;
    readonly Func<string?> updating;
    readonly Func<(string? App, string? Host)> versions;
    readonly Action<string>? refused;
    readonly Func<bool> waiting;
    readonly Action? cancel;
    readonly Func<bool> older;
    readonly Func<UpdateTurnWait?> turnWait;
    readonly Func<Task<string?>>? rebootstrap;
    string? problem;
    bool restarting;

    // None: the demo and a copy the updater cannot update.
    public AppUpdateViewModel() : this(() => null, _ => Task.FromResult<string?>(AutoUpdater.NotInstalled)) { }

    // restart(confirm): AutoUpdater.RestartToUpdateAsync, which asks confirm(warning) itself, last,
    // when a session here is busy. updating: the release the Updating screen names (AutoUpdater
    // .Updating), while there is one.
    // versions: the app's release and its host's (AutoUpdater.Versions), for the skew note, which only
    // shows while no release is ready. older and rebootstrap (#7990): whether this installation's startup files predate the
    // current updater (SlotMigration.Older), and the press that updates them (SlotMigration.Rebootstrap), null once done.
    public AppUpdateViewModel(Func<string?> ready, Func<Func<string, Task<bool>>?, Task<string?>> restart, Func<string?>? updating = null,
        Func<(string? App, string? Host)>? versions = null, Action<string>? refused = null, Func<bool>? waiting = null, Action? cancel = null,
        Func<bool>? older = null, Func<Task<string?>>? rebootstrap = null, Func<UpdateTurnWait?>? turnWait = null)
    {
        this.older = older ?? (() => false);
        this.turnWait = turnWait ?? (() => null);
        this.rebootstrap = rebootstrap;
        this.ready = ready;
        this.restart = restart;
        this.updating = updating ?? (() => null);
        this.versions = versions ?? (() => (null, null));
        this.refused = refused;
        this.waiting = waiting ?? (() => false);
        this.cancel = cancel;
    }

    public static AppUpdateViewModel For(AutoUpdater auto, Func<bool>? older = null, Func<Task<string?>>? rebootstrap = null) =>
        new(() => auto.Ready, auto.RestartToUpdateAsync, () => auto.Updating, () => auto.Versions, auto.LogManualRefusal, () => auto.WaitingForDelivery, auto.CancelDeliveryWait,
            older, rebootstrap, () => auto.TurnWait);

    // The Updating screen (#1167): the window's content while the release is handed to Velopack,
    // only where the window was open when the install began. Its words are the screen's whole say:
    // no buttons, nothing to do but wait.
    public string? UpdatingTo => updating();
    public bool IsUpdating => UpdatingTo is not null;
    public string UpdatingTitle => UpdatingTo is { } v ? $"Updating to version {v}" : "";
    public string UpdatingBody => turnWait() is { } w
        ? $"Waiting up to {w.Until.ToLocalTime():t} for {(w.Busy == 1 ? "1 session" : $"{w.Busy} sessions")} to finish a turn. {Restarts}"
        : Restarts;
    static readonly string Restarts = $"{Product.Name} closes for a moment and opens again by itself. Your agents keep running.";
    // #10469: what a screen reader hears of the line as turns finish (ReceiptMarkView.Announcement), only while the screen is up. With
    // no wait the line is the screen's opening words, read with the heading as it takes focus, so they are not said again; unless a
    // wait stood under this screen and cleared (#10575 Q35): then its line is said, raising LiveRegionChanged, never left silent.
    public string UpdatingAnnouncement
    {
        get
        {
            var waiting = IsUpdating && turnWait() is not null;
            waited = IsUpdating && (waited || waiting);
            return waited ? UpdatingBody : "";
        }
    }
    bool waited;

    // The new version's first start, where the window was open for the update (#1167): a success
    // bar the person can close, with What's new.
    public string? UpdatedTo { get; private set; }
    public bool HasUpdated => UpdatedTo is not null;
    public string UpdatedMessage => UpdatedTo is { } v ? $"Updated to version {v}." : "";
    public Uri? ReleaseNotes => UpdatedTo is { } v ? ReleaseNotesFor(v) : null;
    public static Uri ReleaseNotesFor(string version) => new($"{AgentBridge.Host.Core.Updates.ReleaseDiscovery.Repository}/releases/tag/v{Uri.EscapeDataString(version)}");

    // What the first start after an update came to (AutoUpdater.Announce): Updated, or, still on the
    // old version, why it couldn't install, as the bar's failed state with Try again while the
    // release is still ready (#1167).
    public void Show(UpdateAnnouncement what)
    {
        if (what.Took) { UpdatedTo = what.Now; }
        else { couldNot = what.Message; couldNotWith = what.Attempted; }
        Notify();
    }

    public void CloseUpdated()
    {
        if (UpdatedTo is null) { return; }
        UpdatedTo = null;
        RaiseAll();
    }

    string? couldNot;
    string? couldNotWith;

    public string? Version => ready();
    // Said only when nothing else is: one banner at a time, a ready release's first (its press is the same).
    string? Skew => Version is null ? SkewNote.For(versions().App, versions().Host) : null;
    // #7990: startup files older than the updater come first whenever they are, over a ready release and an update that
    // did not install: a re-bootstrap that was interrupted keeps every update refusing until it is pressed again, so
    // nothing may hide it. Its button is Update startup files, never Restart to update; a ready release's comes after.
    public bool OffersRebootstrap => rebootstrap is not null && !waiting() && (rebootstrapping || !restarting) && older();
    string? bootstrapProblem;
    bool rebootstrapping;
    public bool Shown => restarting || Version is not null || problem is not null || couldNot is not null || OffersRebootstrap || Skew is not null;
    public bool CanRestart => waiting() || (!restarting && (Version is not null || OffersRebootstrap));
    // The button stays while a restart is being checked, so it keeps keyboard focus, and the
    // confirmation dialog has it to return to (ui.md §9.1 A4); RestartAsync ignores a second press.
    public bool Offered => restarting || Version is not null || OffersRebootstrap;
    public string Message => waiting() ? "Waiting for delivery to finish before retrying the update. You can cancel this restart."
        : restarting ? (rebootstrapping ? "Updating startup files\u2026" : "Restarting to update\u2026")
        : OffersRebootstrap ? (bootstrapProblem is { } b ? $"The startup files weren't updated because {b}" : OlderBootstrap)
            + (Version is { } after ? $" Version {after} installs once they are." : "")
        : problem is { } p ? DidNotInstall(p, Version is not null)
        : couldNot is { } c ? c
        : Version is { } v ? Ready(v)
        : Skew ?? "";
    public const string OlderBootstrap = "This installation's startup files predate the current updater. Update startup files to bring them up to date; your profile and sessions stay as they are.";
    // The bar's state, for its severity and its button (Creative on #719, 6675195544): a failed
    // install is a warning, and its button is Try again; while restarting, the button shows its
    // progress ring and says so to a screen reader, ignores presses, and keeps focus.
    public bool Restarting => restarting;
    public bool Failed => !restarting && (OffersRebootstrap ? bootstrapProblem is not null : problem is not null || couldNot is not null);
    public string ActionLabel => waiting() ? "Cancel restart" : Failed && (Version is not null || OffersRebootstrap) ? "Try again"
        : OffersRebootstrap ? "Update startup files" : "Restart to update";
    public string ActionStatus => waiting() ? "Waiting for delivery" : rebootstrapping ? "Updating startup files\u2026" : restarting ? "Restarting\u2026" : "";

    // The bar's words, and Settings' (ui.md §8: what it is and the next step, nothing to explain).
    public static string Ready(string version) => $"Version {version} is ready. Restart to update.";

    // Keep the summary, but show the exact refusal too (#2869): a generic error alone left a
    // person's press impossible to diagnose. This is the machine's authenticated update UI.
    // What a check that passed over a newer pre-release says in place of "Up to date" (#8409).
    public static string SkippedLine(string? current, string skipped) =>
        $"Running {current}; {skipped} is a pre-release, which this machine does not take while Include pre-releases is off.";

    public static string DidNotInstall(string why, bool again)
    {
        var reason = Reason(why);
        var said = $"The update didn't install because {reason}{(again ? "" : $"; {Product.Name} offers it again once it is downloaded")}."
            + (Details(why, reason) is { } more ? $" Details: {more}" : "");
        // Another process in the package stops only the legacy install, which replaces current; a slot install does not.
        return why.Contains(InPackage, StringComparison.Ordinal) ? $"{said.TrimEnd('.')}. {SlotInstallsHint}" : said;
    }

    // What the summary hasn't said: nothing if it quotes the whole refusal, else the lines after the first it quotes (Reason's fallback).
    static string? Details(string why, string reason)
    {
        if (reason == why || reason.Contains(why, StringComparison.Ordinal)) { return null; }
        var first = why.Split('\n')[0].Trim().TrimEnd('.');
        if (first.Length == 0 || !reason.Contains(first, StringComparison.Ordinal)) { return why; }
        var rest = why.IndexOf('\n') is var n and >= 0 ? why[(n + 1)..].Trim() : "";
        return rest.Length == 0 ? null : rest;
    }

    const string InPackage = "runs from this installation";
    public const string SlotInstallsHint = "Turn on Install updates beside running sessions in Settings to update without stopping it.";

    // What kind of reason the updater gave, as the person is told it.
    public static string Reason(string why) => why switch
    {
        _ when PackageProcesses.RefusalDetail(why) is { } detail => detail,
        _ when why.Contains("runs from this installation", StringComparison.Ordinal) || why.Contains("runs and cannot be looked at", StringComparison.Ordinal)
            => "another bridge profile is running from this installation",
        _ when why.Contains("already being installed", StringComparison.Ordinal) => "another update is already being installed",
        _ when why.StartsWith("the update downloaded changed", StringComparison.Ordinal) || why.StartsWith("the update downloaded has changed", StringComparison.Ordinal)
            || why.Contains("is no longer the update downloaded", StringComparison.Ordinal)
            => "a newer update was downloaded meanwhile",
        _ when why == AutoUpdater.NotInstalled => "this copy of the app wasn't installed by its updater",
        _ when why.StartsWith("no update has been downloaded", StringComparison.Ordinal) || why.StartsWith("no downloaded update", StringComparison.Ordinal)
            => "nothing has been downloaded yet",
        _ when why.StartsWith("the host's status could not be read", StringComparison.Ordinal) => "the host didn't answer",
        _ when why.Contains(InstallationFiles.TimedOut, StringComparison.Ordinal) => InstallationFiles.TimedOut,
        // Before Unknown: a confirmed holder can be named beside "could not be checked for 1 other".
        _ when why.Contains(UpdateBlockedException.Prefix, StringComparison.Ordinal) => "another program is holding a file in the installation",
        _ when why.Contains(InstallationFiles.Unknown, StringComparison.Ordinal) => "Windows file holders could not be checked; no file holder was confirmed",
        _ when why.StartsWith("installing ", StringComparison.Ordinal) && why.Contains(" failed: ", StringComparison.Ordinal) => "the installer reported an error",
        // #8408: a reason no rule knows is quoted, as every device words it, never "an unexpected error".
        _ => UpdateStatus.Reason(why),
    };

    // The bar's words changed (ready, restarting, failed): MainWindow raises the bar's polite live
    // region's LiveRegionChanged, once per change (ui.md §9.1 A6).
    public event Action? Announced;
    string said = "";

    void Notify()
    {
        RaiseAll();
        if (Message is var now && now != said)
        {
            said = now;
            if (now.Length > 0) { Announced?.Invoke(); }
        }
    }

    // confirm(warning): the dialog that says what a restart would interrupt; true to go ahead.
    // The one restart, whichever control started it: the banner's, or Settings' (SettingsViewModel
    // .ShareRestart), so both show its progress and how it ended (Engineering's second-family
    // review of #719, 6676638175; Creative, 6676653935). Null once handed to Velopack;
    // AutoUpdater.NotNow if the person chose not to; otherwise why it did not install.
    public async Task<string?> RestartAsync(Func<string, Task<bool>>? confirm)
    {
        // Not CanRestart: a release Settings downloaded itself is not the banner's until the updater
        // takes it (RestartToUpdateAsync adopts it), so Settings' press must reach the updater even
        // with no version here; the banner's button shows only with one (Engineering's
        // Claude-family review of #719, 6677216492).
        if (restarting)
        {
            if (waiting()) { cancel?.Invoke(); return AutoUpdater.NotNow; }
            const string busy = "an update is already being installed";
            refused?.Invoke(busy);
            return busy;
        }
        restarting = true;
        problem = null;
        couldNot = null;
        Notify();
        string? why = null;
        try
        {
            // The banner says it is restarting only once the person has said to.
            why = await restart(confirm is null ? null : async warning =>
            {
                restarting = false;
                Notify();
                var go = await confirm(warning);
                restarting = go;
                Notify();
                return go;
            });
            problem = why == AutoUpdater.NotNow ? null : why;
            return why;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { problem = e.Message; return e.Message; }
        finally
        {
            restarting = false;
            // What was ready once it failed: the problem is said until another release is ready,
            // or the next press.
            problemWith = Version;
            Notify();
        }
    }

    // #7990: the banner's Update startup files. Null once they are; otherwise why not, said in the bar until the next press.
    public async Task<string?> RebootstrapAsync()
    {
        if (restarting || !OffersRebootstrap) { return null; }
        restarting = rebootstrapping = true;
        bootstrapProblem = null;
        Notify();
        try { return bootstrapProblem = await rebootstrap!(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return bootstrapProblem = e.Message; }
        finally
        {
            restarting = rebootstrapping = false;
            Notify();
        }
    }

    // The updater changed: a release downloaded, replaced or gone. A release ready now that was not
    // when the restart failed makes that failure old news, so it no longer stands in for the offer.
    public void Changed()
    {
        if (problem is not null && Version is { } now && now != problemWith) { problem = null; }
        // A newer release ready than the one that couldn't install: its offer says what to do now.
        if (couldNot is not null && Version is { } next && couldNotWith is not null && next != couldNotWith) { couldNot = null; }
        Notify();
    }
    string? problemWith;
}
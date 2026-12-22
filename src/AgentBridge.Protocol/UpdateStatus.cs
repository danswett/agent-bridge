using System.Globalization;

namespace AgentBridge.Protocol;

// #8408: what a machine's updater is doing, as one sentence, the same in the app, on the phone, in
// the fleet list and in the log. It always says which release is running and, when a switch could
// not happen, the thing that stopped it and what happens next.
// An unknown kind reads as Current: its text is still shown as it is; only its emphasis is lost.
[UnknownAs(Current)]
public enum UpdateStatusKind { Current, Downloading, Preparing, Ready, Updated, CouldNotSwitch }

public sealed record UpdateStatusLine(UpdateStatusKind Kind, string Text);

public static class UpdateStatus
{
    // null for a copy no updater can update: there is no running release to name.
    public static UpdateStatusLine? From(UpdateState s, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (s.Current is not { } running) { return null; }
        var next = s.Available ?? "the update";
        var still = $" Still on {running}.";
        // A phase never hides a failed or refused switch (Copilot on #8730); only a later press, another Request (a
        // Restart to update carries its own until it ends), is newer than it. An automatic retry has no Request, so the failure, which says it tries again, stays shown.
        var failed = s.Last is { Outcome: UpdateOutcome.Failed or UpdateOutcome.Refused } f && !(s.Request is { } r && r != f.Request);
        if (!failed && s.Phase == UpdatePhase.Downloading)
        {
            return new(UpdateStatusKind.Downloading, $"Downloading {next}{(s.Progress is { } p ? $" ({p}%)" : "")}.{still}");
        }
        if (!failed && s.Phase == UpdatePhase.Installing) { return new(UpdateStatusKind.Preparing, $"Preparing {next}.{still}"); }
        // A departure past its return time, or one a later result answered, is over: it never masks that result.
        if (s.Leaving is { } l && l.To != running && l.BackBy > now && (s.Last is null || s.Last.At < l.At))
        {
            return new(UpdateStatusKind.Ready, $"Ready: switching to {l.To} now.{still}");
        }
        if (!failed && s.Phase == UpdatePhase.Waiting)
        {
            var when = s.UpdateNowAt is { } at ? $"at {Clock(at, zone)}" : $"once {s.Waiting?.TrimEnd('.') ?? "the machine is quiet"}";
            return new(UpdateStatusKind.Ready, $"Ready: switching to {next} {when}.{still}");
        }
        if (failed && s.Last is { Outcome: UpdateOutcome.Failed or UpdateOutcome.Refused } last)
        {
            var then = s.UpdateNowAt is { } retry ? $"Try again after {Clock(retry, zone)}."
                : s.Automatic ? "It tries again at the next update check." : "Update again to retry.";
            // The host's version-skew verdict: app and host disagree, so neither release is named as "still on".
            if (last.Code == "version-skew")
            {
                return new(UpdateStatusKind.CouldNotSwitch, $"The update has not finished: {Reason(last.Reason)}. {then}");
            }
            // The switch took but the host then failed (AutoUpdater.WatchHostAsync): the installed release is named
            // with the host's own reason, which is not the updater's.
            if (last.Step == "host-start")
            {
                var why = string.IsNullOrWhiteSpace(last.Reason) ? Reason(null) : last.Reason.TrimEnd('.');
                return new(UpdateStatusKind.CouldNotSwitch, $"Switched to {last.To ?? running}, but the host failed after the update: {why}. {then}");
            }
            // A newer release found since never hides the failure: the switch that failed is still named.
            if (last.To is { } to && to != running)
            {
                return new(UpdateStatusKind.CouldNotSwitch, $"Could not switch to {to}: {Reason(last.Reason)}. Still on {running}, which works. {then}");
            }
            // An install that did not take records the release still running as its To (AutoUpdater.Announce):
            // the attempted release is unknown here, so it is not guessed.
            if (last.To is null || last.To == running)
            {
                return new(UpdateStatusKind.CouldNotSwitch, $"The update could not switch: {Reason(last.Reason)}. Still on {running}, which works. {then}");
            }
        }
        // A finished update is history once a newer release is found (Copilot on #8730): Available/Downloaded below win.
        if ((s.Available is null || s.Available == running)
            && (s.Back is { } back && back.To == running || s.Last is { Outcome: UpdateOutcome.Updated } u && u.To == running))
        {
            var away = s is { Back: { } b, Leaving: { } left } && left.To == b.To && b.At >= left.At
                ? $", host was away {(b.At - left.At).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s" : "";
            return new(UpdateStatusKind.Updated, $"Updated to {running}{away}.");
        }
        if (s.Available is { } found)
        {
            return s.Downloaded == true
                ? new(UpdateStatusKind.Ready, $"Ready: {found} is downloaded. Restart to update.{still}")
                : new(UpdateStatusKind.Current, $"Running {running}; {found} is available.");
        }
        return new(UpdateStatusKind.Current, $"Up to date ({running}).");
    }

    // Why a switch did not happen, naming the thing (the file holder, the profile, the installer's
    // error). A reason no rule knows is quoted, never replaced by a generic one.
    public static string Reason(string? why)
    {
        if (string.IsNullOrWhiteSpace(why)) { return "the updater gave no reason"; }
        var first = why.Split('\n')[0].Trim().TrimEnd('.');
        const string Held = "files in the installation are held by ", Intact = "; the old install is intact";
        return first switch
        {
            _ when first.StartsWith(Held, StringComparison.Ordinal) => $"{Cut(first[Held.Length..], Intact)} holds files in the installation",
            _ when first.StartsWith("the Windows installation file check", StringComparison.Ordinal)
                || first.StartsWith("Windows file holders could not be checked", StringComparison.Ordinal) => Cut(first, Intact),
            _ when first.StartsWith("bridge profile ", StringComparison.Ordinal) => first,
            _ when first.StartsWith("the update did not take", StringComparison.Ordinal) => "the installer left the old version in place",
            _ when first.StartsWith("the update was not handed to the installer", StringComparison.Ordinal) => "the app closed before handing it to the installer",
            _ when first.StartsWith("the app is on ", StringComparison.Ordinal) && first.Contains(" but the host is on ", StringComparison.Ordinal)
                => Cut(first, "; the update has not converged"),
            _ when first.Contains("already being installed", StringComparison.Ordinal) => "another update is already being installed",
            _ when first.StartsWith("the update downloaded changed", StringComparison.Ordinal) || first.StartsWith("the update downloaded has changed", StringComparison.Ordinal)
                || first.Contains("is no longer the update downloaded", StringComparison.Ordinal) => "a newer update was downloaded meanwhile",
            _ when first.StartsWith("this copy of the app was not installed by its updater", StringComparison.Ordinal) => "this copy of the app wasn't installed by its updater",
            _ when first.StartsWith("no update has been downloaded", StringComparison.Ordinal) || first.StartsWith("no downloaded update", StringComparison.Ordinal)
                => "nothing has been downloaded yet",
            _ when first.StartsWith("the host's status could not be read", StringComparison.Ordinal)
                => "the host on this machine didn't answer" + (first.IndexOf(": ", StringComparison.Ordinal) is var i and >= 0 ? $" ({first[(i + 2)..]})" : ""),
            _ when first.StartsWith("installing ", StringComparison.Ordinal) && first.IndexOf(" failed: ", StringComparison.Ordinal) is var f and > 11
                => $"the installer for {first[11..f]} failed: {first[(f + 9)..]}",
            _ => $"the updater said: {(first.Length > 200 ? first[..200] + "\u2026" : first)}",
        };
    }

    static string Cut(string s, string at) => s.IndexOf(at, StringComparison.Ordinal) is var i and >= 0 ? s[..i] : s;
    static string Clock(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
}

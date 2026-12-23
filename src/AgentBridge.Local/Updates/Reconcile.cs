namespace AgentBridge.Local.Updates;

// #8406 (epic #8397): "reconcile, do not remember" as one pure function. Nothing in the product calls it yet.
//
// What it replaces kept a note of having tried: slot-handover.txt was written before acting and never deleted (audit
// row 2), the heal gave up for a release after one send or three failures (row 6), a leftover update-txn.json meant
// "an update is under way" to four readers and to no writer (row 15). Here nothing is remembered but the record, and
// every look answers from what is seen: the same observation always gets the same step, however often it was taken
// before, and "pending" is work to finish, never a reason to wait.

// A version folder under the root and whether it passes verification now.
public sealed record FolderSeen(VersionRef Version, bool Verifies);

// A running host. Folder is where it runs from, in a VersionRef's form (slots/<name>) when it is under the root.
public sealed record HostSeen(string Profile, int Pid, long Started, string? Version, string? Folder);

// Profiles are those whose host is meant to be running: one a person stopped is not listed, and stays stopped.
// Adoptable is InstallStateFile.Adopt's answer, used only when the record cannot be. Offered is the newest release this
// machine is offered, null while that is not known (offline is not a reason to do nothing else).
// Pointer is what active-slot.json names (InstallStateFile.PointerNames), PointerLooked whether it was looked at.
public sealed record Observed(StateRead Read, InstallState? State, InstallState? Adoptable, IReadOnlyList<FolderSeen> Folders,
    IReadOnlyList<string> Profiles, IReadOnlyList<HostSeen> Hosts, VersionRef? Offered, DateTimeOffset Now,
    InstallState? Pointer = null, bool PointerLooked = false);

public abstract record Step
{
    // Write this record where none can be read.
    public sealed record RebuildState(InstallState State) : Step;
    // Make the version's folder exist and verify (download, unpack, or unpack again). Never touches a host. Pointer, when
    // set, is a pointer repair to try alongside, best effort: a download never waits on it, nor it on a download.
    public sealed record Prepare(VersionRef Version, MovePointer? Pointer = null) : Step;
    // HostSwitcher's sequence for one profile: Old (if any) leaves, a host from To must prove itself.
    public sealed record Switch(string Profile, VersionRef To, HostSeen? Old) : Step;
    // In the record only: current becomes previous's version, and what was current stays named as pending.
    public sealed record ReturnToPrevious(string Why) : Step;
    // Start a host with no trial, when the version is the only one there is to run.
    public sealed record StartHost(string Profile, VersionRef Version) : Step;
    // Make active-slot.json name exactly the record's current and previous, through a writer that keeps the pointer's
    // generation rule. In one direction only: the pointer follows the record.
    public sealed record MovePointer(VersionRef Current, VersionRef? Previous) : Step;
    // Everything seen is as it should be, or the one thing that is not is said, with when it changes by itself.
    public sealed record Nothing(string Why, DateTimeOffset? LookAgainAt = null) : Step;
}

public static class Reconcile
{
    // The root launchers already on machines, and the host's look for its own app (SlotLayout.ActiveEntry), read only
    // active-slot.json. Left where it was, it names the record's previous after one switch and a folder the record no
    // longer names after two, and a damaged record would be rebuilt from it a release back. So a pointer that does not
    // name the record's current is moved, once nothing else is to be done: it is never what a host that is down or a
    // switch waits behind, and a pointer that cannot be written holds nothing else up. Previous is compared too: a
    // publication missed and a second switch made would otherwise leave the pointer's way back on a release the
    // record no longer names. While offline a newer offer stays a Prepare that cannot finish, so the repair rides with it.
    public static Step Next(Observed seen)
    {
        var step = Plan(seen);
        if (seen is not { Read: StateRead.Ok, State: { } state, PointerLooked: true }
            || seen.Pointer is { } pointer && SameFolder(pointer.Current.Folder, state.Current.Folder)
                && (pointer.Previous is null ? state.Previous is null : SameFolder(pointer.Previous.Folder, state.Previous?.Folder)))
        { return step; }
        var move = new Step.MovePointer(state.Current, state.Previous);
        return step switch
        {
            Step.Nothing => move,
            // Never onto a current that is itself being repaired: its folder does not verify yet.
            Step.Prepare prepare when !SameFolder(prepare.Version.Folder, state.Current.Folder) => prepare with { Pointer = move },
            _ => step,
        };
    }

    static Step Plan(Observed seen)
    {
        if (seen.Read != StateRead.Ok || seen.State is not { } state)
        {
            return seen.Adoptable is { } adoptable ? new Step.RebuildState(adoptable)
                : new Step.Nothing("there is no record, no pointer and no verified version folder: this installation has not been converted and still runs from current\\");
        }
        var current = state.Current;
        var previous = state.Previous is { } p && Verifies(seen, p) ? p : null;

        // The release to be on: the newest offered, else whatever the record already has on trial. Never an older one.
        var wanted = new[] { seen.Offered, state.Pending }.OfType<VersionRef>()
            .Where(v => VersionRef.Order(v.Version, current.Version) > 0)
            .MaxBy(v => v, Comparer<VersionRef>.Create((a, b) => VersionRef.Order(a.Version, b.Version) ?? 0));
        var prepared = wanted is not null && Verifies(seen, wanted);

        // A current version that cannot be run is left at once when there is one to go back to. Without one, a newer
        // release that is already prepared and not held is tried first (the old package may not be there to repair
        // from); failing that, current is repaired where it stands, and is still what runs.
        if (!Verifies(seen, current))
        {
            if (previous is not null) { return new Step.ReturnToPrevious($"the folder of {current.Version} is missing or fails verification"); }
            if (wanted is not null && prepared && HeldUntil(seen, state, wanted) is null && seen.Profiles.Count > 0)
            {
                return new Step.Switch(seen.Profiles[0], wanted, Host(seen, seen.Profiles[0]));
            }
            return new Step.Prepare(current);
        }
        if (previous is not null && HeldUntil(seen, state, current) is not null)
        {
            return new Step.ReturnToPrevious($"{current.Version} failed its proof {InstallState.FailedProofLimit} times on this machine");
        }

        DateTimeOffset? held = null;
        if (wanted is not null && prepared)
        {
            held = HeldUntil(seen, state, wanted);
            // The record moves with the first host that proves the release; the rest are then hosts not on current.
            if (held is null && seen.Profiles.Count > 0) { return new Step.Switch(seen.Profiles[0], wanted, Host(seen, seen.Profiles[0])); }
        }

        Step.Nothing? left = null;
        foreach (var profile in seen.Profiles)
        {
            var host = Host(seen, profile);
            if (host is not null && SameFolder(host.Folder, current.Folder)) { continue; }
            // A held current with nothing to go back to is still the only version there is: a missing host is
            // started from it, and a host running from somewhere else is left serving until the hold ends. That one
            // is only said once every other profile has been looked at: it must not hide a host that is down.
            if (HeldUntil(seen, state, current) is not { } until) { return new Step.Switch(profile, current, host); }
            if (host is null) { return new Step.StartHost(profile, current); }
            left ??= new($"{profile}'s host runs from {host.Folder ?? "an unknown folder"}, not {current.Version}, which failed its proof "
                + $"{InstallState.FailedProofLimit} times here and has no previous version to return to; it is moved after {until:u}", until);
        }
        // Only now the slow work: a download or an unpack never stands in front of a host that is down.
        if (wanted is not null && !prepared) { return new Step.Prepare(wanted); }
        if (left is not null) { return left; }

        if (wanted is not null && held is { } again)
        {
            return new Step.Nothing($"{wanted.Version} failed its proof {InstallState.FailedProofLimit} times on this machine, so it stays on {current.Version}, "
                + $"which works; {wanted.Version} is tried again after {again:u} or when a newer release is prepared", again);
        }
        if (wanted is not null)
        {
            return new Step.Nothing($"{wanted.Version} is prepared; no host is meant to be running, so it is switched to when one is started");
        }
        return new Step.Nothing($"up to date ({current.Version})");
    }

    // The record ReturnToPrevious asks for. What was current stays named (as pending): it is still a folder a host may
    // be running from, and still the release to go forward to once it is repaired or its hold ends. A pending release
    // newer than it is kept instead: that is the update target, and a host on the old current is still moved off it.
    public static InstallState Returned(InstallState state) =>
        state.Previous is null ? state : state with
        {
            Current = state.Previous, Previous = null,
            Pending = state.Pending is { } pending && VersionRef.Order(pending.Version, state.Current.Version) > 0 ? pending : state.Current,
        };

    // The hold of three failed proofs, as it stands on this look. It ends 24 h after the last failure by the
    // clock alone, and before that when a newer release is prepared: that release is then the one wanted, and going
    // on trial it takes the older counts out of the record (InstallState.OnTrial).
    static DateTimeOffset? HeldUntil(Observed seen, InstallState state, VersionRef version) => state.HeldUntil(version.Version, seen.Now);

    static bool Verifies(Observed seen, VersionRef version) => seen.Folders.Any(f => f.Verifies && SameFolder(f.Version.Folder, version.Folder));

    // Profile names compare as LocalEndpoint and ProfileApps compare them: without case on Windows.
    static HostSeen? Host(Observed seen, string profile) => seen.Hosts.FirstOrDefault(h => string.Equals(h.Profile, profile,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    public static bool SameFolder(string? a, string? b) => a is not null && b is not null
        && string.Equals(a.Replace('\\', '/').TrimEnd('/'), b.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

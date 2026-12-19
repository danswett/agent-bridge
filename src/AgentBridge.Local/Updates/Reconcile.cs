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
    InstallState? Pointer = null, bool PointerLooked = false)
{
    // What the installation is and what it was left in (#8413); null when not taken. Nothing below reads it yet (B2 does).
    public InstallCensus? Census { get; init; }
    // For the conversion only (#8413): the version current\ runs, with its package's SHA-256 as the release names it
    // (null while not known); the versions whose package is in root\store\ and verifies; whether the doctor's entry
    // points (launcher, shortcuts, sign-in task, Run key, PATH) all name the record's current.
    public VersionRef? Running { get; init; }
    public IReadOnlyList<VersionRef> Stored { get; init; } = [];
    public bool EntryPointsHold { get; init; }
}

public abstract record Step
{
    // Write this record where none can be read.
    public sealed record RebuildState(InstallState State) : Step;
    // Make the version's folder exist and verify (download, unpack, or unpack again). Never touches a host.
    public sealed record Prepare(VersionRef Version) : Step;
    // HostSwitcher's sequence for one profile: Old (if any) leaves, a host from To must prove itself.
    public sealed record Switch(string Profile, VersionRef To, HostSeen? Old) : Step;
    // In the record only: current becomes previous's version, and what was current stays named as pending.
    public sealed record ReturnToPrevious(string Why) : Step;
    // Start a host with no trial, when the version is the only one there is to run.
    public sealed record StartHost(string Profile, VersionRef Version) : Step;
    // Make active-slot.json name this version as current, through the pointer's own writer (SlotPointer.Publish, which
    // keeps what it named as previous). In one direction only: the pointer follows the record.
    public sealed record MovePointer(VersionRef Current) : Step;
    // Put the version's package in root\store\, from packages\ or else the feed by its SHA-256, and verify it there.
    public sealed record Store(VersionRef Version) : Step;
    // The doctor's first pass (#8407): the launcher, shortcuts, sign-in task, Run key and PATH name the record's current.
    public sealed record RepairEntryPoints : Step;
    // Write update-owner.json = supervisor. The one step that is not undone: from here Velopack's apply never runs.
    public sealed record TakeOver : Step;
    // Everything seen is as it should be, or the one thing  that is not is said, with when it changes by itself.
    public sealed record Nothing(string Why, DateTimeOffset? LookAgainAt = null) : Step;
}

public static class Reconcile
{
    // The root launchers already on machines, and the host's look for its own app (SlotLayout.ActiveEntry), read only
    // active-slot.json. Left where it was, it names the record's previous after one switch and a folder the record no
    // longer names after two, and a damaged record would be rebuilt from it a release back. So a pointer that does not
    // name the record's current is moved, once nothing else is to be done: it is never what a host that is down or a
    // switch waits behind, and a pointer that cannot be written holds nothing else up.
    public static Step Next(Observed seen)
    {
        if (seen.Census is { Layout: not InstallLayout.Converted } census) { return Convert(seen, census); }
        var step = Plan(seen);
        return step is Step.Nothing && seen is { Read: StateRead.Ok, State: { } state, PointerLooked: true }
            && !SameFolder(seen.Pointer?.Current.Folder, state.Current.Folder) ? new Step.MovePointer(state.Current) : step;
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

        // A current version that cannot be run is left at once when there is one to go back to. Without one it is
        // repaired where it stands, and is still what runs.
        if (!Verifies(seen, current))
        {
            return previous is not null ? new Step.ReturnToPrevious($"the folder of {current.Version} is missing or fails verification")
                : new Step.Prepare(current);
        }
        if (previous is not null && HeldUntil(seen, state, current) is not null)
        {
            return new Step.ReturnToPrevious($"{current.Version} failed its proof {InstallState.FailedProofLimit} times on this machine");
        }

        // The release to be on: the newest offered, else whatever the record already has on trial. Never an older one.
        var wanted = new[] { seen.Offered, state.Pending }.OfType<VersionRef>()
            .Where(v => VersionRef.Order(v.Version, current.Version) > 0)
            .MaxBy(v => v, Comparer<VersionRef>.Create((a, b) => VersionRef.Order(a.Version, b.Version) ?? 0));
        DateTimeOffset? held = null;
        var prepared = wanted is not null && Verifies(seen, wanted);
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

    // #8413: the bridge release on a machine the supervisor does not yet own. One step per pass, each one undone by
    // today's path still being in charge, until TakeOver, which is planned only when everything before it holds on the
    // same look: the package stored, its folder verified, the record naming it, every host serving from it, the pointer
    // naming it (the root launchers already on disk read only that), and the entry points. No offered release is taken
    // first: the version that runs is converted, and updates are the supervisor's once it owns them.
    static Step Convert(Observed seen, InstallCensus census)
    {
        const string Not = "not converted yet: ";
        if (census.Layout == InstallLayout.Empty) { return new Step.Nothing(Not + "nothing is installed here"); }
        if (census.Flags.FirstOrDefault(f => f.Row == "H27") is { } linked) { return new Step.Nothing($"{Not}{linked.File}: {linked.What}"); }
        var record = seen is { Read: StateRead.Ok, State: { } state } ? state : null;
        var version = record?.Current ?? seen.Adoptable?.Current ?? seen.Running;
        if (version is null) { return new Step.Nothing(Not + "which version runs here, and its package's SHA-256, are not known yet"); }
        if (!seen.Stored.Any(v => SameFolder(v.Folder, version.Folder))) { return new Step.Store(version); }
        if (record is null && !Verifies(seen, version)) { return new Step.Prepare(version); }
        if (record is null)
        {
            return new Step.RebuildState(seen.Adoptable is { } adopted && SameFolder(adopted.Current.Folder, version.Folder) ? adopted
                : new InstallState(version, Newest(seen.Folders.Where(f => f.Verifies && VersionRef.Order(f.Version.Version, version.Version) < 0)), null, 0, []));
        }
        // With no verified version to go back to, a version that keeps failing its proof is not started anyway, as an
        // owner would: the hosts stay where today's path keeps them, and the conversion is tried again when the hold ends.
        if (HeldUntil(seen, record, record.Current) is { } until && !(record.Previous is { } back && Verifies(seen, back)))
        {
            return new Step.Nothing($"{Not}{record.Current.Version} failed its proof {InstallState.FailedProofLimit} times from its version folder, "
                + $"so this machine stays on today's update path; tried again after {until:u}", until);
        }
        var step = Next(seen with { Census = null, Offered = null });
        if (step is not Step.Nothing) { return step; }
        if (seen.Profiles.Any(p => Host(seen, p) is not { } host || !SameFolder(host.Folder, record.Current.Folder))) { return step; }
        if (!seen.PointerLooked) { return new Step.Nothing(Not + "the pointer has not been looked at"); }
        return seen.EntryPointsHold ? new Step.TakeOver() : new Step.RepairEntryPoints();
    }

    // The newest of the verified folders older than the running version: the conversion's first record goes back to it.
    static VersionRef? Newest(IEnumerable<FolderSeen> older) =>
        older.Select(f => f.Version).Aggregate((VersionRef?)null, (best, v) => best is null || VersionRef.Order(v.Version, best.Version) > 0 ? v : best);

    // The record ReturnToPrevious asks for. What was current stays named (as pending): it is still a folder a host may
    // be running from, and still the release to go forward to once it is repaired or its hold ends.
    public static InstallState Returned(InstallState state) =>
        state.Previous is null ? state : state with { Current = state.Previous, Previous = null, Pending = state.Current };

    // The hold of three failed proofs, as it stands on this look. It ends 24 h after the last failure by the
    // clock alone, and before that when a newer release is prepared: that release is then the one wanted, and going
    // on trial it takes the older counts out of the record (InstallState.OnTrial).
    static DateTimeOffset? HeldUntil(Observed seen, InstallState state, VersionRef version) => state.HeldUntil(version.Version, seen.Now);

    static bool Verifies(Observed seen, VersionRef version) => seen.Folders.Any(f => f.Verifies && SameFolder(f.Version.Folder, version.Folder));

    static HostSeen? Host(Observed seen, string profile) => seen.Hosts.FirstOrDefault(h => h.Profile == profile);

    public static bool SameFolder(string? a, string? b) => a is not null && b is not null
        && string.Equals(a.Replace('\\', '/').TrimEnd('/'), b.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

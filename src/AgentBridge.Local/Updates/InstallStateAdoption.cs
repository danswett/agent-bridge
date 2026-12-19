using System.Text.Json;

namespace AgentBridge.Local.Updates;

// #8400 (epic #8397): where the record comes from on a machine that has none, and which folders an installation's
// programs may run from. While root launchers that know only active-slot.json are still on machines, that file is the
// older truth: adoption reads it and never changes it. Nothing in the product calls this yet.
public static partial class InstallStateFile
{
    public const string PointerFileName = "active-slot.json";
    // Verified folders kept, and names read at all: the first bounds the answer, the second that a listing (and the
    // stats made while walking it) ends.
    internal const int MostFolders = 256, MostListed = 65_536;

    // The record to start from when state.json is missing or damaged; never throws, and writes nothing. In order:
    // what active-slot.json names (the layout before this record); else the version folders that carry a kept
    // verification, where `runningFolder` (a folder a host is seen running from) is current if it is one of them and the
    // newest is otherwise, an older one is previous, and a newer one is pending. Null when there is nothing to adopt:
    // an installation not yet converted, which runs from current\.
    public static InstallState? Adopt(string root, string? runningFolder = null) => Adopt(root, runningFolder, out _);

    // `why` says what was left out of the answer or why there is none; null when nothing is to be said.
    public static InstallState? Adopt(string root, string? runningFolder, out string? why) => Adopt(root, runningFolder, false, out why);

    // Adoption never goes back a release. The pointer is moved only by a committed switch, so one a crash or an old
    // writer left behind would otherwise put a machine that had already moved on back a release, on every profile, and
    // lose the failed-proof counts. `runningServes` says the host seen in `runningFolder` has proved it is serving (it
    // answers on its pipe): when that folder is verified and newer than the pointer's current, it is current and the
    // pointer's is previous. Without that proof the pointer's current stays current, and the newest verified folder
    // above it is pending, never dropped: nothing proves it ran, and the switch to it is a trial like any other.
    public static InstallState? Adopt(string root, string? runningFolder, bool runningServes, out string? why) =>
        Adopt(root, runningFolder, runningServes, out why, MostListed);

    // `listed`: how many names in slots\ are read (MostListed; a test asks for fewer).
    internal static InstallState? Adopt(string root, string? runningFolder, out string? why, int listed) => Adopt(root, runningFolder, false, out why, listed);

    internal static InstallState? Adopt(string root, string? runningFolder, bool runningServes, out string? why, int listed)
    {
        why = null;
        try
        {
            if (SlotsLinked(root)) { why = SlotsAreLinked; return null; }
            if (Pointer(root) is { } pointed)
            {
                // A folder scan that fails costs the pending release, never what the pointer names.
                List<VersionRef> verified;
                try { verified = VerifiedFolders(root, runningFolder, listed, out why); }
                catch (Exception e) when (Unreadable(e)) { why = $"the version folders cannot be read ({e.GetType().Name}); the pointer's answer is kept"; verified = []; }
                var adopted = runningServes && runningFolder is not null
                    && verified.FirstOrDefault(f => SameFolder(root, f.Folder, runningFolder)) is { } proven
                    && VersionRef.Order(proven.Version, pointed.Current.Version) > 0
                    ? pointed with { Current = proven, Previous = pointed.Current }
                    : pointed;
                var newer = verified.LastOrDefault(f => VersionRef.Order(f.Version, adopted.Current.Version) > 0);
                return adopted with { Pending = newer };
            }
            var folders = VerifiedFolders(root, runningFolder, listed, out why);
            if (folders.Count == 0) { return null; }
            var current = folders.FirstOrDefault(f => runningFolder is not null && SameFolder(root, f.Folder, runningFolder)) ?? folders[^1];
            var newest = folders[^1];
            return new(current, folders.LastOrDefault(f => VersionRef.Order(f.Version, current.Version) < 0),
                VersionRef.Order(newest.Version, current.Version) > 0 ? newest : null);
        }
        catch (Exception e) when (Unreadable(e))
        {
            why = $"the version folders cannot be read ({e.GetType().Name})";
            return null;
        }
    }

    static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
        or InvalidOperationException or NotSupportedException or System.Security.SecurityException;

    static bool SameFolder(string root, string folder, string other) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, folder))),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, other))), StringComparison.OrdinalIgnoreCase);

    // What active-slot.json names now, for the planner to compare with the record; null when there is none that can be
    // read, or one SlotPointer would refuse: a pointer is only as good as its writer's next read of it. Never throws.
    public static InstallState? PointerNames(string root)
    {
        try { return SlotsLinked(root) ? null : Pointer(root, usable: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return null; }
    }

    // active-slot.json read as SlotLayout.ActiveEntry reads it: only the members needed, whatever else it holds, and
    // never a member twice. Adoption salvages what a damaged one still names; `usable` takes only what SlotPointer's
    // LoadState also would (at most 8 KiB, a generation above 0, a previous that is none or a slot).
    static InstallState? Pointer(string root, bool usable = false)
    {
        if (Bytes(Path.Combine(root, PointerFileName), usable ? 8192 : 16 * 1024, out _) is not { } bytes) { return null; }
        try
        {
            using var document = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 8 });
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object || Slot(json, "Current") is not { } current) { return null; }
            var previous = Slot(json, "Previous");
            var generation = Number(json, "Generation") is > 0 and var g ? g : 0;
            if (usable && (generation == 0 || previous is null && json.TryGetProperty("Previous", out var named) && named.ValueKind != JsonValueKind.Null))
            { return null; }
            return new(current, previous, null, generation, []);
        }
        // A damaged pointer is no pointer: the version folders are looked at next.
        catch (JsonException) { return null; }
    }

    static VersionRef? Slot(JsonElement json, string name)
    {
        if (!json.TryGetProperty(name, out var target) || target.ValueKind != JsonValueKind.Object
            || !target.TryGetProperty("Slot", out var slot) || slot.ValueKind != JsonValueKind.Object
            || Text(slot, "RelativePath")?.Replace('\\', '/').Split('/') is not ["slots", var folder]) { return null; }
        // The folder's name carries the package's SHA-256 whichever digest the receipt holds (SlotPointer.Pin).
        return VersionRef.FromFolderName(folder) is { } named && named.Version.Equals(Text(slot, "Version"), StringComparison.OrdinalIgnoreCase) ? named : null;
    }

    // Oldest first. A folder counts when SlotPointer.Remember left its verification beside it: that is written only
    // after every file was checked against the package. Whether it still verifies is for whoever starts it.
    // By name alone (no file touched) the folder a host runs from comes first and then the newest by version; folders
    // are then looked at in that order and the cap counts only the ones that count. So neither the running folder nor
    // the newest verified one is ever dropped, however many unverified or linked folders (a half-finished Prepare, a
    // stuck download) sort above it, in whatever order the file system lists them. Nor is the release to go back to:
    // with the cap full of newer ones, the newest verified folder older than the running one takes the last place.
    // At most `listed` names are read; the running folder is looked at by its own name whatever the listing holds, and
    // a listing cut short is said, as is what the cap leaves out.
    static List<VersionRef> VerifiedFolders(string root, string? runningFolder, int listed, out string? why)
    {
        why = null;
        var slots = Path.Combine(root, "slots");
        if (Linked(slots) || !Directory.Exists(slots)) { return []; }
        var newestFirst = Comparer<VersionRef>.Create((a, b) => VersionRef.Order(b.Version, a.Version) ?? 0);
        var names = new List<VersionRef>();
        var cut = false;
        var read = 0;
        foreach (var d in Directory.EnumerateDirectories(slots))
        {
            if (read++ == listed) { cut = true; break; }
            if (VersionRef.FromFolderName(Path.GetFileName(d)) is { } v) { names.Add(v); }
        }
        if (RunningSlot(root, runningFolder) is { } run && !names.Any(n => SameFolder(root, n.Folder, run.Folder))) { names.Add(run); }
        VersionRef[] named = [.. names
            .OrderByDescending(f => runningFolder is not null && SameFolder(root, f.Folder, runningFolder)).ThenBy(f => f, newestFirst)];
        var kept = new List<VersionRef>();
        VersionRef? running = null;
        var older = false;
        string? capped = null;
        foreach (var f in named)
        {
            if (Linked(Path.Combine(root, f.Folder))
                || Path.Combine(root, f.Folder + ".verified.json") is var verified && (Linked(verified)
                    || new FileInfo(verified) is not { Exists: true, Length: > 0 and <= 1 << 20 })) { continue; }
            var isOlder = running is not null && VersionRef.Order(f.Version, running.Version) < 0;
            if (kept.Count == MostFolders)
            {
                capped = $"more than {MostFolders} verified version folders; the oldest are ignored";
                if (running is null || older) { break; }
                if (!isOlder) { continue; }
                kept[^1] = f;
                break;
            }
            kept.Add(f);
            if (kept.Count == 1 && runningFolder is not null && SameFolder(root, f.Folder, runningFolder)) { running = f; }
            older |= isOlder;
        }
        why = string.Join("; ", new[] { cut ? $"more than {listed} names in slots; the rest were not looked at" : null, capped }.OfType<string>()) is { Length: > 0 } said ? said : null;
        return [.. kept.OrderBy(f => f, Comparer<VersionRef>.Create((a, b) => VersionRef.Order(a.Version, b.Version) ?? 0))];
    }

    // The folder a host is seen running from, when it is a version folder directly under slots\.
    static VersionRef? RunningSlot(string root, string? runningFolder)
    {
        if (runningFolder is null) { return null; }
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, runningFolder)));
        return string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(Path.Combine(root, "slots")), StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(full) ? VersionRef.FromFolderName(Path.GetFileName(full)) : null;
    }

    // The folders this installation's programs may run from, as full paths: exactly the record's current, previous and
    // pending. Without a usable record, what Adopt would start from. current\ is named only when there is nothing else
    // to name, the installation not yet converted; once a record or a pointer exists, a program in current\ is the
    // pre-slot copy an old shortcut starts (audit row 11) and is not one of ours. Never throws. It fails closed: with
    // slots\ a link nothing is named, a named folder that is itself a link is left out, and `why` says which.
    //
    // This says WHICH folders the record names, and nothing more. It does not verify a file in them and it gives no
    // caller any authority: a caller check asks InNamedFolder, and still has its own question (is this an agent?) to ask.
    public static IReadOnlyList<string> NamedFolders(string root) => NamedFolders(root, out _);

    public static IReadOnlyList<string> NamedFolders(string root, out string? why) => [.. Named(root, out why).Select(n => n.Folder)];

    // Each named folder with the version it holds; current\ holds none that is known.
    internal static IReadOnlyList<(string Folder, VersionRef? Version)> Named(string root, out string? why)
    {
        why = null;
        try
        {
            root = Path.GetFullPath(root);
            if (SlotsLinked(root)) { why = SlotsAreLinked; return []; }
            var state = Read(root).State ?? Adopt(root);
            (string Folder, VersionRef? Version)[] named = state is null ? [(Path.Combine(root, "current"), null)]
                : [.. new[] { state.Current, state.Previous, state.Pending }.OfType<VersionRef>().DistinctBy(v => v.Folder, StringComparer.OrdinalIgnoreCase)
                    .Select(v => (Path.GetFullPath(Path.Combine(root, v.Folder)), (VersionRef?)v))];
            (string, VersionRef?)[] real = [.. named.Where(n => !Linked(n.Folder))];
            if (real.Length != named.Length) { why = "a named folder is a link and is not named"; }
            return real;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException)
        {
            why = $"the named folders cannot be read ({e.GetType().Name})";
            return [];
        }
    }
}

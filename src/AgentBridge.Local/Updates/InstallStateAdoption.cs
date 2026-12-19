using System.Text.Json;

namespace AgentBridge.Local.Updates;

// #8400 (epic #8397): where the record comes from on a machine that has none, and which folders an installation's
// programs may run from. While root launchers that know only active-slot.json are still on machines, that file is the
// older truth: adoption reads it and never changes it. Nothing in the product calls this yet.
public static partial class InstallStateFile
{
    public const string PointerFileName = "active-slot.json";
    // Folders looked at for a kept verification, and names read at all: the first bounds the files touched, the second
    // only that a listing ends.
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
    public static InstallState? Adopt(string root, string? runningFolder, bool runningServes, out string? why)
    {
        why = null;
        try
        {
            if (SlotsLinked(root)) { why = SlotsAreLinked; return null; }
            if (Pointer(root) is { } pointed)
            {
                var verified = VerifiedFolders(root, runningFolder, out why);
                var adopted = runningServes && runningFolder is not null
                    && verified.FirstOrDefault(f => SameFolder(root, f.Folder, runningFolder)) is { } proven
                    && VersionRef.Order(proven.Version, pointed.Current.Version) > 0
                    ? pointed with { Current = proven, Previous = pointed.Current }
                    : pointed;
                var newer = verified.LastOrDefault(f => VersionRef.Order(f.Version, adopted.Current.Version) > 0);
                return adopted with { Pending = newer };
            }
            var folders = VerifiedFolders(root, runningFolder, out why);
            if (folders.Count == 0) { return null; }
            var current = folders.FirstOrDefault(f => runningFolder is not null && SameFolder(root, f.Folder, runningFolder)) ?? folders[^1];
            var newest = folders[^1];
            return new(current, folders.LastOrDefault(f => VersionRef.Order(f.Version, current.Version) < 0),
                VersionRef.Order(newest.Version, current.Version) > 0 ? newest : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        {
            why = $"the version folders cannot be read ({e.GetType().Name})";
            return null;
        }
    }

    static bool SameFolder(string root, string folder, string other) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, folder))),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, other))), StringComparison.OrdinalIgnoreCase);

    // What active-slot.json names now, for the planner to compare with the record; null when there is none that can be
    // read. Never throws.
    public static InstallState? PointerNames(string root)
    {
        try { return SlotsLinked(root) ? null : Pointer(root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return null; }
    }

    // active-slot.json read as SlotLayout.ActiveEntry reads it: only the members needed, whatever else it holds.
    static InstallState? Pointer(string root)
    {
        if (Bytes(Path.Combine(root, PointerFileName), 16 * 1024, out _) is not { } bytes) { return null; }
        try
        {
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 8 });
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object || Slot(json, "Current") is not { } current) { return null; }
            return new(current, Slot(json, "Previous"), null, Number(json, "Generation") is > 0 and var generation ? generation : 0, []);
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
    // The cap is on what is looked at, and is applied last: by name alone (no file touched) the folder a host runs from
    // comes first and then the newest by version, so neither is ever the one a full folder drops, in whatever order
    // the file system lists them. What the cap leaves out is said.
    static List<VersionRef> VerifiedFolders(string root, string? runningFolder, out string? why)
    {
        why = null;
        var slots = Path.Combine(root, "slots");
        if (Linked(slots) || !Directory.Exists(slots)) { return []; }
        var newestFirst = Comparer<VersionRef>.Create((a, b) => VersionRef.Order(b.Version, a.Version) ?? 0);
        VersionRef[] named = [.. Directory.EnumerateDirectories(slots).Take(MostListed)
            .Select(d => VersionRef.FromFolderName(Path.GetFileName(d))).OfType<VersionRef>()
            .OrderByDescending(f => runningFolder is not null && SameFolder(root, f.Folder, runningFolder)).ThenBy(f => f, newestFirst)];
        if (named.Length > MostFolders) { why = $"more than {MostFolders} version folders; the {named.Length - MostFolders} oldest are ignored"; }
        return [.. named.Take(MostFolders).Where(f => !Linked(Path.Combine(root, f.Folder))
                && Path.Combine(root, f.Folder + ".verified.json") is var kept && !Linked(kept) && new FileInfo(kept) is { Exists: true, Length: > 0 and <= 1 << 20 })
            .OrderBy(f => f, Comparer<VersionRef>.Create((a, b) => VersionRef.Order(a.Version, b.Version) ?? 0))];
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

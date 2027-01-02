using System.Text.Json;

namespace AgentBridge.Local.Updates;

// #8400 (epic #8397): where the record comes from on a machine that has none, and which folders an installation's
// programs may run from. While root launchers that know only active-slot.json are still on machines, that file is the
// older truth: adoption reads it and never changes it. Nothing in the product calls this yet.
public static partial class InstallStateFile
{
    public const string PointerFileName = "active-slot.json";
    const int MostFolders = 256;

    // The record to start from when state.json is missing or damaged; never throws, and writes nothing. In order:
    // what active-slot.json names (the layout before this record); else the version folders that carry a kept
    // verification, where `runningFolder` (a folder a host is seen running from) is current if it is one of them and the
    // newest is otherwise, an older one is previous, and a newer one is pending. Null when there is nothing to adopt:
    // an installation not yet converted, which runs from current\.
    public static InstallState? Adopt(string root, string? runningFolder = null)
    {
        try { return Adopted(root, runningFolder); }
        catch (Exception e) when (Unreadable(e)) { return null; }
    }

    static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
        or InvalidOperationException or NotSupportedException or System.Security.SecurityException;

    // Adopt, except that folders that could not be listed throw rather than read as none.
    static InstallState? Adopted(string root, string? runningFolder = null)
    {
        if (Pointer(root) is { } pointed) { return pointed; }
        var folders = VerifiedFolders(root);
        if (folders.Count == 0) { return null; }
        var current = folders.FirstOrDefault(f => runningFolder is not null && SameFolder(root, f.Folder, runningFolder)) ?? folders[^1];
        var newest = folders[^1];
        return new(current, folders.LastOrDefault(f => VersionRef.Order(f.Version, current.Version) < 0),
            VersionRef.Order(newest.Version, current.Version) > 0 ? newest : null);
    }

    static bool SameFolder(string root, string folder, string other) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, folder))),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, other))), StringComparison.OrdinalIgnoreCase);

    // active-slot.json read as SlotLayout.ActiveEntry reads it: only the members needed, whatever else it holds.
    static InstallState? Pointer(string root)
    {
        try
        {
            if (Bytes(Path.Combine(root, PointerFileName), 16 * 1024, out _) is not { } bytes) { return null; }
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 8 });
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object || Slot(json, "Current") is not { } current) { return null; }
            return new(current, Slot(json, "Previous"), null, Number(json, "Generation") is > 0 and var generation ? generation : 0, []);
        }
        // A damaged or unreadable pointer is no pointer: the version folders are looked at next.
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException
            or System.Security.SecurityException) { return null; }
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
    // after every file was checked against the package. Whether it still verifies is for whoever starts it. More
    // folders than are read is an IOException, not the first ones: orphans listed first could hide current's, and a
    // caller would decide (and write) a return from a partial list (Q36 on #10399).
    internal static List<VersionRef> VerifiedFolders(string root)
    {
        var slots = Path.Combine(root, "slots");
        if (Linked(slots) || !Directory.Exists(slots)) { return []; }
        var listed = Directory.EnumerateDirectories(slots).Take(MostFolders + 1).ToList();
        if (listed.Count > MostFolders) { throw new IOException($"more than {MostFolders} folders in slots"); }
        return [.. listed.Where(d => !Linked(d))
            .Select(d => VersionRef.FromFolderName(Path.GetFileName(d)))
            .OfType<VersionRef>()
            .Where(f => Path.Combine(slots, Path.GetFileName(f.Folder) + ".verified.json") is var kept && !Linked(kept) && new FileInfo(kept) is { Exists: true, Length: > 0 and <= 1 << 20 })
            .OrderBy(f => f, Comparer<VersionRef>.Create((a, b) => VersionRef.Order(a.Version, b.Version)))];
    }

    // #10783: a kept verification says the folder verified once, not that it still does. This checks it again with a
    // launch's own checks (SlotVerification), so it refuses exactly what a launch refuses (Q43 on #10800). The target
    // must have the shape a launch accepts (SlotLayout's copy of CheckReference) and name this folder; the record holds
    // no pointer target to compare it with, so the package must be there too, from which a launch could repair. False
    // when any of that would be refused; null when it could not be read to tell, which is no reason to drop anything.
    internal static bool? Reverify(string root, VersionRef version)
    {
        var held = new List<IDisposable>();
        try { return Reverify(root, version, held); }
        finally { held.ForEach(h => h.Dispose()); }
    }

    // A launch's pin of the folder for the supervisor's start: Reverify's checks, with every file it opened held until
    // the lease is disposed, as a launch holds its slot for the life of its host. Null when refused or unreadable.
    public static IDisposable? Pin(string root, VersionRef version)
    {
        var held = new List<IDisposable>();
        bool? pinned = null;
        // Whatever was opened is let go unless all of it is handed over, an unexpected exception included.
        try { pinned = Reverify(root, version, held); }
        finally { if (pinned != true) { held.ForEach(h => h.Dispose()); } }
        return pinned == true ? new Leases(held) : null;
    }

    sealed class Leases(List<IDisposable> held) : IDisposable { public void Dispose() => held.ForEach(h => h.Dispose()); }

    static bool? Reverify(string root, VersionRef version, List<IDisposable> held)
    {
        var folder = Path.Combine(root, version.Folder.Replace('/', Path.DirectorySeparatorChar));
        var verifiedFile = folder + ".verified.json";
        try
        {
            SlotVerification.NoLinks(verifiedFile);
            if (Bytes(verifiedFile, 1 << 20, out _) is not { } bytes
                || JsonSerializer.Deserialize<KeptVerification>(new MemoryStream(bytes), KeptJson) is not { } kept
                || !SlotVerification.Usable(kept.PackageLength, kept.Files, kept.Required)
                || kept.Target is not { ValueKind: JsonValueKind.Object } target || SlotLayout.SlotName(target) is not { } name
                || !Reconcile.SameFolder("slots/" + name, version.Folder) || !SlotLayout.Bound(target, name)) { return false; }
            // One read of the pointer serves both checks: a second could name what the first did not (Q42 on #10800).
            var pointed = SlotLayout.PointerTarget(root, name);
            if (pointed is { } launch && !JsonElement.DeepEquals(launch, target)) { return false; }
            SlotVerification.NoLinks(folder);
            if (!Directory.Exists(folder)) { return false; }
            var packagePath = Path.Combine(root, Text(target, "Package")!.Replace('/', Path.DirectorySeparatorChar));
            SlotVerification.NoLinks(packagePath);
            // A lost package is accepted as a launch accepts it only when the pointer's target vouches for the receipt.
            var package = SlotVerification.Package(packagePath, kept.PackageLength, verifiedFile, held.Add);
            if (package == SlotVerification.PackageSeen.Differs || package == SlotVerification.PackageSeen.Lost && pointed is null) { return false; }
            SlotVerification.CheckFiles(folder, kept.Files, kept.Required, held.Add);
            return true;
        }
        // A malformed target (a lone surrogate GetString cannot decode) is a mismatch, as SlotLayout.NamedEntries reads it.
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException) { return false; }
        catch (Exception e) when (Unreadable(e)) { return null; }
    }

    // SlotPointer's Verified, read as Recall reads it, with the target left as it is written.
    sealed record KeptVerification(JsonElement Target, long PackageLength, SlotVerification.VerifiedFile[] Files, string[] Required);
    static readonly JsonSerializerOptions KeptJson = new() { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true };

    // The verification Reverify found no longer matching is dropped, so the next look sees the folder as not verified
    // and prepares it again. False when it could not be.
    internal static bool ForgetVerification(string root, VersionRef version)
    {
        try { File.Delete(Path.Combine(root, version.Folder.Replace('/', Path.DirectorySeparatorChar)) + ".verified.json"); return true; }
        catch (Exception e) when (Unreadable(e)) { return false; }
    }

    // Which counted failure of which folder was last checked again, beside the record: a held Current whose start keeps
    // being refused is hashed once for that failure, not on every look. Lost or damaged, it is checked once more.
    const string RecheckedFileName = "rechecked.txt";

    static string RecheckKey(VersionRef version, FailedProof failure) =>
        $"{version.Folder} {failure.Count} {failure.LastAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    internal static bool Rechecked(string root, VersionRef version, FailedProof failure)
    {
        try { return Bytes(Path.Combine(root, RecheckedFileName), 1024, out _) is { } bytes && System.Text.Encoding.UTF8.GetString(bytes) == RecheckKey(version, failure); }
        catch (Exception e) when (Unreadable(e)) { return false; }
    }

    internal static void MarkRechecked(string root, VersionRef version, FailedProof failure)
    {
        var path = Path.Combine(root, RecheckedFileName);
        try { if (!Linked(path)) { File.WriteAllText(path, RecheckKey(version, failure)); } }
        catch (Exception e) when (Unreadable(e)) { }
    }

    // The folders this installation's programs may run from, as full paths: exactly the record's current, previous and
    // pending. Without a usable record, what Adopt would start from. current\ is named only when there is nothing else
    // to name, the installation not yet converted; once a record or a pointer exists, a program in current\ is the
    // pre-slot copy an old shortcut starts (audit row 11) and is not one of ours. Never throws: a root that is no path,
    // or version folders that could not all be listed, names no folder, so nothing may run from it.
    public static IReadOnlyList<string> NamedFolders(string root)
    {
        try
        {
            var state = Read(root).State ?? Adopted(root);
            return state is null ? [Path.Combine(Path.GetFullPath(root), "current")]
                : [.. new[] { state.Current, state.Previous, state.Pending }.OfType<VersionRef>()
                    .Select(v => Path.GetFullPath(Path.Combine(root, v.Folder))).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception e) when (Unreadable(e))
        {
            return [];
        }
    }
}

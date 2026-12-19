using System.Text.Json;

namespace AgentBridge.Local.Updates;

// #8413 B1: what an installation is, and every state the audit (docs/design/update-holds.md, rows H11-H32) found it can
// be left in, as the bridge release meets it. Only looks: nothing is written, moved, locked or hashed, and it never
// throws. The planner gets it as Observed.Census; what to do about each row is the planner's (B2), not this.
//
// Not here on purpose: H30 (a held .migration.lock or .velopack_lock; opening one to look could make an installer's
// own open fail, and it passes by itself), H11 (shortcuts live outside the root: the doctor, #8407) and H18 (a format
// risk of a release, not a state of a disk).
public enum InstallLayout { Empty, InPlace, Slotted, Converted }

// Row is the audit row; File is what it was seen in, relative to the root (a profile's folder is a full path).
public sealed record CensusFlag(string Row, string File, string What);

public sealed record InstallCensus(InstallLayout Layout, IReadOnlyList<CensusFlag> Flags)
{
    const string Ledger = "stable-entry.json", Transaction = "update-txn.json", Coordinator = "app-update-coordinator";
    static readonly string[] Aliases = ["AgentBridge.exe", "agent-bridge-hostw.exe"];

    public static InstallCensus Take(string root, IEnumerable<string>? profileFolders = null)
    {
        var flags = new List<CensusFlag>();
        void Flag(string row, string file, string what) => flags.Add(new(row, file, what));
        root = Path.GetFullPath(root);
        string At(string name) => Path.Combine(root, name);

        var slotsLinked = InstallStateFile.Linked(At("slots"));
        if (slotsLinked) { Flag("H27", "slots", "the slots folder is a link, so nothing under it is read"); }

        if (Read(At(Transaction), out var unreadable) is { } txn) { txn.Dispose(); Flag("H15", Transaction, "an update record is left behind"); }
        else if (unreadable) { Flag("H16", Transaction, "an update record is left behind and cannot be read"); }

        var pointerThere = Exists(At(InstallStateFile.PointerFileName));
        var named = pointerThere ? InstallStateFile.PointerNames(root) : null;
        string? pointerCurrent = null; var packagesNamed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (pointerThere && named is null) { Flag("H24", InstallStateFile.PointerFileName, "the pointer cannot be read"); }
        else if (named is not null && Read(At(InstallStateFile.PointerFileName), out _) is { } pointer)
        {
            using (pointer)
            {
                pointerCurrent = named.Current.Folder;
                if (named.Previous?.Folder is { } previous && string.Equals(previous, pointerCurrent, StringComparison.OrdinalIgnoreCase))
                { Flag("H32", InstallStateFile.PointerFileName, "the pointer names its current version as its previous one"); }
                var current = Package(pointer.RootElement, "Current");
                if (current is not null && !Exists(At(current))) { Flag("H13", current, "the pointer's current package is gone"); }
                if (current is not null) { packagesNamed.Add(current); }
                if (Package(pointer.RootElement, "Previous") is { } kept) { packagesNamed.Add(kept); }
            }
        }

        var ledgerThere = Exists(At(Ledger));
        if (Read(At(Ledger), out _) is { } ledger)
        {
            using (ledger)
            {
                if (Package(ledger.RootElement, null) is { } package)
                {
                    packagesNamed.Add(package);
                    if (!Exists(At(package))) { Flag("H14", package, "the package the startup files were made from is gone"); }
                }
                if (pointerCurrent is not null && Folder(ledger.RootElement) is { } first && !string.Equals(first, pointerCurrent, StringComparison.OrdinalIgnoreCase))
                { Flag("H17", Ledger, "the root's startup files are still the first slotted version's"); }
            }
        }
        if (ledgerThere && !pointerThere) { Flag("H19", Ledger, "the startup files were made, and no version was ever made current"); }

        var activation = SlotLayout.ActivationOn(root);
        if (pointerThere && !activation) { Flag("H22", InstallStateFile.PointerFileName, "a version is current while slots are off"); }

        var layout = UpdateOwner.Supervisor(root) ? InstallLayout.Converted
            : pointerThere || ledgerThere || (!slotsLinked && List(At("slots"), "*.verified.json").Length > 0) ? InstallLayout.Slotted
            : Directory.Exists(At("current")) ? InstallLayout.InPlace : InstallLayout.Empty;
        if (layout is InstallLayout.Slotted or InstallLayout.Converted)
        {
            if (!Directory.Exists(At("current"))) { Flag("H23", "current", "the pre-slot folder, the way back, is gone"); }
            foreach (var alias in Aliases.Where(a => !Exists(At(a)))) { Flag("H26", alias, "a startup file at the root is missing"); }
        }

        foreach (var name in List(root, ".bootstrap-*.tmp").Concat(List(root, "*.rebootstrap-old*")))
        { Flag("H20", name, "a startup file update was interrupted"); }
        foreach (var name in List(root, ".baseline-handoff-*.tmp").Concat(List(root, ".slot-activation-*.tmp")))
        { Flag("H29", name, "a temporary file is left behind"); }
        if (Directory.Exists(At("current-inplace"))) { Flag("H29", "current-inplace", "a copy of the pre-slot folder is left behind"); }
        if (!InstallStateFile.Linked(At("packages")))
        {
            foreach (var package in List(At("packages"), "slot-*.nupkg").Select(n => "packages/" + n).Where(p => !packagesNamed.Contains(p)))
            { Flag("H29", package, "a package nothing names is left behind"); }
        }
        foreach (var profile in profileFolders ?? [])
        {
            var staging = Path.Combine(profile, Coordinator);
            if (!InstallStateFile.Linked(staging) && Directory.Exists(staging) && Any(staging))
            { Flag("H12", staging, "the update coordinator's staging is left behind"); }
        }

        return new(layout, [.. flags.OrderBy(f => f.Row, StringComparer.Ordinal).ThenBy(f => f.File, StringComparer.Ordinal)]);
    }

    // The file as JSON; null with unreadable set when it is there and cannot be used.
    static JsonDocument? Read(string path, out bool unreadable)
    {
        unreadable = false;
        try
        {
            if (InstallStateFile.Bytes(path, 1 << 20, out var why) is not { } bytes) { unreadable = why is not null; return null; }
            return JsonDocument.Parse(bytes, new() { MaxDepth = 8 });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { unreadable = true; return null; }
    }

    // A target's package, when it is a file directly under packages\ (anything else names nowhere this looks).
    static string? Package(JsonElement json, string? member)
    {
        if (member is not null && (!json.TryGetProperty(member, out json) || json.ValueKind != JsonValueKind.Object)) { return null; }
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("Package", out var package) || package.ValueKind != JsonValueKind.String) { return null; }
        return package.GetString()!.Replace('\\', '/').Split('/') is ["packages", var name] && name.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)
            && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name.Trim('.').Length > 0 ? "packages/" + name : null;
    }

    static string? Folder(JsonElement json) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty("Slot", out var slot) && slot.ValueKind == JsonValueKind.Object
        && slot.TryGetProperty("RelativePath", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString()!.Replace('\\', '/') : null;

    static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    static string[] List(string folder, string pattern)
    {
        try { return Directory.Exists(folder) ? [.. Directory.EnumerateFileSystemEntries(folder, pattern).Take(64).Select(p => Path.GetFileName(p))] : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    static bool Any(string folder)
    {
        try { return Directory.EnumerateFileSystemEntries(folder).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

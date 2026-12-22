using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Local.Updates;

// One file of a version folder as its kept verification lists it: the name relative to the folder ('/' between), the
// length and the SHA-256 the file had when every file was checked against the package.
public sealed record KeptFile(string Name, long Length, string Sha256);

// The kept verification of a version folder: slots\<name>.verified.json, which SlotPointer.Remember writes beside the
// folder only after a full check of every file against the package. Read here tolerantly and never written.
//
// Two checks, and neither is the full one. Holds is a look: every listed file is there with its listed length, by one
// small read and one stat a file, no hashing (a full re-hash is what a launch does, SlotPointer.PinVerified, and costs
// seconds of disk for every folder on every look). Matches hashes exactly one file. A folder that passes Holds can
// still hold a changed file of the same length; only the file given to Matches is known to be the verified one.
public static class KeptVerification
{
    const int Limit = 1 << 20, MostFiles = 20_000;

    // Names compared as the file system compares them: where case counts, two names that differ only in case are two files.
    static readonly StringComparison Names = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // The files the folder's kept verification lists; null, with the reason, when there is none that can be used.
    public static IReadOnlyList<KeptFile>? Read(string root, VersionRef version, out string? why)
    {
        try
        {
            if (!version.Valid) { why = "the version cannot be used"; return null; }
            if (InstallStateFile.Bytes(Path.Combine(root, version.Folder + ".verified.json"), Limit, out why) is not { } bytes)
            { why ??= "it has no kept verification"; return null; }
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 8 });
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("Target", out var target) || target.ValueKind != JsonValueKind.Object
                || !target.TryGetProperty("Slot", out var slot) || slot.ValueKind != JsonValueKind.Object
                || !Reconcile.SameFolder(InstallStateFile.Text(slot, "RelativePath"), version.Folder)
                || !json.TryGetProperty("Files", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > MostFiles)
            { why = "its kept verification is for another folder or lists no files"; return null; }
            var files = new List<KeptFile>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || InstallStateFile.Text(item, "Name") is not { Length: > 0 } name
                    || InstallStateFile.Number(item, "Length") is not { } length || length < 0 || InstallStateFile.Text(item, "Sha256") is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigit)
                    || name.Contains('\\') || name.Split('/').Any(part => part is "" or "." or ".." || part.Contains(':')) || !names.Add(name))
                { why = "its kept verification lists a file that cannot be used"; return null; }
                files.Add(new(name, length, sha));
            }
            why = null;
            return files;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException
            or NotSupportedException or System.Security.SecurityException)
        {
            why = $"its kept verification cannot be read ({e.GetType().Name})";
            return null;
        }
    }

    // Whether the folder still looks like what was verified: no link at or below it, and every listed file there with its length.
    public static bool Holds(string root, VersionRef version, out string? why)
    {
        try
        {
            if (Read(root, version, out why) is not { } files) { return false; }
            var folder = Path.Combine(root, version.Folder);
            if (InstallStateFile.Linked(Path.Combine(root, "slots")) || InstallStateFile.Linked(folder) || !Directory.Exists(folder))
            { why = "the folder is missing or is a link"; return false; }
            var looked = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in files)
            {
                // A directory between the folder and the file that is a link takes the file from somewhere else.
                var at = folder;
                foreach (var part in file.Name.Split('/')[..^1])
                {
                    at = Path.Combine(at, part);
                    if (looked.Add(at) && InstallStateFile.Linked(at)) { why = $"{file.Name} is below a link"; return false; }
                }
                var entry = new FileInfo(Path.Combine(folder, file.Name));
                if (!entry.Exists || entry.Length != file.Length || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                { why = $"{file.Name} is missing, is a link or has another length than the one verified"; return false; }
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            why = $"the folder cannot be looked at ({e.GetType().Name})";
            return false;
        }
    }

    // Whether the open file, which is this one file of the folder (its name relative to the folder, as the file system
    // spells it), is byte for byte the file that was verified. The bytes hashed are the open file's own, never a file
    // found again by the listed name: in a folder that tells case apart (Linux; NTFS per-folder case sensitivity) a
    // planted agentbridge.exe beside a verified AgentBridge.exe is another file, and its own bytes are what decide.
    public static bool Matches(string root, VersionRef version, string name, FileStream file, out string? why)
    {
        try
        {
            if (Read(root, version, out why) is not { } files) { return false; }
            // Only Windows reads '\' as a separator; elsewhere it is part of a name, and no listed name holds one.
            if (OperatingSystem.IsWindows()) { name = name.Replace('\\', '/'); }
            if ((files.FirstOrDefault(f => f.Name.Equals(name, StringComparison.Ordinal))
                ?? files.FirstOrDefault(f => f.Name.Equals(name, Names))) is not { } kept)
            { why = $"{name} is not a file of the verified folder"; return false; }
            file.Position = 0;
            if (file.Length != kept.Length || !Convert.ToHexString(SHA256.HashData(file)).Equals(kept.Sha256, StringComparison.OrdinalIgnoreCase))
            { why = $"{name} is not the file that was verified"; return false; }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            why = $"{name} cannot be read ({e.GetType().Name})";
            return false;
        }
    }
}

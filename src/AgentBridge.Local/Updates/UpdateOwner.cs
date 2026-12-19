using System.Text.Json;

namespace AgentBridge.Local.Updates;

// The one switch for the whole update redesign (epic #8397): <root>\update-owner.json. Only an object whose "Owner" is
// exactly "supervisor" hands updates to the supervisor; a file that is missing, damaged, too large, a link, or that
// names anyone else means today's path. One file and one answer, so there is no machine on which half of the new
// path runs. Nothing in the product reads it yet.
public static class UpdateOwner
{
    public const string FileName = "update-owner.json";

    // The installation a running payload folder belongs to: <root>\current, or <root>\<folder>\<name> for a version
    // folder (VersionRef.Folder is always two parts). Only the path is read, never the disk: a build run from anywhere
    // else names a folder with no switch file in it, which is "not the supervisor's".
    public static string? RootOf(string payload)
    {
        try
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
            var parent = Path.GetDirectoryName(folder);
            if (string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase)) { return parent; }
            // Copilot on #8507: only slots\<name> and versions\<name>; any other two-level folder is in no installation.
            return Path.GetFileName(parent) is { } kind && (kind.Equals("slots", StringComparison.OrdinalIgnoreCase)
                || kind.Equals("versions", StringComparison.OrdinalIgnoreCase)) ? Path.GetDirectoryName(parent) : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    public static bool Supervisor(string root)
    {
        try
        {
            var path = Path.Combine(Path.GetFullPath(root), FileName);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) { return false; }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 4096) { return false; }
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            // A member written twice has no one meaning, so it is not an answer.
            using var document = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 4 });
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("Owner", out var owner) && owner.ValueKind == JsonValueKind.String
                && owner.GetString() == "supervisor";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }
}

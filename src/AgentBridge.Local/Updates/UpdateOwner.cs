using System.Text.Json;

namespace AgentBridge.Local.Updates;

// The one switch for the whole update redesign (epic #8397): <root>\update-owner.json. Only an object whose "Owner" is
// exactly "supervisor" hands updates to the supervisor; a file that is missing, damaged, too large, a link, or that
// names anyone else means today's path. One file and one answer, so there is no machine on which half of the new
// path runs. Nothing in the product reads it yet.
public static class UpdateOwner
{
    public const string FileName = "update-owner.json";

    // The installation a payload folder belongs to: <root>\current or <root>\slots\<name>. Null for anywhere else (a
    // build folder, say), which has no installation and so no owner but today's path. Only the path is read.
    public static string? RootOf(string payload)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
        var parent = Path.GetDirectoryName(folder);
        return string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(parent) : null;
    }

    public static bool Supervisor(string root)
    {
        try
        {
            var path = Path.Combine(Path.GetFullPath(root), FileName);
            // The install record's reader: it judges what the handle opened, so a link swapped in after the look is refused.
            if (InstallStateFile.Bytes(path, 4096, out _) is not { } bytes) { return false; }
            // A member written twice has no one meaning, so it is not an answer.
            using var document = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 4 });
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("Owner", out var owner) && owner.ValueKind == JsonValueKind.String
                && owner.ValueEquals("supervisor");
        }
        // InvalidOperationException: a string that is not valid UTF-16 (a lone \uD800) cannot be compared; it is not "supervisor",
        // and the launcher that asks must not end on it (#10805 review).
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException
            or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }
}

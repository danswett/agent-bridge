using System.Text.Json;

namespace AgentBridge.Local.Updates;

// The one switch for the whole update redesign (epic #8397): <root>\update-owner.json. Only an object whose "Owner" is
// exactly "supervisor" hands updates to the supervisor; a file that is missing, damaged, too large, a link, or that
// names anyone else means today's path. One file and one answer, so there is no machine on which half of the new
// path runs. Nothing in the product reads it yet.
public static class UpdateOwner
{
    public const string FileName = "update-owner.json";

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

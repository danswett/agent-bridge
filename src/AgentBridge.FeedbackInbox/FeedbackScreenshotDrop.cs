using System.Text.Json;

namespace AgentBridge.FeedbackInbox;

// Makes a report's screenshot viewable without widening the inbox's permissions (slipgates-feedback#49, option 1): the worker
// writes the top-level screenshotPng of each report it files to a folder the workflow uploads as a short-lived run artifact, and
// the issue links that run. Only a valid PNG of at most 1 MiB is written, named by the bundle's hash, so no sender text names a
// file. A screenshot that cannot be written is skipped; the full record (with its base64) is still filed.
public sealed class FeedbackScreenshotDrop(string directory, string runUrl)
{
    public const int MaxBytes = 1024 * 1024;
    public const string ArtifactName = "feedback-screenshots";
    static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    public string RunUrl { get; } = runUrl;

    // The file name written, or null when the report carries no screenshot that qualifies or it could not be written.
    public string? Write(string bundleHash, string? privateContent)
    {
        if (Png(privateContent) is not { } png) { return null; }
        var name = bundleHash + ".png";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, name), png);
            return name;
        }
        // A folder the workflow names badly (an invalid or unsupported path) is skipped like a full disk: the record still files.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException) { return null; }
    }

    internal static byte[]? Png(string? content)
    {
        if (content is null) { return null; }
        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("screenshotPng", out var value)
                || value.ValueKind != JsonValueKind.String) { return null; }
            var text = value.GetString()!;
            if (text.Length > (MaxBytes + 2) / 3 * 4) { return null; }
            var png = Convert.FromBase64String(text);
            return png.Length <= MaxBytes && png.AsSpan().StartsWith(Signature) ? png : null;
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException) { return null; }
    }
}

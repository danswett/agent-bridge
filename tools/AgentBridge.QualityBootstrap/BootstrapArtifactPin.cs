using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.QualityBootstrap;

public sealed record BootstrapArtifactPin(string Commit, string Sha256)
{
    public static BootstrapArtifactPin Load(string path)
    {
        string json;
        try { json = File.ReadAllText(path); }
        catch (FileNotFoundException) { throw new BootstrapRefusal("pin-missing"); }
        catch (DirectoryNotFoundException) { throw new BootstrapRefusal("pin-missing"); }
        // Invalid path strings (empty, embedded NUL, unsupported format) are input refusals too.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        { throw new BootstrapRefusal("io"); }
        return Parse(json);
    }

    public static BootstrapArtifactPin Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new BootstrapRefusal("pin-malformed");
            var properties = root.EnumerateObject().Select(p => p.Name).ToArray();
            if (properties.Distinct(StringComparer.Ordinal).Count() != properties.Length ||
                properties.Any(p => p is not ("schemaVersion" or "commit" or "sha256")) ||
                !root.TryGetProperty("schemaVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1)
                throw new BootstrapRefusal("pin-malformed");
            if (!root.TryGetProperty("commit", out var commit) || !root.TryGetProperty("sha256", out var hash) ||
                commit.ValueKind == JsonValueKind.Null || hash.ValueKind == JsonValueKind.Null)
                throw new BootstrapRefusal("pin-missing");
            if (commit.ValueKind != JsonValueKind.String || hash.ValueKind != JsonValueKind.String ||
                !Regex.IsMatch(commit.GetString()!, @"\A[0-9a-f]{40}\z") ||
                !Regex.IsMatch(hash.GetString()!, @"\A[0-9a-f]{64}\z"))
                throw new BootstrapRefusal("pin-malformed");
            return new(commit.GetString()!, hash.GetString()!);
        }
        catch (JsonException) { throw new BootstrapRefusal("pin-malformed"); }
        // Parse lets half a surrogate pair (\uD800 alone) through; reading that name or value throws.
        catch (InvalidOperationException) { throw new BootstrapRefusal("pin-malformed"); }
    }
}

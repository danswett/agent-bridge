using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ReleaseManifestCommand
{
    internal const string Usage = """
          release-manifest --release-json FILE --repository OWNER/REPO --out FILE [--publish]
              Generate beta-release.json offline; --publish uploads once or verifies existing bytes.

        """;

    [QualityCommand("release-manifest", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, int>? gh = null)
    {
        try
        {
            if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            var publish = false;
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i];
                if (name == "--publish" && !publish) { publish = true; continue; }
                if (name is not ("--release-json" or "--repository" or "--out") || ++i == args.Count ||
                    string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal) ||
                    !options.TryAdd(name, args[i])) throw new FormatException("Invalid release-manifest options; use --help.");
            }
            string Need(string name) => options.GetValueOrDefault(name) ??
                throw new FormatException("Requires --release-json, --repository and --out.");
            var repository = Need("--repository");
            if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9][A-Za-z0-9_.-]*\z"))
                throw new FormatException("Invalid repository.");
            var path = Path.GetFullPath(Need("--out"));
            using var document = JsonDocument.Parse(File.ReadAllText(Need("--release-json")));
            var release = document.RootElement;
            var json = Generate(release, repository, "Slipgates");
            var tag = Text(release, "tag_name")!;
            if (publish && Path.GetFileName(path) != "beta-release.json")
                throw new FormatException("publishing requires an output file named beta-release.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json, new UTF8Encoding(false));
            output.WriteLine($"Beta download manifest: {tag}, win-x64, win-arm64 -> {path}");
            if (!publish) return 0;
            gh ??= args =>
            {
                var result = GhCli.RunProcess(args, null);
                output.Write(result.Out); output.Write(result.Err);
                return result.Exit;
            };
            var existing = Named(release, "beta-release.json");
            if (existing.Length > 1) throw new FormatException("release has multiple beta-release.json assets; nothing was replaced");
            if (existing.Length == 1)
            {
                if (Text(existing[0], "state") != "uploaded")
                    throw new FormatException("existing beta-release.json is not uploaded; nothing was replaced");
                var scratch = Path.Combine(Path.GetDirectoryName(path)!, "beta-manifest-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(scratch);
                try
                {
                    var exit = gh(["release", "download", tag, "--repo", repository, "--pattern", "beta-release.json", "--dir", scratch]);
                    if (exit != 0) throw new FormatException($"existing Beta manifest download failed ({exit}); nothing was replaced");
                    if (!SHA256.HashData(File.ReadAllBytes(Path.Combine(scratch, "beta-release.json"))).AsSpan()
                        .SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))))
                        throw new FormatException("existing Beta manifest does not match the published release metadata; nothing was replaced");
                    output.WriteLine("Existing Beta manifest matches; retained without uploading");
                }
                finally { Directory.Delete(scratch, recursive: true); }
            }
            else
            {
                var exit = gh(["release", "upload", tag, path, "--repo", repository]);
                if (exit != 0) throw new FormatException($"Beta manifest upload failed ({exit}); no existing asset was replaced");
            }
            return 0;
        }
        catch (FormatException e) { output.WriteLine($"release-manifest: {e.Message}"); }
        catch (JsonException) { output.WriteLine("release-manifest: Invalid release metadata JSON."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        { output.WriteLine("release-manifest: Cannot read/write manifest files or start gh; check paths and access."); }
        return 2;
    }

    internal static string Generate(JsonElement release, string repository, string product)
    {
        if (release.ValueKind != JsonValueKind.Object) throw new FormatException("release metadata must be one object");
        if (Field(release, "draft").ValueKind != JsonValueKind.False) throw new FormatException("a draft is not a published Beta");
        if (Field(release, "prerelease").ValueKind != JsonValueKind.True) throw new FormatException("Beta metadata must describe a pre-release");
        var tag = Text(release, "tag_name") ?? "";
        if (!Regex.IsMatch(tag, @"\Av((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))\z") ||
            tag[1..].Split('.').Any(part => !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            throw new FormatException("Beta tag must be v<major>.<minor>.<patch>");
        var releaseUrl = $"https://github.com/{repository}/releases/tag/{tag}";
        if (Text(release, "html_url") != releaseUrl) throw new FormatException("release notes URL does not belong to this repository and tag");
        var date = Text(release, "published_at") ?? "";
        if (!Regex.IsMatch(date, @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})\z") ||
            !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var publishedAt))
            throw new FormatException("published_at must be an ISO timestamp for a published release");
        var assets = Field(release, "assets");
        if (assets.ValueKind != JsonValueKind.Array) throw new FormatException("release assets must be an array");
        var downloads = new Dictionary<string, object>();
        foreach (var (runtime, channel) in new[] { ("win-x64", "win"), ("win-arm64", "win-arm64") })
        {
            var name = $"{product}-{channel}-Setup.exe";
            var found = Named(release, name);
            if (found.Length != 1) throw new FormatException($"expected exactly one installer {name}, found {found.Length}");
            var asset = found[0];
            if (Text(asset, "state") != "uploaded") throw new FormatException($"installer {name} is not uploaded");
            var size = Field(asset, "size");
            if (size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var bytes) || bytes <= 0)
                throw new FormatException($"installer {name} must have a positive integer size");
            var url = $"https://github.com/{repository}/releases/download/{tag}/{name}";
            if (Text(asset, "browser_download_url") != url) throw new FormatException($"installer {name} URL does not belong to this repository and tag");
            var digest = Text(asset, "digest") ?? "";
            if (!Regex.IsMatch(digest, @"\Asha256:[0-9a-f]{64}\z"))
                throw new FormatException($"installer {name} must have GitHub's uploaded-asset SHA-256 digest");
            downloads.Add(runtime, new { fileName = name, url, sizeBytes = bytes, sha256 = digest[7..] });
        }
        var manifest = new
        {
            schemaVersion = 1,
            channel = "beta",
            version = tag[1..],
            tag,
            publishedAt = publishedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            releaseNotesUrl = releaseUrl,
            downloads
        };
        // PowerShell's indented JSON and Set-Content both use the platform newline, without a BOM.
        return JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            NewLine = Environment.NewLine
        }) + Environment.NewLine;
    }

    static JsonElement Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var item) ? item : default;
    static string? Text(JsonElement value, string name) => Field(value, name) is var item &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    static JsonElement[] Named(JsonElement release, string name) =>
        Field(release, "assets").EnumerateArray().Where(a => Text(a, "name") == name).ToArray();
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class AppFeedCheckCommand
{
    internal const string Usage = """
          app-feed-check --feed FILE --channel win|win-arm64 --version SEMVER --dir DIR --types Full[,Delta]
              Validate release membership, metadata, size and SHA256 against local package bytes, offline.
              Read-only; callers and packaging remain unchanged.

        """;

    [QualityCommand("app-feed-check", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        try
        {
            if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var key = args[i];
                if (key is not ("--feed" or "--channel" or "--version" or "--dir" or "--types") ||
                    ++i == args.Count || string.IsNullOrWhiteSpace(args[i]) ||
                    args[i].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(key, args[i]))
                    throw new FormatException("Invalid options; use --help.");
            }
            string Need(string key) => options.GetValueOrDefault(key) ??
                throw new FormatException("Requires --feed, --channel, --version, --dir and --types.");
            var channel = Need("--channel");
            var version = Need("--version");
            var types = Need("--types").Split(',');
            if (channel is not ("win" or "win-arm64")) throw new FormatException("Invalid channel.");
            if (version.Length > 128 || !Regex.IsMatch(version,
                @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z") ||
                version.Split('-', '+')[0].Split('.').Any(p => !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _)) ||
                version.Split('+')[0].Split('-', 2).Skip(1).SelectMany(p => p.Split('.'))
                    .Any(p => p.Length > 1 && p[0] == '0' && p.All(char.IsAsciiDigit)))
                throw new FormatException("Invalid bounded semantic version.");
            if (types.Length is < 1 or > 2 || types.Any(t => t is not ("Full" or "Delta")) ||
                types.Distinct(StringComparer.Ordinal).Count() != types.Length)
                throw new FormatException("Types must be a nonempty distinct Full/Delta set.");
            var expected = types.ToDictionary(t => PackageName(channel, version, t), t => t, StringComparer.OrdinalIgnoreCase);
            var directory = Path.GetFullPath(Need("--dir"));
            if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new FormatException("Artifact directory must be a regular directory.");
            using var feed = JsonDocument.Parse(File.ReadAllText(Need("--feed")));
            var assets = Field(feed.RootElement, "Assets");
            if (assets.ValueKind != JsonValueKind.Array) throw new FormatException("Feed Assets must be an array.");
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in assets.EnumerateArray())
            {
                var name = Text(entry, "FileName");
                if (!expected.ContainsKey(name)) throw new FormatException("Feed lists a package outside the expected release.");
                if (!listed.Add(name)) throw new FormatException("Feed lists a package more than once.");
                entries.Add(name, entry);
            }
            if (listed.Count != expected.Count) throw new FormatException("Feed is missing an expected package.");
            foreach (var (name, type) in expected)
            {
                var entry = entries[name];
                if (Text(entry, "PackageId") != "AgentBridgeApp" || Text(entry, "Version") != version || Text(entry, "Type") != type)
                    throw new FormatException("Package metadata does not match the expected release.");
                var hash = Text(entry, "SHA256");
                var size = Size(entry);
                // Only generated expected leaves are opened, never names or paths supplied by the feed.
                var path = Path.Combine(directory, name);
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new FormatException("Expected package must be a regular file.");
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var actualHash = Convert.ToHexString(SHA256.HashData(file));
                if (!string.Equals(hash, actualHash, StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("Package SHA256 does not match local bytes.");
                if (size != file.Length.ToString(CultureInfo.InvariantCulture))
                    throw new FormatException("Package size does not match local bytes.");
            }
            output.WriteLine("app-feed-check: Local package feed is valid.");
            return 0;
        }
        catch (FormatException e) { output.WriteLine($"app-feed-check: {e.Message}"); }
        catch (JsonException) { output.WriteLine("app-feed-check: Invalid feed JSON."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { output.WriteLine("app-feed-check: Cannot read feed or expected packages; check paths and access."); }
        return 2;
    }

    static string PackageName(string channel, string version, string type) =>
        $"AgentBridgeApp-{version}{(channel == "win" ? "" : "-win-arm64")}-{type.ToLowerInvariant()}.nupkg";

    static JsonElement Field(JsonElement entry, string name)
    {
        if (entry.ValueKind != JsonValueKind.Object) throw new FormatException("Feed entry must be an object.");
        var fields = entry.EnumerateObject().Where(p => p.NameEquals(name)).ToArray();
        if (fields.Length != 1) throw new FormatException("Feed is missing or duplicates a required field.");
        return fields[0].Value;
    }

    static string Text(JsonElement entry, string name)
    {
        var field = Field(entry, name);
        if (field.ValueKind != JsonValueKind.String) throw new FormatException("Feed field must be a string.");
        return field.GetString()!;
    }

    static string Size(JsonElement entry)
    {
        var field = Field(entry, "Size");
        // Match the source's string comparison, including JSON numeric values converted to strings.
        return field.ValueKind switch {
            JsonValueKind.String => field.GetString()!,
            JsonValueKind.Number when field.TryGetInt64(out var integer) => integer.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.Number when field.TryGetDouble(out var number) => number.ToString(CultureInfo.InvariantCulture),
            _ => throw new FormatException("Feed Size must be a string or number.")
        };
    }
}

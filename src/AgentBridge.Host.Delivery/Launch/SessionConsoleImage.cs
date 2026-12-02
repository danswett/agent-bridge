using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Host.Delivery.Launch;

// A session may outlive both serve and its installed package. Copy, never hard-link, its runtime.
internal static class SessionConsoleImage
{
    const string Host = "agent-bridge-host";
    static readonly Lazy<Snapshot> Current = new(() => Describe(AppContext.BaseDirectory,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Slipgates", "session-console")));
    internal sealed record Snapshot(string Source, string Folder, string[] Files)
    {
        public string Executable => Path.Combine(Folder, Host + ".exe");
    }

    public static string Executable => Current.Value.Executable;
    public static void Prepare() => Prepare(Current.Value);

    internal static Snapshot Describe(string source, string cache)
    {
        source = Path.GetFullPath(source);
        cache = Path.GetFullPath(cache);
        if (cache.StartsWith(Path.TrimEndingDirectorySeparator(source) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || string.Equals(source, cache, StringComparison.OrdinalIgnoreCase)) { throw new IOException("Session runtime must be outside the package."); }
        var files = new SortedSet<string>(StringComparer.Ordinal) { Host + ".exe", Host + ".dll", Host + ".deps.json", Host + ".runtimeconfig.json" };
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(source, Host + ".deps.json")));
        var target = manifest.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
        foreach (var library in manifest.RootElement.GetProperty("targets").GetProperty(target).EnumerateObject())
        {
            foreach (var kind in new[] { "runtime", "native", "runtimeTargets" })
            {
                if (!library.Value.TryGetProperty(kind, out var assets)) { continue; }
                foreach (var asset in assets.EnumerateObject())
                {
                    if (Path.GetFileName(asset.Name) == "_._") { continue; }
                    var relative = asset.Name.Replace('/', Path.DirectorySeparatorChar);
                    var leaf = Path.GetFileName(relative);
                    if (File.Exists(Path.Combine(source, leaf))) { relative = leaf; }
                    var full = Path.GetFullPath(Path.Combine(source, relative));
                    if (!full.StartsWith(Path.TrimEndingDirectorySeparator(source) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    { throw new IOException("Session runtime asset escapes the package."); }
                    files.Add(relative);
                }
            }
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(file + "\0"));
            using var input = File.OpenRead(Path.Combine(source, file));
            hash.AppendData(SHA256.HashData(input));
        }
        return new(source, Path.Combine(cache, Convert.ToHexString(hash.GetHashAndReset())), [.. files]);
    }

    internal static void Prepare(Snapshot image)
    {
        if (Directory.Exists(image.Folder)) { return; }
        var staging = image.Folder + "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var file in image.Files)
            {
                var destination = Path.Combine(staging, file);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(image.Source, file), destination);
            }
            try { Directory.Move(staging, image.Folder); }
            catch (IOException) when (Directory.Exists(image.Folder)) { }
        }
        finally { if (Directory.Exists(staging)) { Directory.Delete(staging, recursive: true); } }
    }
}

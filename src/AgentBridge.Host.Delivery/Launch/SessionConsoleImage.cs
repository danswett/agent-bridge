using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Host.Delivery.Launch;

// A session may outlive both serve and its installed package. Copy, never hard-link, its runtime.
internal static class SessionConsoleImage
{
    const string Host = "agent-bridge-host";
    static readonly Cached Current = new(() => Describe(AppContext.BaseDirectory,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentBridge", "session-console")),
        file =>
        {
            var info = new FileInfo(Path.Combine(AppContext.BaseDirectory, file));
            return new(info.Length, info.LastWriteTimeUtc.Ticks);
        });

    internal readonly record struct FileStamp(long Length, long LastWriteTicks);

    internal sealed class Cached(Func<Snapshot> describe, Func<string, FileStamp> stamp)
    {
        readonly object gate = new();
        Snapshot? current;
        (FileStamp Manifest, FileStamp Assembly) stamps;

        public Snapshot Get()
        {
            lock (gate)
            {
                var next = (stamp(Host + ".deps.json"), stamp(Host + ".dll"));
                if (current is null || next != stamps)
                {
                    // A failed refresh must not leave the stale file list available for reuse.
                    current = null;
                    stamps = next;
                    current = describe();
                }
                return current;
            }
        }

        public string Executable => Get().Executable;
        public Prepared Prepare()
        {
            var image = Get();
            return new(image, SessionConsoleImage.Prepare(image));
        }
    }

    internal sealed class Prepared(Snapshot image, FileStream lease) : IDisposable
    {
        public string Executable => image.Executable;
        public void Dispose() => lease.Dispose();
    }

    internal sealed record Snapshot(string Source, string Folder, string[] Files)
    {
        public string Executable => Path.Combine(Folder, Host + ".exe");
    }

    public static string Executable => Current.Executable;
    public static Prepared Prepare() => Current.Prepare();

    // Null, said once, when the copy cannot be prepared: the caller then starts from the installation,
    // whose running process makes app updates refuse until it ends.
    internal static Prepared? TryPrepare(string what, Action<string> log, Func<Prepared>? prepare = null)
    {
        try { return ConsoleStartup.Runtime(prepare ?? Prepare); }
        catch (SessionConsoleUnavailableException e)
        {
            log($"{what} runtime copy unavailable ({e.InnerException?.Message ?? e.Message}); started from the installation, which blocks app updates while it runs");
            return null;
        }
    }

    // Starts from the copy, leased until start returns (a started process maps the executable, which
    // keeps Prune off it), or from the installed executable when the copy is unavailable.
    internal static T Start<T>(string what, string installed, Func<string, T> start, Action<string> log, Func<Prepared>? prepare = null)
    {
        using var image = TryPrepare(what, log, prepare);
        return start(image?.Executable ?? installed);
    }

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
                    // Windows runtime manifests can list the omitted, optional crash dumper.
                    if (kind == "native" && leaf == "createdump.exe" && !File.Exists(full)) { continue; }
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

    internal static FileStream Prepare(Snapshot image)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(image.Folder)!);
        Prune(image);
        var held = File.Open(image.Folder + ".lease", FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var staging = image.Folder + "." + Guid.NewGuid().ToString("N");
        try
        {
            // A copy is named by its content but trusted only whole: a damaged one is moved aside (Prune deletes it
            // once idle) and copied again; one in use cannot move, which throws and the caller falls back.
            if (Directory.Exists(image.Folder) && !Intact(image))
            {
                Directory.Move(image.Folder, image.Folder + "." + Guid.NewGuid().ToString("N"));
            }
            if (!Directory.Exists(image.Folder))
            {
                Directory.CreateDirectory(staging);
                foreach (var file in image.Files)
                {
                    var destination = Path.Combine(staging, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(Path.Combine(image.Source, file), destination);
                }
                try { Directory.Move(staging, image.Folder); }
                catch (IOException) when (Directory.Exists(image.Folder)) { }
            }
            return held;
        }
        catch { held.Dispose(); throw; }
        finally { if (Directory.Exists(staging)) { Directory.Delete(staging, recursive: true); } }
    }

    // Every file is present at its source's length, so a cache cut short or partly deleted is never started.
    internal static bool Intact(Snapshot image) => image.Files.All(file =>
    {
        var copy = new FileInfo(Path.Combine(image.Folder, file));
        return copy.Exists && copy.Length == new FileInfo(Path.Combine(image.Source, file)).Length;
    });

    internal static void Prune(Snapshot image)
    {
        // Only Windows sharing checks prove that a runtime has no startup lease or loaded image.
        if (!OperatingSystem.IsWindows()) { return; }
        foreach (var folder in Directory.EnumerateDirectories(Path.GetDirectoryName(image.Folder)!))
        {
            var name = Path.GetFileName(folder);
            var version = name.Split('.')[0];
            if (folder == image.Folder || version.Length != 64 || !version.All(char.IsAsciiHexDigit)) { continue; }
            var staging = name != version;
            if (staging && (name.Length != 97 || !Guid.TryParseExact(name[65..], "N", out _)
                || Directory.GetLastWriteTimeUtc(folder) > DateTime.UtcNow.AddHours(-1))) { continue; }
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) { continue; }
                // Loaded images exclude writers; the startup lease protects the subsequent rename.
                using var lease = new FileStream(Path.Combine(Path.GetDirectoryName(folder)!, version + ".lease"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Delete, 4096, FileOptions.DeleteOnClose);
                using (staging ? null : File.Open(Path.Combine(folder, Host + ".exe"), FileMode.Open, FileAccess.ReadWrite, FileShare.Delete)) { }
                var retired = Path.Combine(Path.GetDirectoryName(folder)!, version + "." + Guid.NewGuid().ToString("N"));
                Directory.Move(folder, retired);
                Directory.Delete(retired, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine("session runtime retained: in use or unreadable"); }
        }
    }
}

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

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
        Held? held;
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
                    held?.Dispose();
                    held = null;
                    stamps = next;
                    current = describe();
                }
                return current;
            }
        }

        public string Executable => Get().Executable;
        // #8717: the copy is hashed once per process and then held, so later starts need not read it again.
        public Prepared Prepare()
        {
            lock (gate)
            {
                var image = Get();
                if (ReferenceEquals(held?.Image, image) && OperatingSystem.IsWindows())
                {
                    return new(image, SessionConsoleImage.Prepare(image, out _, trusted: true), held!.Share());
                }
                held?.Dispose();
                held = null;
                var lease = SessionConsoleImage.Prepare(image, out var verified);
                held = verified;
                return new(image, lease, verified.Share());
            }
        }
    }

    // Shares the cache's hold, so a refresh that drops it cannot unpin a copy this start still uses.
    internal sealed class Prepared(Snapshot image, FileStream lease, Held? verified = null) : IDisposable
    {
        public string Executable => image.Executable;
        public void Dispose() { lease.Dispose(); verified?.Dispose(); }
    }

    // Hashes: each file's SHA-256 in the package, in the order of Files.
    internal sealed record Snapshot(string Source, string Folder, string[] Files, byte[][]? Hashes = null)
    {
        public string Executable => Path.Combine(Folder, Host + ".exe");
    }

    // Every file of a copy, open for reading and shared only for reading: on Windows none can then be written,
    // deleted or renamed, nor its folder moved, so a copy verified through these handles stays verified.
    // Counted: the files close when the cache and every Prepared sharing it have let go.
    internal sealed class Held(Snapshot image, FileStream[] files) : IDisposable
    {
        int owners = 1;
        public Snapshot Image => image;
        public Held Share() { Interlocked.Increment(ref owners); return this; }
        public void Dispose()
        {
            if (Interlocked.Decrement(ref owners) == 0) { foreach (var file in files) { file.Dispose(); } }
        }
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
        var hashes = new List<byte[]>();
        foreach (var file in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(file + "\0"));
            using var input = File.OpenRead(Path.Combine(source, file));
            hashes.Add(SHA256.HashData(input));
            hash.AppendData(hashes[^1]);
        }
        return new(source, Path.Combine(cache, Convert.ToHexString(hash.GetHashAndReset())), [.. files], [.. hashes]);
    }

    internal static FileStream Prepare(Snapshot image)
    {
        var lease = Prepare(image, out var verified);
        verified.Dispose();
        return lease;
    }

    // trusted: the caller already holds this copy verified (Windows only), so it is not read again.
    internal static FileStream Prepare(Snapshot image, out Held verified, bool trusted = false)
    {
        verified = new(image, []);
        Directory.CreateDirectory(Path.GetDirectoryName(image.Folder)!);
        Prune(image);
        var held = File.Open(image.Folder + ".lease", FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (trusted) { return held; }
        var staging = image.Folder + "." + Guid.NewGuid().ToString("N");
        try
        {
            // A copy is named by its content but trusted only whole, byte for byte (#8717): a damaged one is moved
            // aside (Prune deletes it once idle) and copied again; one in use cannot move, which throws and the
            // caller falls back.
            if (Directory.Exists(image.Folder))
            {
                if (Hold(image) is { } intact)
                {
                    verified = intact;
                    return held;
                }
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
            verified = Hold(image) ?? throw new IOException("Session runtime copy does not match its package.");
            return held;
        }
        catch { verified.Dispose(); held.Dispose(); throw; }
        finally { if (Directory.Exists(staging)) { Directory.Delete(staging, recursive: true); } }
    }

    internal static bool Intact(Snapshot image)
    {
        using var held = Hold(image);
        return held is not null;
    }

    // Holds every file of the copy, then hashes each through its handle: null when one is missing or differs from
    // its package, so a copy cut short, partly deleted or altered at the same length is never started.
    // On Windows each handle must also resolve to its own path: a junction or symlink anywhere on it (#8751)
    // could be swapped later, but with none, every folder above a held file is pinned until it closes.
    static Held? Hold(Snapshot image)
    {
        if (image.Hashes is not { } hashes || hashes.Length != image.Files.Length) { return image.Files.Length == 0 ? new(image, []) : null; }
        var files = new List<FileStream>();
        try
        {
            for (var i = 0; i < image.Files.Length; i++)
            {
                var path = Path.Combine(image.Folder, image.Files[i]);
                files.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                if (OperatingSystem.IsWindows() && !Unlinked(files[^1].SafeFileHandle, path)) { return null; }
                if (!SHA256.HashData(files[^1]).AsSpan().SequenceEqual(hashes[i])) { return null; }
            }
            Held intact = new(image, [.. files]);
            files.Clear();
            return intact;
        }
        // A directory where a file belongs is denied: damaged, so copied again.
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { return null; }
        finally { foreach (var file in files) { file.Dispose(); } }
    }

    // Whether the open file is the one its path names with no link followed: the handle's final path equals the
    // path's long form, which keeps the link names a final path would replace by their targets.
    static bool Unlinked(SafeFileHandle handle, string path)
    {
        var final = new char[1024];
        var n = GetFinalPathNameByHandleW(handle, final, (uint)final.Length, 0);
        var full = new char[1024];
        var m = GetLongPathNameW(path, full, (uint)full.Length);
        if (n == 0 || n >= final.Length || m == 0 || m >= full.Length) { return false; }
        var real = new string(final, 0, (int)n);
        real = real.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + real[8..] : real.StartsWith(@"\\?\", StringComparison.Ordinal) ? real[4..] : real;
        return string.Equals(real, new string(full, 0, (int)m), StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetLongPathNameW(string lpszShortPath, [Out] char[] lpszLongPath, uint cchBuffer);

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

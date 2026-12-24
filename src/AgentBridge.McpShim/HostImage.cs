using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.McpShim;

internal sealed class HostImageException(string message) : Exception(message);

// The installed host this shim may start, held open so it cannot change between the check and the start.
internal sealed class VerifiedHost(string path, IReadOnlyList<FileStream> held) : IDisposable
{
    public string Path { get; } = path;

    public void Dispose()
    {
        foreach (var file in held) { file.Dispose(); }
    }
}

// The host pointer (#7455): {"host": "<install>\...\agent-bridge-host.exe", "sha256": {"agent-bridge-host.exe": "<hex>", ...}}, written by the
// host that last started serving. The shim starts only that image, only from inside the installation it was registered with, and only when
// every named file beside it (the executable always) has the recorded SHA-256. Each one is held open without write or delete sharing from
// its check until the child has started. An optional "runtime": {"host", "sha256"} names the host's copy of itself (#8417), checked the same way,
// and on Windows used only while a host holds it verified (#8717).
internal static partial class HostImage
{
    public static string ExeName => OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host";

    const int MaxPointer = 4096;
    const int MaxFiles = 8;

    // The session runtime the host copies itself to (SessionConsoleImage); derived here, never taken from the pointer.
    public static string SessionRuntime =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentBridge", "session-console");

    // #8417: the pointer's "runtime" entry, the host's copy of itself outside the installation, is preferred, so an update neither waits
    // for nor ends the MCP server. It is checked as strictly, only directly under runtimeRoot; on any failure, said, the installed host starts.
    public static VerifiedHost Open(string pointer, string install, string? runtimeRoot = null, Action<string>? log = null)
    {
        var (host, hashes, runtime) = Read(pointer);
        if (runtimeRoot is not null && runtime is not null)
        {
            try
            {
                var (copy, copyHashes) = runtime.Value.Image ?? throw new HostImageException("host pointer is malformed");
                if (!Path.IsPathFullyQualified(runtimeRoot) || !Path.IsPathFullyQualified(copy)) { throw new HostImageException("host pointer names a path that is not fully qualified"); }
                var root = Path.TrimEndingDirectorySeparator(Full(runtimeRoot));
                var folder = Path.GetDirectoryName(Full(copy)) ?? throw new HostImageException("host pointer names a root, not a file");
                if ((Under(root, folder) || string.Equals(folder, root, Comparison)) && (!string.Equals(Path.GetDirectoryName(folder), root, Comparison) || !Hex().IsMatch(Path.GetFileName(folder))))
                { throw new HostImageException("runtime copy is not a folder directly under the session runtime"); }
                if (OperatingSystem.IsWindows() && Under(root, folder) && !Held(Path.Combine(folder, "agent-bridge-host.deps.json")))
                { throw new HostImageException("runtime copy is not held by a host that verified it"); }
                return Verify(copy, copyHashes, root, "the session runtime");
            }
            catch (Exception e) when (e is HostImageException or IOException or UnauthorizedAccessException or ArgumentException)
            { log?.Invoke($"MCP host runtime copy not used ({e.Message}); starting the installed host"); }
        }
        return Verify(host, hashes, install, "the installation");
    }

    // #8717: the pointer hashes only a few files of the copy; the rest are trusted because a serving host hashed them all and holds every
    // one shared only for reading until its package changes. A running image does not hold its deps.json, so only that hold refuses
    // this writer; a file anyone can open for writing is not held, and the copy is not used. Nothing is written.
    static bool Held(string file)
    {
        try
        {
            using (new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
            return false;
        }
        catch (IOException e) when (e is not FileNotFoundException and not DirectoryNotFoundException && (e.HResult & 0xFFFF) == 32) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // A path no file can have (a NUL, say) fails the check like any other, so the caller falls back rather than errs (#8713 review).
    static string Full(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { throw new HostImageException("host pointer names an invalid path"); }
    }

    static bool Under(string root, string full) => full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, Comparison);

    static VerifiedHost Verify(string host, Dictionary<string, byte[]> hashes, string trusted, string where)
    {
        if (!Path.IsPathFullyQualified(host) || !Path.IsPathFullyQualified(trusted)) { throw new HostImageException("host pointer names a path that is not fully qualified"); }
        var comparison = Comparison;
        var root = Path.TrimEndingDirectorySeparator(Full(trusted));
        var full = Full(host);
        if (!Under(root, full) || !string.Equals(full, host, comparison))
        { throw new HostImageException($"host pointer names an image outside {where}"); }
        if (!string.Equals(Path.GetFileName(full), ExeName, comparison)) { throw new HostImageException("host pointer names something other than the host"); }
        if (!hashes.Keys.Any(k => string.Equals(k, ExeName, comparison))) { throw new HostImageException("host pointer records no hash for the host"); }
        var folder = Path.GetDirectoryName(full) ?? throw new HostImageException("host pointer names a root, not a file");
        var held = new List<FileStream>();
        try
        {
            foreach (var (name, expected) in hashes)
            {
                var file = Path.Combine(folder, name);
                NoLinks(root, file);
                var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                held.Add(stream);
                if (OperatingSystem.IsWindows() && !SameFile(stream.SafeFileHandle, root, file, comparison)) { throw new HostImageException($"host image does not resolve inside {where}"); }
                var actual = SHA256.HashData(stream);
                if (!CryptographicOperations.FixedTimeEquals(actual, expected)) { throw new HostImageException("host image does not match its recorded hash"); }
            }
            return new VerifiedHost(full, held);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            foreach (var file in held) { file.Dispose(); }
            throw new HostImageException("host image cannot be read");
        }
        catch
        {
            foreach (var file in held) { file.Dispose(); }
            throw;
        }
    }
    // Runtime: null when the pointer has no "runtime" entry; its Image null when that entry is malformed (only it is refused).
    static (string Host, Dictionary<string, byte[]> Hashes, RuntimeEntry? Runtime) Read(string pointer)
    {
        byte[] bytes;
        try
        {
            var info = new FileInfo(pointer);
            if (!info.Exists) { throw new HostImageException("no host pointer yet"); }
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) { throw new HostImageException("host pointer is a link"); }
            using var file = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > MaxPointer) { throw new HostImageException("host pointer is empty or too large"); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new HostImageException("host pointer cannot be read"); }
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var rootElement = document.RootElement;
            if (rootElement.ValueKind != JsonValueKind.Object
                || !rootElement.TryGetProperty("host", out var host) || host.ValueKind != JsonValueKind.String
                || !rootElement.TryGetProperty("sha256", out var map) || map.ValueKind != JsonValueKind.Object)
            { throw new HostImageException("host pointer is malformed"); }
            var hashes = Hashes(map);
            RuntimeEntry? runtime = null;
            if (rootElement.TryGetProperty("runtime", out var copy))
            {
                try
                {
                    if (copy.ValueKind != JsonValueKind.Object || !copy.TryGetProperty("host", out var copyHost) || copyHost.ValueKind != JsonValueKind.String
                        || !copy.TryGetProperty("sha256", out var copyMap) || copyMap.ValueKind != JsonValueKind.Object)
                    { throw new HostImageException("host pointer is malformed"); }
                    runtime = new((copyHost.GetString()!, Hashes(copyMap)));
                }
                catch (HostImageException) { runtime = new(null); }
            }
            return (host.GetString()!, hashes, runtime);
        }
        catch (JsonException) { throw new HostImageException("host pointer is malformed"); }
    }

    readonly record struct RuntimeEntry((string Host, Dictionary<string, byte[]> Hashes)? Image);

    static Dictionary<string, byte[]> Hashes(JsonElement map)
    {
        var hashes = new Dictionary<string, byte[]>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in map.EnumerateObject())
        {
            if (!FileName().IsMatch(entry.Name) || entry.Value.ValueKind != JsonValueKind.String || entry.Value.GetString() is not { Length: 64 } hex
                || !Hex().IsMatch(hex) || hashes.Count >= MaxFiles || !hashes.TryAdd(entry.Name, Convert.FromHexString(hex)))
            { throw new HostImageException("host pointer is malformed"); }
        }
        return hashes;
    }

    // Every folder below the trusted root (the installation, or the session runtime), and the file, is a plain entry: no link or junction steers the image elsewhere.
    static void NoLinks(string root, string file)
    {
        for (var path = file; path.Length > root.Length; path = Path.GetDirectoryName(path)!)
        {
            FileSystemInfo info = path == file ? new FileInfo(path) : new DirectoryInfo(path);
            if (info.Exists && (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            { throw new HostImageException("host image path goes through a link"); }
        }
    }

    // Windows: what the open handle really is must be the named file under what the installation root really is.
    static bool SameFile(SafeFileHandle handle, string root, string file, StringComparison comparison)
    {
        var finalFile = FinalPath(handle);
        using var rootHandle = CreateFileW(root, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (finalFile is null || rootHandle.IsInvalid || FinalPath(rootHandle) is not { } finalRoot) { return false; }
        return string.Equals(finalFile, Path.TrimEndingDirectorySeparator(finalRoot) + file[root.Length..], comparison);
    }

    static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = Marshal.AllocHGlobal(2 * 32768);
        try
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, 32768, 0);
            if (length is 0 or >= 32768) { return null; }
            var path = Marshal.PtrToStringUni(buffer, (int)length);
            return path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..] : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, IntPtr path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")]
    private static partial Regex FileName();

    [GeneratedRegex(@"\A[0-9a-fA-F]{64}\z")]
    private static partial Regex Hex();
}

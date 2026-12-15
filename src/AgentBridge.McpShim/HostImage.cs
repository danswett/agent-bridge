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
// its check until the child has started.
internal static partial class HostImage
{
    public static string ExeName => OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host";

    const int MaxPointer = 4096;
    const int MaxFiles = 8;

    public static VerifiedHost Open(string pointer, string install)
    {
        var (host, hashes) = Read(pointer);
        if (!Path.IsPathFullyQualified(host) || !Path.IsPathFullyQualified(install)) { throw new HostImageException("host pointer names a path that is not fully qualified"); }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(install));
        var full = Path.GetFullPath(host);
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, comparison) || !string.Equals(full, host, comparison))
        { throw new HostImageException("host pointer names an image outside the installation"); }
        if (!string.Equals(Path.GetFileName(full), ExeName, comparison)) { throw new HostImageException("host pointer names something other than the host"); }
        if (!hashes.Keys.Any(k => string.Equals(k, ExeName, comparison))) { throw new HostImageException("host pointer records no hash for the host"); }
        var folder = Path.GetDirectoryName(full)!;
        var held = new List<FileStream>();
        try
        {
            foreach (var (name, expected) in hashes)
            {
                var file = Path.Combine(folder, name);
                NoLinks(root, file);
                var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                held.Add(stream);
                if (OperatingSystem.IsWindows() && !SameFile(stream.SafeFileHandle, root, file, comparison)) { throw new HostImageException("host image does not resolve inside the installation"); }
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

    static (string Host, Dictionary<string, byte[]> Hashes) Read(string pointer)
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
            var hashes = new Dictionary<string, byte[]>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var entry in map.EnumerateObject())
            {
                if (!FileName().IsMatch(entry.Name) || entry.Value.ValueKind != JsonValueKind.String || entry.Value.GetString() is not { Length: 64 } hex
                    || !Hex().IsMatch(hex) || hashes.Count >= MaxFiles || !hashes.TryAdd(entry.Name, Convert.FromHexString(hex)))
                { throw new HostImageException("host pointer is malformed"); }
            }
            return (host.GetString()!, hashes);
        }
        catch (JsonException) { throw new HostImageException("host pointer is malformed"); }
    }

    // Every folder below the installation root, and the file, is a plain entry: no link or junction steers the image elsewhere.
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

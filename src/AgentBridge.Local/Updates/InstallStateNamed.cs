using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Local.Updates;

// For the host's caller check (#8405): whether a program's image really lies in one of the folders the installation
// names. Nothing in the product calls it yet.
public static partial class InstallStateFile
{
    // True only when all of this holds, and "no" with the reason otherwise (it never throws):
    //  - the image, with every link in its path resolved to where it finally leads, is a file below a named folder
    //    that itself resolves to exactly <root>\slots\<name>. Paths are compared whole segment by whole segment, so
    //    slots\1.2.3-abc-evil is not slots\1.2.3-abc, and in the file system's own case rule;
    //  - that folder's kept verification holds now (KeptVerification.Holds: every listed file there, with its length);
    //  - the image itself is, byte for byte, the file that was verified (KeptVerification.Matches: one file hashed).
    // The image is opened once, and that one open file answers both "where is it" (its final path, asked of the open
    // handle) and "what is in it" (its own bytes hashed): no second look by name can be steered to another file.
    // current\ has no kept verification, so a program in it is never accepted here, even while it is the only folder
    // named: the caller check keeps its own rule for the app beside the host.
    //
    // What this does NOT do: it does not ask who started the image. Whether the caller is an agent is the caller
    // check's own question (its ancestry), and a "yes" here is no answer to it.
    // Cost of one lookup: three small files read, one stat for each file of the folder, and one hash of the image.
    public static bool InNamedFolder(string root, string image, out string? why)
    {
        try
        {
            var named = Named(root, out why);
            if (named.Count == 0) { why ??= "no folder is named"; return false; }
            if (!Path.IsPathFullyQualified(image)) { why = "the image is not a full path"; return false; }
            // Taken away as text before any link is followed (on Unix), round/../x would be judged by a file it is not.
            if (image.Split(Separators).Any(part => part is "." or ".."))
            { why = "the image's path holds \".\" or \"..\", which is not followed through links"; return false; }
            if (Final(Path.GetFullPath(root)) is not { } realRoot) { why = "the installation's folder cannot be resolved"; return false; }
            using var file = Open(image);
            if (file is null || Final(file) is not { } real) { why = "the image cannot be resolved to a file"; return false; }
            foreach (var (folder, version) in named)
            {
                // Where the folder must be once resolved: a named folder that leads anywhere else names nothing.
                var expected = Path.Combine(realRoot, Path.GetRelativePath(Path.GetFullPath(root), folder));
                if (Final(folder) is not { } realFolder || !string.Equals(realFolder, expected, Case)) { why = "a named folder leads somewhere else"; continue; }
                if (real.Length <= expected.Length + 1 || real[expected.Length] != Path.DirectorySeparatorChar || !real.StartsWith(expected, Case)) { continue; }
                if (version is null) { why = "current\\ has no kept verification, so nothing in it is accepted here"; return false; }
                return KeptVerification.Holds(root, version, out why) && KeptVerification.Matches(root, version, real[(expected.Length + 1)..], file, out why);
            }
            why ??= "the image is in no named folder";
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException)
        {
            why = $"the image cannot be resolved ({e.GetType().Name})";
            return false;
        }
    }

    static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    static StringComparison Case => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    // The image opened for reading, following links to the file they finally lead to; null when it is no file that opens.
    // Elsewhere than Windows a FIFO opened for reading waits for a writer, so the open never waits (O_NONBLOCK) and a
    // file it cannot seek in (a FIFO, a socket, a terminal) is no image: refused before a byte of it is read.
    static FileStream? Open(string image)
    {
        try
        {
            if (OperatingSystem.IsWindows()) { return new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
            var handle = new SafeFileHandle(open(image, OperatingSystem.IsMacOS() ? 0x4 | 0x1000000 : 0x800 | 0x80000), ownsHandle: true);
            if (handle.IsInvalid) { handle.Dispose(); return null; }
            FileStream? stream = null;
            try { stream = new FileStream(handle, FileAccess.Read); }
            finally { if (stream is null) { handle.Dispose(); } }
            if (stream.CanSeek) { return stream; }
            stream.Dispose();
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // O_RDONLY | O_NONBLOCK | O_CLOEXEC, with each system's own values.
    [DllImport("libc", SetLastError = true)]
    static extern int open(string path, int flags);

    // Where the open file finally is, asked of the open file itself and never by name: the system's answer for the
    // handle on Windows, the process's own descriptor link on Linux, and the descriptor's vnode path on macOS
    // (proc_pidfdinfo, not fcntl(F_GETPATH): fcntl is variadic, and a variadic call's arguments are not where a P/Invoke
    // puts them on Apple silicon). Null, so nothing is accepted, when the system has no answer.
    internal static string? Final(FileStream file)
    {
        if (OperatingSystem.IsWindows()) { return FinalOf(file.SafeFileHandle); }
        var fd = (int)file.SafeFileHandle.DangerousGetHandle();
        if (OperatingSystem.IsLinux())
        {
            var target = new FileInfo($"/proc/self/fd/{fd}").LinkTarget;
            return target is not null && Path.IsPathFullyQualified(target) && !target.EndsWith(" (deleted)", StringComparison.Ordinal) ? target : null;
        }
        if (!OperatingSystem.IsMacOS()) { return null; }
        // struct vnode_fdinfowithpath: proc_fileinfo and vnode_info, then the path in its last MAXPATHLEN bytes.
        var info = new byte[VnodeFdInfoWithPathSize];
        if (proc_pidfdinfo(Environment.ProcessId, fd, ProcPidFdVnodePathInfo, info, info.Length) != info.Length) { return null; }
        var path = info.AsSpan(info.Length - MaxPathLength);
        var end = path.IndexOf((byte)0);
        var text = System.Text.Encoding.UTF8.GetString(end < 0 ? path : path[..end]);
        return Path.IsPathFullyQualified(text) ? Path.TrimEndingDirectorySeparator(text) : null;
    }

    const int ProcPidFdVnodePathInfo = 2, MaxPathLength = 1024, VnodeFdInfoWithPathSize = 1200;

    [DllImport("libc", SetLastError = true)]
    static extern int proc_pidfdinfo(int pid, int fd, int flavor, byte[] buffer, int size);

    static string? FinalOf(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        return length is > 0 and < 1024 ? Path.TrimEndingDirectorySeparator(new string(buffer, 0, (int)length)) : null;
    }

    // The path with every link in it followed to the end, or null when it does not resolve. On Windows the system's own
    // answer for an open handle (long names, the volume's real letter); elsewhere each segment is followed in turn.
    static string? Final(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics, 0);
            return handle.IsInvalid ? null : FinalOf(handle);
        }
        var full = Path.GetFullPath(path);
        for (var hops = 0; hops < 40; hops++)
        {
            var at = Path.GetPathRoot(full)!;
            var parts = full[at.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var followed = false;
            for (var i = 0; i < parts.Length && !followed; i++)
            {
                at = Path.Combine(at, parts[i]);
                var entry = new FileInfo(at);
                if (!entry.Exists && !Directory.Exists(at)) { return null; }
                if (entry.LinkTarget is null) { continue; }
                if (entry.ResolveLinkTarget(returnFinalTarget: true) is not { } target) { return null; }
                full = Path.GetFullPath(Path.Combine([target.FullName, .. parts[(i + 1)..]]));
                followed = true;
            }
            if (!followed) { return Path.TrimEndingDirectorySeparator(full); }
        }
        return null;
    }

    const uint BackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
}

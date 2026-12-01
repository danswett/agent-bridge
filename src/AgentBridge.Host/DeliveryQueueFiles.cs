using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host;

internal static class DeliveryQueueFiles
{
    const uint WriteThrough = 0x8, DeleteAccess = 0x10000, OpenExisting = 3;
    const uint DeleteOnClose = 0x04000000, OpenReparsePoint = 0x00200000;

    internal static void Publish(string source, string destination)
    {
        // Same-volume rename only: never replace an existing UUID or fall back to copy/delete.
        if (!MoveFileExW(Extended(source), Extended(destination), WriteThrough))
        { throw Failure("Queued payload write-through publication failed.", Marshal.GetLastPInvokeError()); }
    }

    internal static void RemoveStaging(string path)
    {
        // Exclusive DELETE access refuses a live writer; OPEN_REPARSE_POINT never deletes a link's target.
        using var handle = CreateFileW(Extended(path), DeleteAccess, 0, 0, OpenExisting, DeleteOnClose | OpenReparsePoint, 0);
        if (!handle.IsInvalid) { return; }
        var error = Marshal.GetLastPInvokeError();
        if (error is 2 or 3) { return; }
        throw Failure("Queued staging cleanup failed.", error);
    }

    static IOException Failure(string message, int error) => new(message, new Win32Exception(error));

    static string Extended(string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full :
            full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool MoveFileExW(string source, string destination, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint creation, uint flags, nint template);
}

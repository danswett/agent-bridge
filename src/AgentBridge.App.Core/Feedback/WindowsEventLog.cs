using System.Runtime.InteropServices;

namespace AgentBridge.App.Core.Feedback;

// Reads the Windows Application event log through wevtapi, newest first, as each entry's XML. Off Windows, or when the
// log cannot be queried, it returns null. Entries past EventLogReport.MaxEventChars are skipped.
public static class WindowsEventLog
{
    const int EvtQueryChannelPath = 0x1;
    const int EvtQueryReverseDirection = 0x200;
    const int EvtRenderEventXml = 1;
    const int ErrorInsufficientBuffer = 122;
    const int Batch = 16;
    const int NextTimeoutMs = 2000;

    public static IReadOnlyList<string>? Read(string query, int max, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || max <= 0) { return null; }
        IntPtr results;
        try { results = EvtQuery(IntPtr.Zero, "Application", query, EvtQueryChannelPath | EvtQueryReverseDirection); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
        if (results == IntPtr.Zero) { return null; }
        try
        {
            var found = new List<string>();
            var handles = new IntPtr[Batch];
            var buffer = new char[4096];
            while (found.Count < max)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // No more entries, a timeout or an error all end the read with what was found.
                if (!EvtNext(results, Math.Min(Batch, max - found.Count), handles, NextTimeoutMs, 0, out var returned) || returned <= 0) { break; }
                for (var i = 0; i < returned; i++)
                {
                    try { if (Render(handles[i], ref buffer) is { } xml) { found.Add(xml); } }
                    finally { EvtClose(handles[i]); }
                }
            }
            return found;
        }
        finally { EvtClose(results); }
    }

    static string? Render(IntPtr handle, ref char[] buffer)
    {
        if (EvtRender(IntPtr.Zero, handle, EvtRenderEventXml, buffer.Length * 2, buffer, out var used, out _)) { return Text(buffer, used); }
        if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer || used <= 0 || used / 2 > EventLogReport.MaxEventChars + 1) { return null; }
        buffer = new char[used / 2];
        return EvtRender(IntPtr.Zero, handle, EvtRenderEventXml, buffer.Length * 2, buffer, out used, out _) ? Text(buffer, used) : null;
    }

    // The rendered XML ends in a null character.
    static string Text(char[] buffer, int bytes) => new(buffer, 0, Math.Max(0, Math.Min(buffer.Length, bytes / 2) - 1));

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr EvtQuery(IntPtr session, string path, string query, int flags);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool EvtNext(IntPtr resultSet, int eventsSize, [Out] IntPtr[] events, int timeout, int flags, out int returned);

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool EvtRender(IntPtr context, IntPtr fragment, int flags, int bufferSize, [Out] char[] buffer, out int bufferUsed, out int propertyCount);

    [DllImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool EvtClose(IntPtr handle);
}

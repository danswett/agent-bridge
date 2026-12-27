using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Inbox.Launch;

// L1b of headless launch (inbox-contract f-u): the keeper's process lifetime, from the host's side. A keeper inherits nothing of the host:
// no handle, no stdio (it reaches the host over the local pipe), no window. It leaves any job the host is in, so ending the host does not
// end it; a job that refuses that leaves it where the host's console agents already are (the launcher's host job lets both go silently).
// It is known by pid and start time, so after a host restart the same keeper is found again and a reused pid never is. INERT until r-t.
[SupportedOSPlatform("windows")]
public static class KeeperProcesses
{
    const uint CreateNewProcessGroup = 0x200, CreateUnicodeEnvironment = 0x400, CreateBreakawayFromJob = 0x01000000, CreateNoWindow = 0x08000000;
    const uint ProcessTerminate = 0x0001, ProcessQueryLimitedInformation = 0x1000, Synchronize = 0x00100000, WaitTimeout = 0x102;
    const int AccessDenied = 5, InvalidParameter = 87;

    // environment: this process's environment with these over it; a null value removes the variable.
    public static KeeperHandle Start(string exe, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment, string workingDirectory)
    {
        var line = new StringBuilder(Quote(exe));
        foreach (var argument in arguments) { line.Append(' ').Append(Quote(argument)); }
        var block = Marshal.StringToHGlobalUni(EnvironmentBlock(environment));
        try
        {
            const uint flags = CreateNoWindow | CreateUnicodeEnvironment | CreateNewProcessGroup;
            var inJob = IsProcessInJob(GetCurrentProcess(), 0, out var inside) && inside;
            if (inJob)
            {
                var error = Create(exe, line, flags | CreateBreakawayFromJob, block, workingDirectory, out var away);
                if (error == 0) { return Track(away, brokeAway: true); }
                if (error != AccessDenied) { throw new Win32Exception(error); }
            }
            var failed = Create(exe, line, flags, block, workingDirectory, out var started);
            return failed == 0 ? Track(started, brokeAway: false) : throw new Win32Exception(failed);
        }
        finally { Marshal.FreeHGlobal(block); }
    }

    // Whether this keeper is proven gone (true), proven running (false), or cannot be told (null: not opened for another reason, or not read).
    // A headless resume (ruling A) is admitted only on true: a keeper this host cannot read is never taken for ended.
    public static bool? Exited(KeeperProcess keeper)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, (uint)keeper.Pid);
        if (process.IsInvalid) { return Marshal.GetLastPInvokeError() == InvalidParameter ? true : null; }
        return WaitForSingleObject(process, 0) switch
        {
            0 => true,
            WaitTimeout => StartedAt(process) is { } at ? at != keeper.StartedAt : null,
            _ => null,
        };
    }

    // The keeper a stored identity names, if that very process is still running; null when it has exited or its pid now names another.
    public static KeeperHandle? Open(KeeperProcess keeper)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation | ProcessTerminate | Synchronize, false, (uint)keeper.Pid);
        if (process.IsInvalid) { process.Dispose(); return null; }
        // Signalled means exited: an exit code of 259 (STILL_ACTIVE) is a real exit code too, so it proves nothing.
        if (WaitForSingleObject(process, 0) == WaitTimeout && StartedAt(process) == keeper.StartedAt)
        {
            return new KeeperHandle(process, keeper, brokeAway: false);
        }
        process.Dispose();
        return null;
    }

    // Whether a stored keeper still runs (#7791). Unlike Open, a keeper that cannot be read is not taken for one that is gone: Gone only on
    // proof (no such pid, an exited process, or a start time naming another incarnation); a refused open or an unread start time is Unknown.
    public static KeeperPresence Presence(KeeperProcess keeper)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, (uint)keeper.Pid);
        if (process.IsInvalid) { return Marshal.GetLastPInvokeError() == InvalidParameter ? KeeperPresence.Gone : KeeperPresence.Unknown; }
        return WaitForSingleObject(process, 0) switch
        {
            0 => KeeperPresence.Gone,
            WaitTimeout => StartedAt(process) is not { } at ? KeeperPresence.Unknown : at == keeper.StartedAt ? KeeperPresence.Alive : KeeperPresence.Gone,
            _ => KeeperPresence.Unknown,
        };
    }

    static int Create(string exe, StringBuilder line, uint flags, nint environment, string workingDirectory, out ProcessInformation started)
    {
        var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        var command = (line + "\0").ToCharArray();
        return CreateProcessW(exe, command, 0, 0, false, flags, environment, workingDirectory, ref info, out started) ? 0 : Marshal.GetLastPInvokeError();
    }

    static KeeperHandle Track(ProcessInformation started, bool brokeAway)
    {
        CloseHandle(started.Thread);
        var process = new SafeProcessHandle(started.Process, ownsHandle: true);
        // A keeper whose start time cannot be read could never be told from a reused pid, so it is not kept.
        if (StartedAt(process) is not { } at)
        {
            var error = Marshal.GetLastPInvokeError();
            TerminateProcess(process, 1);
            process.Dispose();
            throw new Win32Exception(error);
        }
        return new KeeperHandle(process, new KeeperProcess(started.ProcessId, at), brokeAway);
    }

    static DateTimeOffset? StartedAt(SafeProcessHandle process) =>
        GetProcessTimes(process, out var created, out _, out _, out _) ? DateTimeOffset.FromFileTime(created).ToUniversalTime() : null;

    // An argument as CommandLineToArgvW and the C runtime read it back.
    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) { return argument; }
        var quoted = new StringBuilder("\"");
        for (var i = 0; i < argument.Length; i++)
        {
            var slashes = 0;
            while (i < argument.Length && argument[i] == '\\') { slashes++; i++; }
            if (i == argument.Length) { quoted.Append('\\', slashes * 2); break; }
            if (argument[i] == '"') { quoted.Append('\\', slashes * 2 + 1).Append('"'); }
            else { quoted.Append('\\', slashes).Append(argument[i]); }
        }
        return quoted.Append('"').ToString();
    }

    // name=value strings sorted by name, each ended by a NUL, then one more, as CreateProcess takes them.
    static string EnvironmentBlock(IReadOnlyDictionary<string, string?> overrides)
    {
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) { all[(string)e.Key] = (string?)e.Value ?? ""; }
        foreach (var (name, value) in overrides)
        {
            if (value is null) { all.Remove(name); } else { all[name] = value; }
        }
        var block = new StringBuilder();
        foreach (var (name, value) in all) { block.Append(name).Append('=').Append(value).Append('\0'); }
        return block.Append('\0').ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Count;
        public nint Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateProcessW(string application, char[] commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, string workingDirectory, ref StartupInfo info,
        out ProcessInformation started);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll")]
    static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsProcessInJob(nint process, nint job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(nint handle);
}

public enum KeeperPresence { Alive, Gone, Unknown }

// A keeper process, held by a handle to that very process (never by pid alone), so a pid the OS reuses is never waited on or ended.
[SupportedOSPlatform("windows")]
public sealed class KeeperHandle : IDisposable
{
    readonly SafeProcessHandle process;

    internal KeeperHandle(SafeProcessHandle process, KeeperProcess keeper, bool brokeAway)
    {
        this.process = process;
        Process = keeper;
        BrokeAway = brokeAway;
    }

    public KeeperProcess Process { get; }

    // Whether the keeper was started out of a job the host is in. False for a host in no job, and for a keeper found again after a restart.
    public bool BrokeAway { get; }

    public bool HasExited => KeeperProcesses.WaitForSingleObject(process, 0) == 0;

    public async Task<int> WaitForExitAsync(CancellationToken ct = default)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wait = new ProcessWait { SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false) };
        var registered = ThreadPool.RegisterWaitForSingleObject(wait, (_, _) => exited.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            await exited.Task.WaitAsync(ct);
            return KeeperProcesses.GetExitCodeProcess(process, out var code) ? unchecked((int)code) : throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        finally { registered.Unregister(null); }
    }

    // Ends the keeper process itself, the last resort after a graceful shutdown; false when it could not (it may already have exited).
    public bool Terminate() => KeeperProcesses.TerminateProcess(process, 1);

    public void Dispose() => process.Dispose();

    // A wait handle on a process handle someone else owns. A ManualResetEvent would create an event of its own first, which setting
    // SafeWaitHandle leaves unclosed.
    sealed class ProcessWait : WaitHandle;
}

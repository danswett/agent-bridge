using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using AgentBridge.Host.Delivery.Windows;

namespace AgentBridge.Host.Delivery.Launch;

// What to start: the program, its arguments, and where; Environment is added to (or replaces
// what) the host's own environment the agent inherits. A null value removes a variable.
public sealed record StartSpec(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory, IReadOnlyDictionary<string, string?>? Environment = null);

// Each launch owns a conhost, never a window in the shared Windows Terminal process.
internal static class ConsoleStartup
{
    public const int UseShowWindow = 0x1;
    public const short Hide = 0;
    public const short ShowNormal = 1;

    public readonly record struct Shape(int Flags, short Show);

    public static Shape For(bool hidden) => new(UseShowWindow, hidden ? Hide : ShowNormal);

    internal sealed record Plan((string Application, string CommandLine) Console, string Application, string CommandLine, bool Hidden, SessionJobCaps? Caps);

    public static Plan? Command(StartSpec spec, string pipe, bool hidden, out string? problem, SessionJobCaps? caps = null)
    {
        var client = WindowsCommandLine.For(spec.Executable, spec.Arguments, out problem);
        if (client is null) { return null; }
        var conhost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe");
        var helper = caps is null ? Path.Combine(AppContext.BaseDirectory, "agent-bridge-host.exe") : SessionConsoleImage.Executable;
        var console = WindowsCommandLine.For(conhost, ["-ForceNoHandoff", "--", helper, "--session-console", pipe], out problem);
        return console is { } line ? new(line, client.Value.Application, client.Value.CommandLine, hidden, caps) : null;
    }
}

// A started process, by id and start time (which tells it from a later one given the same id),
// or why nothing started.
public sealed record Started(int ProcessId, DateTimeOffset StartedAt);

// Starts an agent in a console window of its own on the person's desktop. The real one is
// WindowsAgentStarter; tests use a fake, so no test ever starts an agent.
public interface IAgentStarter
{
    // Null when this host can start agents here now; otherwise why it cannot.
    string? Unavailable();

    // The command line it would run, for the length check and the log; null with a problem.
    string? CommandLine(StartSpec spec, out string? problem);

    Started Start(StartSpec spec);

    // Whether the process started is still the one running under its id.
    bool Running(Started started);

    // Whether a process is the one started or runs under it (an npm shim's cmd.exe starts node,
    // which may start the agent's own binary); null when that cannot be told, as when the
    // process started has gone.
    bool? Owns(Started started, int processId) => null;
}

// A dedicated conhost bypasses default-terminal delegation, which otherwise puts every window
// in one Windows Terminal process (#5047). Its console bootstrap starts the real client
// in that console, preserving cmd.exe's raw quoting and returning the client's PID, not conhost's.
// The session launcher hides the window; sign-in windows remain visible.
//
// The agent inherits this process's token, desktop and environment, so this host must itself
// run as the user, unelevated, on the interactive desktop. Started from Explorer, a shortcut
// or a logon task it is; started elevated, as a service or over SSH it is not, and then it
// starts nothing (Unavailable) rather than putting an administrator's agent, or one nobody
// can see, on the machine.
[SupportedOSPlatform("windows")]
public sealed class WindowsAgentStarter(bool hidden = false, SessionJobCaps? caps = null) : IAgentStarter
{
    public string? Unavailable()
    {
        var level = TargetGuard.IntegrityLevel(Environment.ProcessId);
        if (level < 0) { return "the host cannot check whether it runs as administrator, so it does not start sessions"; }
        if (level >= 0x3000) { return "the host is running as administrator, and a session it started would be too; start the host unelevated (from Explorer or a shortcut) to launch sessions"; }
        if (!Environment.UserInteractive || !ProcessIdToSessionId((uint)Environment.ProcessId, out var session) || session == 0)
        {
            return "the host is not running on your desktop (a service or a remote shell), so a session it started could not be seen; start the host from your desktop to launch sessions";
        }
        if (WindowStation() is not "WinSta0") { return "the host is not running on the interactive desktop, so a session it started could not be seen; start the host from your desktop to launch sessions"; }
        return null;
    }

    public string? CommandLine(StartSpec spec, out string? problem) => ConsoleStartup.Command(spec, SessionConsole.PreflightPipe, hidden, out problem, caps)?.Console.CommandLine;

    public Started Start(StartSpec spec)
    {
        if (caps is not null) { SessionConsoleImage.Prepare(); }
        using var pipe = SessionConsole.Server(out var name);
        var plan = ConsoleStartup.Command(spec, name, hidden, out var problem, caps) ?? throw new InvalidOperationException(problem);
        var line = plan.Console;
        var shape = ConsoleStartup.For(hidden);
        var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = shape.Flags, ShowWindow = shape.Show };
        var command = new StringBuilder(line.CommandLine, line.CommandLine.Length + 1);
        var environment = spec.Environment is { Count: > 0 } extra ? Marshal.StringToHGlobalUni(EnvironmentBlock(extra)) : 0;
        try
        {
            if (!CreateProcessW(line.Application, command, 0, 0, false, DetachedProcess | CreateUnicodeEnvironment, environment, spec.WorkingDirectory, ref info, out var started))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            try { return SessionConsole.Exchange(pipe, plan); }
            catch { TerminateProcess(started.Process, 1); throw; }
            finally { CloseHandle(started.Thread); CloseHandle(started.Process); }
        }
        finally { if (environment != 0) { Marshal.FreeHGlobal(environment); } }
    }

    public static int RunConsoleClient(string pipe)
    {
        SessionJob? job = null;
        ProcessInformation client = default;
        ConsoleCancelEventHandler keepAlive = (_, e) => e.Cancel = true;
        Console.CancelKeyPress += keepAlive;
        try
        {
            var result = SessionConsole.Run(pipe, (application, commandLine, hidden, limits) =>
            {
                var shape = ConsoleStartup.For(hidden);
                var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = shape.Flags, ShowWindow = shape.Show };
                ShowWindow(GetConsoleWindow(), shape.Show);
                if (!SetConsoleTitleW(application)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
                if (limits is not null) { job = new SessionJob(limits); }
                var extended = new StartupInfoEx { Startup = info, Attributes = job?.Attributes ?? 0 };
                extended.Startup.Size = Marshal.SizeOf<StartupInfoEx>();
                var command = new StringBuilder(commandLine);
                var created = job is null
                    ? CreateProcessW(application, command, 0, 0, false, CreateUnicodeEnvironment, 0, null, ref info, out client)
                    : CreateProcessW(application, command, 0, 0, false, CreateUnicodeEnvironment | 0x80000, 0, null, ref extended, out client);
                if (!created) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
                return Finish(client);
            });
            if (result == 0 && job is not null) { SessionConsole.WaitForSession(job.ActiveProcesses, () => Thread.Sleep(250)); }
            return result;
        }
        catch (Win32Exception) { Console.Error.WriteLine("session console could not wait for its job"); return 1; }
        finally
        {
            if (client.Thread != 0) { CloseHandle(client.Thread); CloseHandle(client.Process); }
            job?.Dispose();
            Console.CancelKeyPress -= keepAlive;
        }
    }

    // This process's environment with extra over it, as CreateProcess takes one: name=value
    // strings sorted by name, each ended by a NUL, then one more.
    internal static string EnvironmentBlock(IReadOnlyDictionary<string, string?> extra)
    {
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in System.Environment.GetEnvironmentVariables()) { all[(string)e.Key] = (string?)e.Value ?? ""; }
        foreach (var (name, value) in extra)
        {
            if (value is null) { all.Remove(name); }
            else { all[name] = value; }
        }
        var block = new StringBuilder();
        foreach (var (name, value) in all) { block.Append(name).Append('=').Append(value).Append('\0'); }
        return block.Append('\0').ToString();
    }

    static Started Finish(ProcessInformation process)
    {
        var startedAt = GetProcessTimes(process.Process, out var created, out _, out _, out _)
            ? DateTimeOffset.FromFileTime(created)
            : DateTimeOffset.UtcNow;
        return new Started(process.ProcessId, startedAt.ToUniversalTime());
    }

    public bool Running(Started started)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)started.ProcessId);
        if (process == 0) { return false; }
        try
        {
            if (!GetExitCodeProcess(process, out var code) || code != StillActive) { return false; }
            // A recycled id is another process: only the one started at that moment counts.
            return !GetProcessTimes(process, out var created, out _, out _, out _)
                || Math.Abs((DateTimeOffset.FromFileTime(created).ToUniversalTime() - started.StartedAt).TotalMilliseconds) < 1000;
        }
        finally { CloseHandle(process); }
    }

    public bool? Owns(Started started, int processId)
    {
        if (!Running(started)) { return null; }
        var parents = Parents();
        if (parents is null) { return null; }
        var current = processId;
        var created = CreatedAt(current);
        for (var depth = 0; depth < 16; depth++)
        {
            if (current == started.ProcessId) { return true; }
            if (!parents.TryGetValue(current, out var parent) || parent == 0 || parent == current) { return false; }
            // An id recycled since: a parent cannot have started after its child.
            var parentCreated = CreatedAt(parent);
            if (created is { } c && parentCreated is { } pc && pc > c) { return false; }
            (current, created) = (parent, parentCreated);
        }
        return false;
    }

    // Every process's parent, from one snapshot.
    static Dictionary<int, int>? Parents()
    {
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == -1) { return null; }
        try
        {
            var map = new Dictionary<int, int>();
            var entry = new ProcessEntry32 { Size = Marshal.SizeOf<ProcessEntry32>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            {
                map[(int)entry.ProcessId] = (int)entry.ParentProcessId;
            }
            return map;
        }
        finally { CloseHandle(snapshot); }
    }

    static DateTimeOffset? CreatedAt(int processId)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == 0) { return null; }
        try { return GetProcessTimes(process, out var created, out _, out _, out _) ? DateTimeOffset.FromFileTime(created).ToUniversalTime() : null; }
        finally { CloseHandle(process); }
    }

    static string? WindowStation()
    {
        var station = GetProcessWindowStation();
        if (station == 0) { return null; }
        var buffer = new char[256];
        return GetUserObjectInformationW(station, UoiName, buffer, buffer.Length * 2, out var needed) ? new string(buffer, 0, Math.Max(0, needed / 2 - 1)) : null;
    }

    const uint DetachedProcess = 0x8;
    const uint CreateUnicodeEnvironment = 0x400;
    const int UoiName = 2;
    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint StillActive = 259;
    const uint Th32csSnapProcess = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry32
    {
        public int Size;
        public uint Usage, ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32FirstW(nint snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32NextW(nint snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeProcess(nint process, out uint exitCode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public nint Reserved2Ptr, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx { public StartupInfo Startup; public nint Attributes; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string? application, StringBuilder commandLine, nint processAttributes, nint threadAttributes, bool inheritHandles,
        uint flags, nint environment, string? currentDirectory, ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string? application, StringBuilder commandLine, nint processAttributes, nint threadAttributes, bool inheritHandles,
        uint flags, nint environment, string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetConsoleTitleW(string title);

    [DllImport("kernel32.dll")]
    static extern nint GetConsoleWindow();

    [DllImport("user32.dll")]
    static extern bool ShowWindow(nint window, int show);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("user32.dll", SetLastError = true)]
    static extern nint GetProcessWindowStation();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetUserObjectInformationW(nint handle, int index, [Out] char[] info, int length, out int needed);
}

// macOS and Linux, until sessions can be started there (tmux, as agent-ha-bridge does).
public sealed class UnsupportedPlatformStarter : IAgentStarter
{
    public string? Unavailable() => "launching sessions is not supported on this platform yet";

    public string? CommandLine(StartSpec spec, out string? problem)
    {
        problem = Unavailable();
        return null;
    }

    public Started Start(StartSpec spec) => throw new PlatformNotSupportedException(Unavailable());

    public bool Running(Started started) => false;
}

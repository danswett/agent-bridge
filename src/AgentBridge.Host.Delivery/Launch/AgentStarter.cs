using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using AgentBridge.Host.Delivery.Windows;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host.Delivery.Launch;

// What to start: the program, its arguments, and where; Environment is added to (or replaces
// what) the host's own environment the agent inherits. A null value removes a variable.
public sealed record StartSpec(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory, IReadOnlyDictionary<string, string?>? Environment = null, bool CaptureExit = false);

internal sealed class SessionConsoleUnavailableException(Exception inner) : IOException($"session console runtime is unavailable ({inner.GetType().Name})", inner);

internal static class ConsoleStartup
{
    public const int UseShowWindow = 0x1;
    public const short Hide = 0;
    public const short ShowNormal = 1;

    public readonly record struct Shape(int Flags, short Show);

    public static Shape For(bool hidden) => new(UseShowWindow, hidden ? Hide : ShowNormal);

    public static ConsoleGeometry Size(short largestColumns, short largestRows, short columns, short rows)
    {
        var width = (short)Math.Min(160, (int)largestColumns);
        var height = (short)Math.Min(50, (int)largestRows);
        return new(Math.Max(columns, width), Math.Max(rows, height), 0, 0, (short)(width - 1), (short)(height - 1));
    }

    internal static string ExitOutput(int columns, int lastRow, Func<int, int, string?> read)
    {
        var output = read(0, (lastRow + 1) * columns);
        // Ambiguous wrap padding must not split a credential before redaction.
        return output is null ? "console output unavailable" : string.Concat(Enumerable.Range(0, output.Length / columns)
            .Select(row => output.Substring(row * columns, columns).TrimEnd())
            .Select(row => row.Length > 0 && row.Length >= columns - 1 ? row + "\u2028" : row + (row.Length == 0 ? "\u2029\u2029" : "\u2029")));
    }

    internal sealed record Plan((string Application, string CommandLine) Console, string Application, string CommandLine, bool Hidden, SessionJobCaps? Caps);

    internal static T Runtime<T>(Func<T> prepare)
    {
        try { return prepare(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        { throw new SessionConsoleUnavailableException(e); }
    }

    public static Plan? Command(StartSpec spec, string pipe, bool hidden, out string? problem, SessionJobCaps? caps = null, Func<string>? runtime = null)
    {
        var client = WindowsCommandLine.For(spec.Executable, spec.Arguments, out problem);
        if (client is null) { return null; }
        var conhost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe");
        var helper = caps is null ? Path.Combine(AppContext.BaseDirectory, "agent-bridge-host.exe") : Runtime(runtime ?? (() => SessionConsoleImage.Executable));
        var console = WindowsCommandLine.For(conhost, ["-ForceNoHandoff", "--", helper, "--session-console", pipe], out problem);
        return console is { } line ? new(line, client.Value.Application, client.Value.CommandLine, hidden, caps) : null;
    }

    internal static Plan? PreparedCommand(StartSpec spec, string pipe, bool hidden, out string? problem,
        SessionJobCaps? caps, SessionConsoleImage.Prepared? image) =>
        Command(spec, pipe, hidden, out problem, caps, image is null ? null : () => image.Executable);
}

// A started process, by id and start time (which tells it from a later one given the same id),
// or why nothing started.
public sealed record Started(int ProcessId, DateTimeOffset StartedAt);

// Starts an agent in a console window of its own on the person's desktop. The real one is
// WindowsAgentStarter; tests use a fake, so no test ever starts an agent.
public interface IAgentStarter
{
    Task<(int? Code, string Output)> ExitAsync(Started started) => Task.FromResult<(int?, string)>((null, ""));
    void ReleaseDiagnostics(Started started) { }
    // Null when this host can start agents here now; otherwise why it cannot.
    string? Unavailable();

    // The command line it would run, for the length check and the log; null with a problem.
    string? CommandLine(StartSpec spec, out string? problem);

    Started Start(StartSpec spec);

    // Discovery waits only from client creation through register, never for asynchronous setup.
    Task<Started> StartAsync(StartSpec spec, Action<Started> register, SemaphoreSlim? creation = null)
    {
        creation?.Wait();
        try
        {
            var started = Start(spec);
            register(started);
            return Task.FromResult(started);
        }
        finally { creation?.Release(); }
    }

    // Whether the process started is still the one running under its id.
    bool Running(Started started);

    // Whether a process is the one started or runs under it (an npm shim's cmd.exe starts node,
    // which may start the agent's own binary); null when that cannot be told, as when the
    // process started has gone.
    bool? Owns(Started started, int processId) => null;
}

// The agent inherits this process's token, desktop and environment, so this host must itself
// run as the user, unelevated, on the interactive desktop. Started from Explorer, a shortcut
// or a logon task it is; started elevated, as a service or over SSH it is not, and then it
// starts nothing (Unavailable) rather than putting an administrator's agent, or one nobody
// can see, on the machine.
[SupportedOSPlatform("windows")]
public sealed class WindowsAgentStarter(bool hidden = false, SessionJobCaps? caps = null) : IAgentStarter
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<Started, (System.IO.Pipes.NamedPipeServerStream Pipe, Task<(int?, string)> Exit)> captures = new();
    public async Task<(int? Code, string Output)> ExitAsync(Started started)
    {
        if (!captures.TryGetValue(started, out var capture)) { return (null, "diagnostics unavailable"); }
        try { return await capture.Exit.WaitAsync(TimeSpan.FromSeconds(1)); } catch (TimeoutException) { return (null, "console diagnostics timed out"); }
    }
    public void ReleaseDiagnostics(Started started) { if (captures.TryRemove(started, out var capture)) { capture.Pipe.Dispose(); } }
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

    public string? CommandLine(StartSpec spec, out string? problem) => ConsoleStartup.Command(spec, "AgentBridge.SessionConsole.00000000000000000000000000000000", hidden, out problem, caps)?.Console.CommandLine;

    public Started Start(StartSpec spec) => StartAsync(spec, _ => { }).GetAwaiter().GetResult();

    public async Task<Started> StartAsync(StartSpec spec, Action<Started> register, SemaphoreSlim? creation = null)
    {
        using var image = caps is null ? null : ConsoleStartup.Runtime(SessionConsoleImage.Prepare);
        var pipe = SessionConsole.Server(out var name);
        var retained = false;
        nint environment = 0;
        try
        {
            var plan = ConsoleStartup.PreparedCommand(spec, name, hidden, out var problem, caps, image) ?? throw new InvalidOperationException(problem);
            var line = plan.Console;
            var shape = ConsoleStartup.For(hidden);
            var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = shape.Flags, ShowWindow = shape.Show };
            var command = new StringBuilder(line.CommandLine, line.CommandLine.Length + 1);
            environment = spec.Environment is { Count: > 0 } extra ? Marshal.StringToHGlobalUni(EnvironmentBlock(extra)) : 0;
            if (!CreateProcessW(line.Application, command, 0, 0, false, DetachedProcess | CreateUnicodeEnvironment, environment, spec.WorkingDirectory, ref info, out var started))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            using var exited = new CancellationTokenSource();
            using var process = new ProcessWait(started.Process);
            var wait = ThreadPool.RegisterWaitForSingleObject(process, (_, _) => exited.Cancel(), null, Timeout.Infinite, true);
            try { var client = await SessionConsole.ExchangeAsync(pipe, plan, register, exited.Token, creation, spec.CaptureExit); if (spec.CaptureExit) { captures[client] = (pipe, SessionConsole.ReadExitAsync(pipe)); retained = true; } return client; }
            catch { TerminateProcess(started.Process, 1); throw; }
            finally { using var completed = new ManualResetEvent(false); if (wait.Unregister(completed)) { completed.WaitOne(); } CloseHandle(started.Thread); CloseHandle(started.Process); }
        }
        finally { if (!retained) { pipe.Dispose(); } if (environment != 0) { Marshal.FreeHGlobal(environment); } }
    }

    public static int RunConsoleClient(string pipe)
    {
        Console.CancelKeyPress += SessionConsole.KeepAlive;
        SessionJob? job = null;
        ProcessInformation child = default;
        var resumed = false;
        try
        {
            var result = SessionConsole.Run(pipe, client =>
            {
                var shape = ConsoleStartup.For(client.Hidden);
                var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = shape.Flags, ShowWindow = shape.Show };
                ShowWindow(GetConsoleWindow(), shape.Show);
                SizeConsole();
                if (!SetConsoleTitleW(client.Application)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
                if (client.Caps is not null) { job = new SessionJob(client.Caps); }
                var extended = new StartupInfoEx { Startup = info, Attributes = job?.Attributes ?? 0 };
                extended.Startup.Size = Marshal.SizeOf<StartupInfoEx>();
                var command = new StringBuilder(client.CommandLine);
                var created = job is null
                    ? CreateProcessW(client.Application, command, 0, 0, false, CreateUnicodeEnvironment | 4, 0, null, ref info, out child)
                    : CreateProcessW(client.Application, command, 0, 0, false, CreateUnicodeEnvironment | 4 | 0x80000, 0, null, ref extended, out child);
                if (!created) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
                return Finish(child);
            }, () =>
            {
                if (ResumeThread(child.Thread) == uint.MaxValue) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
                resumed = true;
            }, diagnostics: async ct =>
            {
                using var process = new ProcessWait(child.Process);
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var wait = ThreadPool.RegisterWaitForSingleObject(process, (_, _) => finished.TrySetResult(), null, Timeout.Infinite, true);
                using var cancel = ct.Register(() => finished.TrySetCanceled(ct));
                try { await finished.Task; } finally { wait.Unregister(null); }
                if (!GetExitCodeProcess(child.Process, out var code)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
                return ((int?)unchecked((int)code), ReadExitOutput());
            });
            if (result == 0 && job is not null) { SessionConsole.WaitForSession(job.ActiveProcesses, () => Thread.Sleep(250)); }
            return result;
        }
        catch (Win32Exception) { Console.Error.WriteLine("session console could not wait for its job"); return 1; }
        finally
        {
            if (child.Process != 0)
            {
                if (!resumed) { TerminateProcess(child.Process, 1); }
                CloseHandle(child.Thread); CloseHandle(child.Process);
            }
            job?.Dispose();
            Console.CancelKeyPress -= SessionConsole.KeepAlive;
        }
    }

    static string ReadExitOutput()
    {
        using var screen = CreateFileW("CONOUT$", 0x80000000, 3, 0, 3, 0, 0);
        if (screen.IsInvalid || !GetConsoleScreenBufferInfo(screen, out var info)) { return "console output unavailable"; }
        return ConsoleStartup.ExitOutput(info.Size.X, info.Cursor.Y, (first, count) =>
        {
            var text = new StringBuilder(count + 1);
            return ReadConsoleOutputCharacterW(screen, text, count, new Coord { X = 0, Y = (short)(first / info.Size.X) }, out var read)
                ? text.ToString(0, (int)read) : null;
        });
    }

    static void SizeConsole()
    {
        using var screen = CreateFileW("CONOUT$", 0xC0000000, 3, 0, 3, 0, 0);
        if (!ConsoleSizeResult(!screen.IsInvalid, "open output")) { return; }
        if (!ConsoleSizeResult(GetConsoleScreenBufferInfo(screen, out var before), "read buffer")) { return; }
        var largest = GetLargestConsoleWindowSize(screen);
        if (largest.X <= 0 || largest.Y <= 0)
        {
            Console.Error.WriteLine("session console sizing failed: largest window size is unavailable");
            return;
        }
        var target = ConsoleStartup.Size(largest.X, largest.Y, before.Size.X, before.Size.Y);
        // Preserve larger buffers, so only the window can shrink; buffer growth always goes first.
        if ((target.Columns != before.Size.X || target.Rows != before.Size.Y)
            && !ConsoleSizeResult(SetConsoleScreenBufferSize(screen, new Coord { X = target.Columns, Y = target.Rows }), "grow buffer")) { return; }
        var window = new SmallRect { Left = target.Left, Top = target.Top, Right = target.Right, Bottom = target.Bottom };
        ConsoleSizeResult(SetConsoleWindowInfo(screen, true, ref window), "set window");
    }

    static bool ConsoleSizeResult(bool success, string operation)
    {
        if (!success) { Console.Error.WriteLine($"session console sizing failed: {operation}, Win32 {Marshal.GetLastWin32Error()}"); }
        return success;
    }

    sealed class ProcessWait : WaitHandle
    {
        public ProcessWait(nint process) => SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(process, false);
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
        if (!GetProcessTimes(process.Process, out var created, out _, out _, out _)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        return new Started(process.ProcessId, DateTimeOffset.FromFileTime(created).ToUniversalTime());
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

    [StructLayout(LayoutKind.Sequential)]
    struct Coord { public short X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct SmallRect { public short Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct ScreenBufferInfo
    {
        public Coord Size, Cursor;
        public ushort Attributes;
        public SmallRect Window;
        public Coord MaximumWindowSize;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetConsoleScreenBufferInfo(SafeFileHandle output, out ScreenBufferInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ReadConsoleOutputCharacterW(SafeFileHandle output, StringBuilder text, int length, Coord start, out uint read);

    [DllImport("kernel32.dll")]
    static extern Coord GetLargestConsoleWindowSize(SafeFileHandle output);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleScreenBufferSize(SafeFileHandle output, Coord size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleWindowInfo(SafeFileHandle output, bool absolute, ref SmallRect rectangle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string? application, StringBuilder commandLine, nint processAttributes, nint threadAttributes, bool inheritHandles,
        uint flags, nint environment, string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint ResumeThread(nint thread);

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

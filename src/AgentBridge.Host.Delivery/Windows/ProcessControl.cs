using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host.Delivery.Windows;

// Opens a session's process for ending it, and holds it open while it is ended. A held
// handle is what makes ending safe against pid reuse: Windows does not give the id to a new
// process while a handle to the old one is open, so everything done through it reaches the
// process whose start time was checked, whatever happens to the id meanwhile.
//
// Refuses what agent-ha-bridge would not end and Windows might: an elevated session (the host
// does not act on an administrator's process from a phone, even when it could), another
// user's, the host itself, and anything whose start time or owner cannot be read.
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessControl : IProcessControl
{
    public HeldOpen Open(int processId, DateTimeOffset startedAt)
        => OpenCore(processId, startedAt);

    static HeldOpen OpenCore(int processId, DateTimeOffset? startedAt)
    {
        if (processId <= 0) { return HeldOpen.Refused("the session's process is not known; end it at the machine"); }
        if (processId == Environment.ProcessId) { return HeldOpen.Refused("the session's process is this host; end it at the machine"); }
        var handle = OpenProcess(Synchronize | ProcessTerminate | ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            // ERROR_INVALID_PARAMETER: no process has that id any more.
            if (error == 87) { return HeldOpen.Exited(); }
            return HeldOpen.Refused(error == 5
                ? "Windows does not let the host end this session (it runs as administrator or as another user); end it at the machine"
                : $"the host could not open the session's process (error {error}); end it at the machine");
        }
        try
        {
            if (WaitForSingleObject(handle, 0) == WaitObject0) { handle.Dispose(); return HeldOpen.Exited(); }
            if (!GetProcessTimes(handle, out var created, out _, out _, out _))
            {
                handle.Dispose();
                return HeldOpen.Refused("the host could not read when the session's process started, so it cannot tell it from another; end it at the machine");
            }
            // The inspector read the same creation time through Process.StartTime; anything
            // more than rounding apart is another process that has taken the id.
            if (startedAt is { } expected && Math.Abs((DateTimeOffset.FromFileTime(created).UtcTicks - expected.UtcTicks)) > TimeSpan.TicksPerMillisecond)
            {
                handle.Dispose();
                return HeldOpen.Exited();
            }
            var level = TargetGuard.IntegrityLevel(processId);
            if (level < 0) { handle.Dispose(); return HeldOpen.Refused("the host could not check whether the session runs as administrator; end it at the machine"); }
            if (level >= 0x3000) { handle.Dispose(); return HeldOpen.Refused("the session runs as administrator, and the host does not end elevated sessions; end it at the machine"); }
            var owner = Owner(handle);
            var me = WindowsIdentity.GetCurrent().User;
            if (owner is null || me is null) { handle.Dispose(); return HeldOpen.Refused("the host could not read who runs the session; end it at the machine"); }
            if (owner != me) { handle.Dispose(); return HeldOpen.Refused("the session runs as another user; end it at the machine"); }
            return HeldOpen.Of(new Held(handle, processId, DateTimeOffset.FromFileTime(created)));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    static SecurityIdentifier? Owner(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token)) { return null; }
        var buffer = IntPtr.Zero;
        try
        {
            GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out var length);
            if (length <= 0) { return null; }
            buffer = Marshal.AllocHGlobal(length);
            if (!GetTokenInformation(token, TokenUser, buffer, length, out _)) { return null; }
            // TOKEN_USER starts with a SID_AND_ATTRIBUTES, whose first member is the SID.
            return new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
        }
        finally
        {
            if (buffer != IntPtr.Zero) { Marshal.FreeHGlobal(buffer); }
            token.Dispose();
        }
    }

    sealed class Held(SafeProcessHandle handle, int id, DateTimeOffset created) : IHeldProcess
    {
        readonly List<Held> children = [];
        DateTimeOffset Created => created;
        public int Id => id;

        public async Task<bool> WaitForExitAsync(TimeSpan timeout)
        {
            var started = Environment.TickCount64;
            while (true)
            {
                if (WaitForSingleObject(handle, 0) == WaitObject0
                    && children.All(child => WaitForSingleObject(child.Handle, 0) == WaitObject0)) { return true; }
                if (Environment.TickCount64 - started >= timeout.TotalMilliseconds) { return false; }
                await Task.Delay(100);
            }
        }

        public string? Terminate()
        {
            if (TerminateProcess(handle, EndedExitCode)) { return null; }
            var error = Marshal.GetLastWin32Error();
            // ERROR_ACCESS_DENIED is also what terminating a process that is already exiting
            // returns; the wait that follows tells the two apart.
            return $"the host could not terminate the session's process ({new Win32Exception(error).Message})";
        }

        SafeProcessHandle Handle => handle;
        public ProcessTreeTermination TerminateTree(Func<bool> authorized)
        {
            try
            {
                var parents = Parents();
                var tree = new List<Held> { this };
                for (var index = 0; index < tree.Count; index++)
                {
                    var parent = tree[index];
                    foreach (var childId in parents.Where(p => p.Value == parent.Id).Select(p => p.Key))
                    {
                        if (tree.Count >= 1024 || tree.Any(p => p.Id == childId)) { return new(false, "the process tree exceeds its safe bound"); }
                        var opened = OpenCore(childId, null);
                        if (opened.Refusal is { } refusal) { return new(false, refusal); }
                        if (opened.Process is not Held child)
                        {
                            if (parents.ContainsValue(childId)) { return new(false, "a process exited before its descendants could be bound"); }
                            continue;
                        }
                        // Snapshot parent ids can outlive their processes; never reach a recycled id.
                        if (child.Created < parent.Created) { child.Dispose(); continue; }
                        children.Add(child);
                        if (AgentBridge.Hooks.Ancestry.ParentOf(childId) != parent.Id) { return new(false, "the process tree changed while opening it"); }
                        tree.Add(child);
                    }
                }
                // Every member is held and has passed the root's owner/elevation checks before any act.
                if (!authorized()) { return new(false, "process-tree termination is no longer authorized"); }
                string? failure = null;
                foreach (var process in tree) { failure = process.Terminate() ?? failure; }
                return new(true, failure);
            }
            catch (Win32Exception) { return new(false, "the host could not read the process tree"); }
        }

        public void Dispose() { foreach (var child in children) { child.Dispose(); } handle.Dispose(); }
    }

    static Dictionary<int, int> Parents()
    {
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == -1) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        try
        {
            var parents = new Dictionary<int, int>();
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            { parents[(int)entry.ProcessId] = (int)entry.ParentProcessId; }
            if (Marshal.GetLastWin32Error() != 18) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            return parents;
        }
        finally { CloseHandle(snapshot); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry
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
    static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);

    // 0, not 1: Windows Terminal's default closeOnExit ("graceful") closes a tab only when its
    // process exited with 0, so a session the person ended with End session left a dead window
    // behind each time (#1509). A launcher shim (cmd.exe) passes the agent's exit code on.
    internal const uint EndedExitCode = 0;

    const int Synchronize = 0x00100000;
    const int ProcessTerminate = 0x0001;
    const int ProcessQueryLimitedInformation = 0x1000;
    const uint TokenQuery = 0x0008;
    const int TokenUser = 1;
    const uint WaitObject0 = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(int access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, IntPtr information, int length, out int returned);
}

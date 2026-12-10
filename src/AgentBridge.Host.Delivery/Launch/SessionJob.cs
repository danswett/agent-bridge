using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host.Delivery.Launch;

public sealed record SessionJobCaps(int CpuPercent = 0, int MemoryMiB = 0);

// Held outside the package until the job empties, including launcher handoffs. No inherited
// handle or breakaway: closing the console also ends detached descendants.
[SupportedOSPlatform("windows")]
internal sealed class SessionJob : IStartupTree
{
    readonly SafeFileHandle handle;
    readonly SafeFileHandle? root;
    readonly Action? exited;
    public Started Identity { get; } = new(0, default);
    nint storage;
    readonly bool initialized;
    public nint Attributes => storage;

    public SessionJob(SessionJobCaps caps, string? name = null)
    {
        handle = CreateJobObjectW(0, name);
        try
        {
            if (handle.IsInvalid) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            if (name is not null && Marshal.GetLastWin32Error() == 183) { throw new IOException("startup job already exists"); }
            var limits = LimitsFor(caps);
            if (!SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf<Limits>())) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            if (caps.CpuPercent > 0)
            {
                var rate = new CpuRate { Flags = 5, Rate = checked((uint)caps.CpuPercent * 100) };
                if (!SetInformationJobObject(handle, 15, ref rate, (uint)Marshal.SizeOf<CpuRate>())) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            }
            nuint size = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref size);
            if (size == 0) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            storage = Marshal.AllocHGlobal(checked((int)size + IntPtr.Size));
            if (!InitializeProcThreadAttributeList(storage, 1, 0, ref size)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            initialized = true;
            var jobs = storage + checked((int)size);
            Marshal.WriteIntPtr(jobs, handle.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(storage, 0, 0x2000D, jobs, (nuint)IntPtr.Size, 0, 0)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        }
        catch { Dispose(); throw; }
    }

    internal static Limits LimitsFor(SessionJobCaps caps)
    {
        if (caps.CpuPercent is < 0 or > 100 || caps.MemoryMiB < 0) { throw new ArgumentOutOfRangeException(nameof(caps)); }
        return new() { Basic = new() { Flags = 0x2000u | (caps.MemoryMiB > 0 ? 0x200u : 0u) }, JobMemory = checked((nuint)(caps.MemoryMiB * 1024L * 1024)) };
    }

    public uint ActiveProcesses()
    {
        if (!QueryInformationJobObject(handle, 1, out var accounting, (uint)Marshal.SizeOf<Accounting>(), out _))
        { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        return accounting.ActiveProcesses;
    }

    SessionJob(SafeFileHandle handle, SafeFileHandle root, Started identity, Action exited) =>
        (this.handle, this.root, Identity, this.exited) = (handle, root, identity, exited);
    internal void PersistStartup()
    {
        var limits = default(Limits);
        if (!SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf<Limits>())) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
    }
    internal static SessionJob OpenStartup(Started identity, Action exited)
    {
        var job = OpenJobObjectW(0xC, false, identity.Tree!);
        var root = OpenProcess(0x1000, false, identity.ProcessId);
        var absent = root.IsInvalid && Marshal.GetLastWin32Error() == 87;
        var held = new SessionJob(job, root, identity, exited);
        try
        {
            if (job.IsInvalid) { throw new IOException("startup tree is unavailable"); }
            long at = 0;
            var own = false;
            var readable = !root.IsInvalid && GetProcessTimes(root, out at, out _, out _, out _) && IsProcessInJob(root, job, out own);
            LaunchStartup.VerifyRoot(identity, absent, readable ? DateTimeOffset.FromFileTime(at) : null, own);
            return held;
        }
        catch { root.Dispose(); job.Dispose(); throw; }
    }
    public void Terminate()
    {
        if (!TerminateJobObject(handle, 1)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
    }
    public async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        var began = Environment.TickCount64;
        while (ActiveProcesses() != 0)
        {
            if (Environment.TickCount64 - began >= timeout.TotalMilliseconds) { return false; }
            await Task.Delay(25);
        }
        return true;
    }
    public void Dispose()
    {
        try { if (exited is not null && ActiveProcesses() == 0) { exited(); } }
        finally
        {
            root?.Dispose();
            var released = Interlocked.Exchange(ref storage, 0);
            if (released != 0) { if (initialized) { DeleteProcThreadAttributeList(released); } Marshal.FreeHGlobal(released); }
            handle.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Limits { public BasicLimits Basic; public IoCounters Io; public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory; }
    [StructLayout(LayoutKind.Sequential)]
    struct CpuRate { public uint Flags, Rate; }
    [StructLayout(LayoutKind.Sequential)]
    struct Accounting
    {
        public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle OpenJobObjectW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeFileHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(SafeFileHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool own);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateJobObject(SafeFileHandle job, uint code);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref Limits information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref CpuRate information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, out Accounting information, uint length, out uint returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nuint size, nint previous, nint returnSize);
    [DllImport("kernel32.dll")]
    static extern void DeleteProcThreadAttributeList(nint list);
}

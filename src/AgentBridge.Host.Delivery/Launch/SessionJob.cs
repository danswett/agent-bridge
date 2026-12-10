using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host.Delivery.Launch;

public sealed record SessionJobCaps(int CpuPercent = 0, int MemoryMiB = 0);

// Held outside the package until the job empties, including launcher handoffs. No inherited
// handle or breakaway: closing the console also ends detached descendants.
[SupportedOSPlatform("windows")]
internal sealed class SessionJob : IDisposable
{
    readonly SafeFileHandle handle;
    readonly SafeFileHandle? containment;
    readonly Action<nint> release;
    nint storage;
    public nint Attributes => storage;

    public SessionJob(SessionJobCaps caps, string? name = null)
        : this(caps, name, Create, Allocate, Release) { }

    internal SessionJob(SessionJobCaps caps, string? name, Func<SessionJobCaps, string?, SafeFileHandle> create,
        Func<SafeFileHandle[], nint> allocate, Action<nint> release)
    {
        this.release = release;
        handle = create(caps, name);
        try
        {
            // Only the bootstrap can hold the unnamed outer job; retained verification cannot delay its kill-on-close.
            if (name is not null) { containment = create(new(), null); }
            storage = allocate(containment is null ? [handle] : [containment, handle]);
        }
        catch { Dispose(); throw; }
    }

    static SafeFileHandle Create(SessionJobCaps caps, string? name)
    {
        var job = CreateJobObjectW(0, name);
        try
        {
            if (job.IsInvalid) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            if (name is not null && Marshal.GetLastWin32Error() == 183) { throw new IOException("startup job already exists"); }
            var limits = LimitsFor(caps);
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<Limits>())) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            if (caps.CpuPercent > 0)
            {
                var rate = new CpuRate { Flags = 5, Rate = checked((uint)caps.CpuPercent * 100) };
                if (!SetInformationJobObject(job, 15, ref rate, (uint)Marshal.SizeOf<CpuRate>())) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            }
            return job;
        }
        catch { job.Dispose(); throw; }
    }

    static nint Allocate(SafeFileHandle[] handles)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        if (size == 0) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        var storage = Marshal.AllocHGlobal(checked((int)size + IntPtr.Size * handles.Length));
        var initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(storage, 1, 0, ref size)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            initialized = true;
            var jobs = storage + checked((int)size);
            for (var i = 0; i < handles.Length; i++) { Marshal.WriteIntPtr(jobs, i * IntPtr.Size, handles[i].DangerousGetHandle()); }
            if (!UpdateProcThreadAttribute(storage, 0, 0x2000D, jobs, (nuint)(IntPtr.Size * handles.Length), 0, 0)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            return storage;
        }
        catch { if (initialized) { DeleteProcThreadAttributeList(storage); } Marshal.FreeHGlobal(storage); throw; }
    }

    static void Release(nint storage) { DeleteProcThreadAttributeList(storage); Marshal.FreeHGlobal(storage); }

    internal static Limits LimitsFor(SessionJobCaps caps)
    {
        if (caps.CpuPercent is < 0 or > 100 || caps.MemoryMiB < 0) { throw new ArgumentOutOfRangeException(nameof(caps)); }
        return new() { Basic = new() { Flags = 0x2000u | (caps.MemoryMiB > 0 ? 0x200u : 0u) }, JobMemory = checked((nuint)(caps.MemoryMiB * 1024L * 1024)) };
    }

    public uint ActiveProcesses() => Count(handle);

    internal static uint Count(SafeFileHandle handle)
    {
        if (!QueryInformationJobObject(handle, 1, out var accounting, (uint)Marshal.SizeOf<Accounting>(), out _))
        { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        return accounting.ActiveProcesses;
    }

    public void Dispose()
    {
        var released = Interlocked.Exchange(ref storage, 0);
        if (released != 0) { release(released); }
        containment?.Dispose();
        handle.Dispose();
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

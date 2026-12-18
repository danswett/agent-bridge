using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Inbox.Launch;

// L1b (inbox-contract f-u): the keeper's own job, so its runtime never outlives it. The keeper creates it and enters it (EnterSelf) before it
// starts anything; every process it starts after that is born in the job, with no window between start and assignment. The job is
// kill-on-close and its one handle is the keeper's, not inheritable: when the keeper ends, however it ends, that handle closes and the job
// ends everything left in it. An orphaned runtime would still hold the session with no keeper driving it, the second holder adoption must
// never leave (docs/design/session-adoption.md). INERT until r-t: the keeper command calls it.
[SupportedOSPlatform("windows")]
public sealed class KeeperRuntimeJob : IDisposable
{
    const uint KillOnJobClose = 0x2000, ProcessTerminate = 0x0001, ProcessSetQuota = 0x0100, ProcessQueryLimitedInformation = 0x1000;
    const uint Synchronize = 0x00100000, WaitTimeout = 0x102, HandleFlagInherit = 1;
    const int ExtendedLimitInformation = 9, BasicAccountingInformation = 1;

    readonly SafeFileHandle job;

    KeeperRuntimeJob(SafeFileHandle job) => this.job = job;

    public static KeeperRuntimeJob Create()
    {
        var job = CreateJobObjectW(0, null);
        if (job.IsInvalid) { var error = Marshal.GetLastPInvokeError(); job.Dispose(); throw new Win32Exception(error); }
        var limits = new ExtendedLimit { LimitFlags = KillOnJobClose };
        if (!SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimit>()))
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error);
        }
        return new KeeperRuntimeJob(job);
    }

    // The keeper enters its own job, before it starts its runtime.
    public void EnterSelf()
    {
        if (!AssignProcessToJobObject(job, GetCurrentProcess())) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }
    }

    // For tests: puts that very running process in the job; false when the pid names another process or it has exited.
    internal bool Assign(KeeperProcess process)
    {
        using var handle = OpenProcess(ProcessSetQuota | ProcessTerminate | ProcessQueryLimitedInformation | Synchronize, false, (uint)process.Pid);
        if (handle.IsInvalid || WaitForSingleObject(handle, 0) != WaitTimeout) { return false; }
        if (!GetProcessTimes(handle, out var created, out _, out _, out _) || DateTimeOffset.FromFileTime(created).ToUniversalTime() != process.StartedAt)
        {
            return false;
        }
        return AssignProcessToJobObject(job, handle.DangerousGetHandle()) ? true : throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    // For tests: how many processes are in the job now.
    internal int ActiveProcesses =>
        QueryInformationJobObject(job, BasicAccountingInformation, out var accounting, (uint)Marshal.SizeOf<Accounting>(), 0)
            ? (int)accounting.ActiveProcesses : throw new Win32Exception(Marshal.GetLastPInvokeError());

    // For tests: whether a child process could inherit the job's handle.
    internal bool Inheritable => GetHandleInformation(job, out var flags) ? (flags & HandleFlagInherit) != 0 : throw new Win32Exception(Marshal.GetLastPInvokeError());

    // Ends everything in the job.
    public void Dispose() => job.Dispose();

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION as 64-bit Windows lays it out: 144 bytes, LimitFlags at 16.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    struct ExtendedLimit
    {
        [FieldOffset(16)] public uint LimitFlags;
    }

    // JOBOBJECT_BASIC_ACCOUNTING_INFORMATION.
    [StructLayout(LayoutKind.Sequential)]
    struct Accounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimit information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, out Accounting information, uint length, nint returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    [DllImport("kernel32.dll")]
    static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetHandleInformation(SafeFileHandle handle, out uint flags);
}

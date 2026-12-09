using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host.Delivery.Launch;

[SupportedOSPlatform("windows")]
internal sealed class WindowsStartupTree(SafeFileHandle job, SafeFileHandle process) : IStartupProcessTree
{
    public static IStartupProcessTree? Open(Started identity)
    {
        if (!StartupLaunches.Valid(identity)) { return null; }
        var job = OpenJobObjectW(0xC, false, identity.Tree!);
        var process = OpenProcess(0x101000, false, (uint)identity.ProcessId);
        if (!job.IsInvalid && !process.IsInvalid) { return new WindowsStartupTree(job, process); }
        job.Dispose(); process.Dispose();
        return null;
    }
    public bool Matches(Started identity) =>
        GetProcessTimes(process, out var created, out _, out _, out _)
        && IsProcessInJob(process, job, out var member)
        && SameProcess(identity, GetProcessId(process), DateTimeOffset.FromFileTime(created), member);
    internal static bool SameProcess(Started identity, uint pid, DateTimeOffset created, bool member) =>
        pid == identity.ProcessId && created == identity.StartedAt && member;
    public uint? ActiveProcesses() => SessionJob.Count(job);
    public bool Terminate()
    {
        if (!TerminateJobObject(job, 1)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        // TerminateJobObject is asynchronous; an accepted stop is not exit proof.
        var wait = WaitForSingleObject(process, 5000);
        if (wait == uint.MaxValue) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        return wait == 0;
    }
    public void Dispose() { process.Dispose(); job.Dispose(); }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle OpenJobObjectW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint GetProcessId(SafeFileHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(SafeFileHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool member);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
}

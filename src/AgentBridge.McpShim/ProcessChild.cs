using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentBridge.McpShim;

// One run of the real MCP server, as the relay sees it.
internal interface IMcpChild : IAsyncDisposable
{
    Task WriteLineAsync(string line, CancellationToken ct);
    Task<string?> ReadLineAsync(CancellationToken ct);
}

// `agent-bridge-host mcp` from the verified host. It inherits this process's environment (the session's token and profile reach it only
// that way: never an argument, never a file), its working folder and its stderr; only stdin and stdout are piped.
internal sealed class ProcessChild : IMcpChild
{
    static readonly UTF8Encoding Utf8 = new(false);
    static readonly Lazy<IntPtr> Job = new(CreateJob);

    readonly Process process;

    ProcessChild(Process process)
    {
        this.process = process;
        process.StandardInput.NewLine = "\n";
        process.StandardInput.AutoFlush = true;
    }

    public static IMcpChild Start(string pointer, string install)
    {
        using var host = HostImage.Open(pointer, install, HostImage.SessionRuntime, Console.Error.WriteLine);
        var start = new ProcessStartInfo(host.Path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
        };
        start.ArgumentList.Add("mcp");
        var process = Process.Start(start) ?? throw new HostImageException("host did not start");
        // Ends with this shim, however it ends; a closed stdin already ends a healthy server.
        if (OperatingSystem.IsWindows() && Job.Value != IntPtr.Zero) { _ = AssignProcessToJobObject(Job.Value, process.Handle); }
        return new ProcessChild(process);
    }

    public Task WriteLineAsync(string line, CancellationToken ct) => process.StandardInput.WriteLineAsync(line.AsMemory(), ct);

    public Task<string?> ReadLineAsync(CancellationToken ct) => process.StandardOutput.ReadLineAsync(ct).AsTask();

    public async ValueTask DisposeAsync()
    {
        try { process.StandardInput.Close(); } catch (IOException) { }
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await process.WaitForExitAsync(wait.Token); }
        catch (OperationCanceledException) { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        process.Dispose();
    }

    static IntPtr CreateJob()
    {
        if (!OperatingSystem.IsWindows()) { return IntPtr.Zero; }
        var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero) { return IntPtr.Zero; }
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        return SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()) != 0 ? job : IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern int SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern int AssignProcessToJobObject(IntPtr job, IntPtr process);
}

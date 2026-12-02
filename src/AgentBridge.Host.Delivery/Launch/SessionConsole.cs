using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host.Delivery.Launch;
// Only the bootstrap's fixed arguments go through conhost's argument parser. The existing,
// shell-escaped client line travels unchanged over a same-user pipe, never a temporary script.
[SupportedOSPlatform("windows")]
internal static class SessionConsole
{
    internal sealed record Client(string Application, string CommandLine, bool Hidden, int CpuPercent, int MemoryMb);
    internal static readonly ConsoleCancelEventHandler KeepAlive = (_, e) => e.Cancel = true;
    public static NamedPipeServerStream Server(out string name)
    {
        name = "AgentBridge.SessionConsole." + Guid.NewGuid().ToString("N");
        return new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    public static async Task<Started> ExchangeAsync(NamedPipeServerStream pipe, ConsoleStartup.Plan plan, Action<Started> register, CancellationToken exited)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(exited);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await pipe.WaitForConnectionAsync(deadline.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(new Client(plan.Application, plan.CommandLine, plan.Hidden, plan.CpuPercent, plan.MemoryMb)).AsMemory(), deadline.Token);
        var reply = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("The session console ended before reporting its client.");
        var started = JsonSerializer.Deserialize<Started>(reply);
        if (started is not { ProcessId: > 0 } || started.StartedAt == default) { throw new IOException("The session console returned no client identity."); }
        register(started);
        await writer.WriteLineAsync("registered".AsMemory(), deadline.Token);
        return started;
    }

    public static int Run(string name, Func<Client, Started> start, Action? registered = null, Func<string, PipeOptions, NamedPipeClientStream>? connect = null)
    {
        try { RunAsync(name, start, registered, connect).GetAwaiter().GetResult(); return 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException or JsonException or Win32Exception)
        {
            Console.Error.WriteLine($"session console startup failed: {e.GetType().Name}");
            return 1;
        }
    }

    static async Task RunAsync(string name, Func<Client, Started> start, Action? registered, Func<string, PipeOptions, NamedPipeClientStream>? connect)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        using var pipe = connect is null ? new NamedPipeClientStream(".", name, PipeDirection.InOut, options) : connect(name, options);
        await pipe.ConnectAsync(deadline.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var request = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("The session console received no client command.");
        var client = JsonSerializer.Deserialize<Client>(request) ?? throw new IOException("The session console received an invalid client command.");
        var started = start(client);
        await writer.WriteLineAsync(JsonSerializer.Serialize(started).AsMemory(), deadline.Token);
        if (await reader.ReadLineAsync(deadline.Token) != "registered") { throw new IOException("The session console was not registered."); }
        registered?.Invoke();
    }
}
// Held by the per-console bootstrap, not the host: a host restart must not end sessions.
internal sealed class SessionConsoleJob : IDisposable
{
    readonly SafeFileHandle job = CreateJobObjectW(0, null);
    public SessionConsoleJob(int cpuPercent, int memoryMb)
    {
        try
        {
            if (job.IsInvalid) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            var (limits, cpu) = Limits(cpuPercent, memoryMb);
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>())) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            if (cpuPercent > 0 && !SetInformationJobObject(job, 15, ref cpu, 8)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        }
        catch { job.Dispose(); throw; }
    }
    internal static (JobLimits Job, CpuLimits Cpu) Limits(int cpuPercent, int memoryMb)
    {
        if (cpuPercent is < 0 or > 100) { throw new ArgumentOutOfRangeException(nameof(cpuPercent)); }
        if (memoryMb < 0) { throw new ArgumentOutOfRangeException(nameof(memoryMb)); }
        return (new() { Flags = 0x2000u | (memoryMb > 0 ? 0x200u : 0), Memory = checked((nuint)memoryMb * 1024 * 1024) }, new() { Flags = 5, Rate = (uint)cpuPercent * 100 });
    }
    public void Assign(nint process)
    {
        if (!AssignProcessToJobObject(job, process)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
    }
    public void Dispose() => job.Dispose();
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    internal struct JobLimits
    {
        [FieldOffset(16)] public uint Flags;
        [FieldOffset(120)] public nuint Memory;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct CpuLimits { public uint Flags, Rate; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref CpuLimits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);
}

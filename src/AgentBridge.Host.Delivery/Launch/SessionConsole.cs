using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text.Json;

namespace AgentBridge.Host.Delivery.Launch;

// Only the bootstrap's fixed arguments go through conhost's argument parser. The existing,
// shell-escaped client line travels unchanged over a same-user pipe, never a temporary script.
[SupportedOSPlatform("windows")]
internal static class SessionConsole
{
    public const string PreflightPipe = "AgentBridge.SessionConsole.00000000000000000000000000000000";
    sealed record Client(string Application, string CommandLine, bool Hidden, SessionJobCaps? Caps);

    internal static void WaitForSession(Func<uint> activeProcesses, Action pause)
    {
        while (activeProcesses() != 0) { pause(); }
    }

    public static NamedPipeServerStream Server(out string name)
    {
        name = "AgentBridge.SessionConsole." + Guid.NewGuid().ToString("N");
        return new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    public static Started Exchange(NamedPipeServerStream pipe, ConsoleStartup.Plan plan) => ExchangeAsync(pipe, plan).GetAwaiter().GetResult();

    static async Task<Started> ExchangeAsync(NamedPipeServerStream pipe, ConsoleStartup.Plan plan)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await pipe.WaitForConnectionAsync(deadline.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(new Client(plan.Application, plan.CommandLine, plan.Hidden, plan.Caps)).AsMemory(), deadline.Token);
        var reply = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("The session console ended before reporting its client.");
        var started = JsonSerializer.Deserialize<Started>(reply);
        return started is { ProcessId: > 0 } && started.StartedAt != default ? started : throw new IOException("The session console returned no client identity.");
    }

    public static int Run(string name, Func<string, string, bool, SessionJobCaps?, Started> start)
    {
        try { return RunAsync(name, start).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or Win32Exception)
        {
            Console.Error.WriteLine($"session console startup failed: {e.GetType().Name}");
            return 1;
        }
    }

    static async Task<int> RunAsync(string name, Func<string, string, bool, SessionJobCaps?, Started> start)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(deadline.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var request = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("The session console received no client command.");
        var client = JsonSerializer.Deserialize<Client>(request) ?? throw new IOException("The session console received an invalid client command.");
        var started = start(client.Application, client.CommandLine, client.Hidden, client.Caps);
        await writer.WriteLineAsync(JsonSerializer.Serialize(started).AsMemory(), deadline.Token);
        return 0;
    }
}

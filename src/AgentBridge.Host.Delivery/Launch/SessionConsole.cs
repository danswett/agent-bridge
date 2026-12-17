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
    internal sealed record Client(string Application, string CommandLine, bool Hidden, SessionJobCaps? Caps);
    internal static readonly ConsoleCancelEventHandler KeepAlive = (_, e) => e.Cancel = true;

    internal static void WaitForSession(Func<uint> activeProcesses, Action pause)
    {
        while (activeProcesses() != 0) { pause(); }
    }

    public static NamedPipeServerStream Server(out string name)
    {
        name = "AgentBridge.SessionConsole." + Guid.NewGuid().ToString("N");
        return new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    public static async Task<Started> ExchangeAsync(NamedPipeServerStream pipe, ConsoleStartup.Plan plan, Action<Started> register, CancellationToken exited, SemaphoreSlim? creation = null,
        Func<CancellationToken, Task<string?>>? lapsed = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(exited);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await pipe.WaitForConnectionAsync(deadline.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        // Connection waits do not block discovery; only client creation through publication does.
        if (creation is not null) { await creation.WaitAsync(deadline.Token); }
        Started started;
        try
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(new Client(plan.Application, plan.CommandLine, plan.Hidden, plan.Caps)).AsMemory(), deadline.Token);
            var reply = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("The session console ended before reporting its client.");
            started = JsonSerializer.Deserialize<Started>(reply) ?? throw new IOException("The session console returned no client identity.");
            if (started.ProcessId <= 0 || started.StartedAt == default) { throw new IOException("The session console returned no client identity."); }
            // The last look, the agent created but not resumed: a lapse is told the console, which ends it unrun; nothing is registered.
            // A re-prove here (#7492) holds creation for at most one challenge window.
            if (lapsed is not null && await lapsed(deadline.Token) is { } late) { try { await writer.WriteLineAsync("lapsed".AsMemory(), deadline.Token); } catch (Exception w) when (w is IOException or OperationCanceledException) { } throw new StartLapsedException(late); }
            register(started);
        }
        finally { creation?.Release(); }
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

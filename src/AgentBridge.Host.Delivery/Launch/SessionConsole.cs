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
    internal sealed record Client(string Application, string CommandLine, bool Hidden, SessionJobCaps? Caps, bool CaptureExit = false);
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

    public static async Task<Started> ExchangeAsync(NamedPipeServerStream pipe, ConsoleStartup.Plan plan, Action<Started> register, CancellationToken exited, SemaphoreSlim? creation = null, bool captureExit = false)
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
            await writer.WriteLineAsync(JsonSerializer.Serialize(new Client(plan.Application, plan.CommandLine, plan.Hidden, plan.Caps, captureExit)).AsMemory(), deadline.Token);
            var reply = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("The session console ended before reporting its client.");
            started = JsonSerializer.Deserialize<Started>(reply) ?? throw new IOException("The session console returned no client identity.");
            if (started.ProcessId <= 0 || started.StartedAt == default) { throw new IOException("The session console returned no client identity."); }
            register(started);
        }
        finally { creation?.Release(); }
        await writer.WriteLineAsync("registered".AsMemory(), deadline.Token);
        return started;
    }

    public static int Run(string name, Func<Client, Started> start, Action? registered = null, Func<string, PipeOptions, Stream>? connect = null,
        Func<CancellationToken, Task<(int? Code, string Output)>>? diagnostics = null, TimeProvider? time = null)
    {
        var ready = false;
        try { RunAsync(name, start, () => { registered?.Invoke(); ready = true; }, connect, diagnostics, time).GetAwaiter().GetResult(); return 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException or JsonException or Win32Exception || ready && e is ObjectDisposedException)
        {
            Console.Error.WriteLine($"session console {(ready ? "diagnostics" : "startup")} failed: {e.GetType().Name}");
            return ready ? 0 : 1;
        }
    }

    public static async Task<(int?, string)> ReadExitAsync(Stream pipe)
    {
        try
        {
            using var reader = new StreamReader(pipe, leaveOpen: true);
            var line = await reader.ReadLineAsync();
            return line is null ? (null, "console diagnostics unavailable")
                : JsonSerializer.Deserialize<Exit>(line) is { } exit ? (exit.Code, exit.Output) : (null, "console diagnostics unavailable");
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or JsonException)
        { return (null, $"console diagnostics unavailable ({e.GetType().Name})"); }
    }

    sealed record Exit(int? Code, string Output);

    static async Task RunAsync(string name, Func<Client, Started> start, Action? registered, Func<string, PipeOptions, Stream>? connect,
        Func<CancellationToken, Task<(int? Code, string Output)>>? diagnostics, TimeProvider? time)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        using var pipe = connect is null ? new NamedPipeClientStream(".", name, PipeDirection.InOut, options) : connect(name, options);
        if (pipe is NamedPipeClientStream native) { await native.ConnectAsync(deadline.Token); }
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe) { AutoFlush = true };
        var request = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("The session console received no client command.");
        var client = JsonSerializer.Deserialize<Client>(request) ?? throw new IOException("The session console received an invalid client command.");
        var started = start(client);
        await writer.WriteLineAsync(JsonSerializer.Serialize(started).AsMemory(), deadline.Token);
        if (await reader.ReadLineAsync(deadline.Token) != "registered") { throw new IOException("The session console was not registered."); }
        registered?.Invoke();
        if (client.CaptureExit && diagnostics is not null)
        {
            using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(20), time ?? TimeProvider.System);
            try
            {
                var capture = diagnostics(stopped.Token);
                var closed = reader.ReadLineAsync(stopped.Token).AsTask();
                if (await Task.WhenAny(capture, closed) == closed || stopped.IsCancellationRequested)
                {
                    await stopped.CancelAsync();
                    try { await capture; } catch (OperationCanceledException) { }
                    return;
                }
                (int? Code, string Output) exit;
                try { exit = await capture; }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException)
                { exit = (null, $"console diagnostics unavailable ({e.GetType().Name})"); }
                using (stopped.Token.Register(pipe.Dispose)) { await writer.WriteLineAsync(JsonSerializer.Serialize(new Exit(exit.Code, exit.Output)).AsMemory(), stopped.Token); }
                await stopped.CancelAsync();
                try { await closed; } catch (OperationCanceledException) { }
            }
            finally { await stopped.CancelAsync(); }
        }
    }
}

using System.Diagnostics;
using System.Text;
using AgentBridge.Inbox.Adapters.Copilot;

namespace AgentBridge.Inbox.Keeper;

// f3: the keeper's Copilot runtime child over ACP (contract §6). The keeper alone owns its stdio: no console window, no typing and no
// screen reads. INERT: nothing launches it until r-t. Exit is observed here, from the process itself; a closed stream alone is not exit.
public sealed class AcpRuntime : IAcpLines, IAsyncDisposable
{
    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    readonly Process process;
    readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    AcpRuntime(Process process) => this.process = process;

    public int Id => process.Id;
    // Completes with the exit code once the child has exited.
    public Task<int> Exited => exited.Task;
    // Its stderr lines and its exit, for the keeper's log when a turn goes wrong (AcpTrace); share it with the AcpClient over this runtime.
    public AcpTrace Trace { get; } = new();

    // `copilot --acp`, optionally with the launch's model. The working directory is the session's.
    public static ProcessStartInfo Copilot(string executable, string workingDirectory, string? model = null)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = workingDirectory, CreateNoWindow = true };
        info.ArgumentList.Add("--acp");
        if (model is not null) { info.ArgumentList.Add("--model"); info.ArgumentList.Add(model); }
        return info;
    }

    // `claude -p` over stream-json (CK1): one JSON object per line each way on the same stdio. Everything on its command line is
    // ClaudePermissions.Arguments: the session id is ours, the prompt is never there. An executable that is not one (a script
    // shim, a bare name the PATH would resolve) is refused here, before anything could start it.
    public static ProcessStartInfo Claude(string executable, string workingDirectory, string sessionId, string? model = null, string? mcpConfig = null)
    {
        if (!ClaudePermissions.Executable(executable)) { throw new ArgumentException(ClaudePermissions.NotAnExecutable, nameof(executable)); }
        var info = new ProcessStartInfo(executable) { WorkingDirectory = workingDirectory, CreateNoWindow = true };
        foreach (var argument in ClaudePermissions.Arguments(sessionId, model, mcpConfig)) { info.ArgumentList.Add(argument); }
        return info;
    }

    // `codex app-server` (X4): JSON-RPC lines over the same stdio. The model and the permissions are the thread's, not the
    // command line's (CodexAppServerAdapter, CodexPermissions), so there is nothing else on it.
    public static ProcessStartInfo Codex(string executable, string workingDirectory)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = workingDirectory, CreateNoWindow = true };
        info.ArgumentList.Add("app-server");
        return info;
    }

    public static AcpRuntime Start(ProcessStartInfo info)
    {
        (info.UseShellExecute, info.CreateNoWindow) = (false, true);
        (info.RedirectStandardInput, info.RedirectStandardOutput, info.RedirectStandardError) = (true, true, true);
        // ACP frames are UTF-8 JSON lines: a byte order mark or a console code page would corrupt the first frame or any non-ASCII text.
        (info.StandardInputEncoding, info.StandardOutputEncoding, info.StandardErrorEncoding) = (Utf8, Utf8, Utf8);
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var runtime = new AcpRuntime(process);
        process.Exited += (_, _) => runtime.Exit(process.ExitCode);
        // Diagnostics only, kept in the bounded trace by shape alone (it can echo a prompt, a path or a secret); drained so a chatty child
        // can never block on a full stderr pipe.
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) { runtime.Trace.Add(StderrShape(Interlocked.Increment(ref runtime.stderrLines), e.Data)); }
        };
        if (!process.Start()) { process.Dispose(); throw new InvalidOperationException("acp:runtime-not-started"); }
        process.BeginErrorReadLine();
        if (process.HasExited) { runtime.Exit(process.ExitCode); }
        return runtime;
    }

    void Exit(int code) { if (exited.TrySetResult(code)) { Trace.Add($"runtime exited {code}"); } }

    int stderrLines;

    // Known error signatures a stderr line may carry. Only the fixed name on the right is ever logged, never the line's own text.
    static readonly (string Token, string Name)[] Signatures =
    [
        ("ENOENT", "ENOENT"), ("EACCES", "EACCES"), ("EPERM", "EPERM"), ("ECONNREFUSED", "ECONNREFUSED"), ("ECONNRESET", "ECONNRESET"),
        ("ETIMEDOUT", "ETIMEDOUT"), ("ENOTFOUND", "ENOTFOUND"), ("EADDRINUSE", "EADDRINUSE"), ("EPIPE", "EPIPE"),
        ("unauthorized", "unauthorized"), ("forbidden", "forbidden"), ("not authenticated", "not-authenticated"),
        ("not logged in", "not-authenticated"), ("expired", "expired"), ("rate limit", "rate-limit"), ("out of memory", "out-of-memory"),
        ("timed out", "timed-out"), ("unhandled", "unhandled"), ("TypeError", "TypeError"), ("SyntaxError", "SyntaxError"),
        ("panic", "panic"), ("fatal", "fatal"),
    ];

    // A stderr line's shape: its number, its UTF-8 byte length and any allow-listed signatures, so nothing the agent wrote is logged.
    public static string StderrShape(int number, string line)
    {
        var names = Signatures.Where(s => line.Contains(s.Token, StringComparison.OrdinalIgnoreCase)).Select(s => s.Name).Distinct().ToList();
        var shape = $"stderr: line {number}, {Utf8.GetByteCount(line)} bytes";
        return names.Count == 0 ? shape : $"{shape}, signs {string.Join(' ', names)}";
    }

    public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await process.StandardOutput.ReadLineAsync(ct);

    public async ValueTask WriteLineAsync(string line, CancellationToken ct)
    {
        // One frame per line: an embedded line break would split it into two frames the agent cannot parse.
        if (line.AsSpan().IndexOfAny('\r', '\n') >= 0) { throw new ArgumentException("acp:embedded-newline", nameof(line)); }
        await process.StandardInput.WriteAsync((line + "\n").AsMemory(), ct);
        await process.StandardInput.FlushAsync(ct);
    }

    // Closing stdin asks the agent to end; one that has not exited within the grace is ended with its whole tree.
    public async ValueTask DisposeAsync()
    {
        try { process.StandardInput.Close(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
        try { await exited.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        process.Dispose();
    }
}

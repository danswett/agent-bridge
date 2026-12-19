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

    public static AcpRuntime Start(ProcessStartInfo info)
    {
        (info.UseShellExecute, info.CreateNoWindow) = (false, true);
        (info.RedirectStandardInput, info.RedirectStandardOutput, info.RedirectStandardError) = (true, true, true);
        // ACP frames are UTF-8 JSON lines: a byte order mark or a console code page would corrupt the first frame or any non-ASCII text.
        (info.StandardInputEncoding, info.StandardOutputEncoding, info.StandardErrorEncoding) = (Utf8, Utf8, Utf8);
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var runtime = new AcpRuntime(process);
        process.Exited += (_, _) => runtime.exited.TrySetResult(process.ExitCode);
        // Diagnostics only; drained so a chatty child can never block on a full stderr pipe.
        process.ErrorDataReceived += (_, _) => { };
        if (!process.Start()) { process.Dispose(); throw new InvalidOperationException("acp:runtime-not-started"); }
        process.BeginErrorReadLine();
        if (process.HasExited) { runtime.exited.TrySetResult(process.ExitCode); }
        return runtime;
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

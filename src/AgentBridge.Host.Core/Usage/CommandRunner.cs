using System.Diagnostics;
using AgentBridge.Host.Core.Processes;

namespace AgentBridge.Host.Core.Usage;

// Ran: the program started. Output is standard output alone, which for gh auth token is the
// token itself: callers never log it.
public sealed record CommandResult(bool Ran, bool TimedOut, int ExitCode, string Output);

public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CommandResult(false, false, -1, "Working-directory execution is unsupported."));
}

public sealed class CommandRunner(IReadOnlyDictionary<string, string>? environment = null) : ICommandRunner
{
    public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RunAsync(program, arguments, "", timeout, cancellationToken);

    public async Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var a in arguments) { start.ArgumentList.Add(a); }
        // Whatever gh would otherwise ask, it must not wait for an answer nobody is there to give.
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        if (environment is not null)
        {
            foreach (var (name, value) in environment) { start.Environment[name] = value; }
        }
        Process process;
        try { process = ProcessLaunch.Start(start) ?? throw new InvalidOperationException(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException) { return new CommandResult(false, false, -1, ""); }
        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                cancellationToken.ThrowIfCancellationRequested();
                return new CommandResult(true, true, -1, "");
            }
            await errors;
            return new CommandResult(true, false, process.ExitCode, await output);
        }
    }
}

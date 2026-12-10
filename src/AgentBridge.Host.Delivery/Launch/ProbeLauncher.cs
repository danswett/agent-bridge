using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AgentBridge.Host.Core.Usage;

namespace AgentBridge.Host.Delivery.Launch;

// Starts the agents' usage probes (#200): windowless, in the host's own folder, a batch file (an
// npm shim such as codex.cmd) through cmd.exe with WindowsCommandLine's quoting, as BatchFileRunner
// starts one. Unlike CommandRunner it never kills what it started, on a timeout or otherwise: an
// agent ended part-way through refreshing its sign-in can lose the rotated token and sign the
// machine out (spike #197, E4). Disposing a probe lets go of it; the process runs on.
public sealed class ProbeLauncher(Func<(string Program, IReadOnlyList<string> Arguments, IDisposable? Hold)>? custodian = null) : IProbeLauncher
{
    // Enough for `claude auth status`; the probes' own output is not read for anything.
    const int MaxOutput = 16 * 1024;

    // A probe in custody runs under this host's executable copied out of the package (#6729), as a
    // session console does: Velopack ends every process in the package, and a copy is never locked
    // into it. The startup lease is held only until it has started; its loaded image keeps it after.
    public static ProbeLauncher Custodied() => new(() =>
    {
        var image = SessionConsoleImage.Prepare();
        return (image.Executable, [], image);
    });

    public IProbeProcess? Start(ProbeCommand command)
    {
        if (command.Custody is { } custody && custodian is not null) { return StartInCustody(command, custody, custodian); }
        if (Info(command.Program, command.Arguments, command) is not { } start) { return null; }
        return Launch(start, command.Stdio, custodied: false);
    }

    // Never started directly when its custodian cannot be: that is the very probe an update would
    // cut off. The custodian is given the lease file only once this host has let go of it.
    static IProbeProcess? StartInCustody(ProbeCommand command, ProbeCustody custody, Func<(string Program, IReadOnlyList<string> Arguments, IDisposable? Hold)> custodian)
    {
        (string Program, IReadOnlyList<string> Arguments, IDisposable? Hold) runtime;
        try { runtime = custodian(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException) { return null; }
        using (runtime.Hold)
        {
            var ceiling = ((long)custody.Ceiling.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
            if (Info(runtime.Program, [.. runtime.Arguments, "--probe-custodian", custody.LeaseFile, ceiling, command.Program, .. command.Arguments], command) is not { } start) { return null; }
            custody.Handed.Dispose();
            return Launch(start, command.Stdio, custodied: true);
        }
    }

    static ProcessStartInfo? Info(string program, IReadOnlyList<string> arguments, ProbeCommand command)
    {
        ProcessStartInfo start;
        if (OperatingSystem.IsWindows() && WindowsCommandLine.IsBatch(program))
        {
            if (WindowsCommandLine.For(program, arguments, out _) is not { } line) { return null; }
            // .NET writes the program back in quotes ahead of Arguments, as the line begins (For
            // builds it so); a line that did not would be cut in the wrong place, so it is not run.
            var prefix = $"\"{line.Application}\" ";
            if (!line.CommandLine.StartsWith(prefix, StringComparison.Ordinal)) { return null; }
            start = new ProcessStartInfo(line.Application) { Arguments = line.CommandLine[prefix.Length..] };
        }
        else
        {
            start = new ProcessStartInfo(program);
            foreach (var a in arguments) { start.ArgumentList.Add(a); }
        }
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.WorkingDirectory = command.WorkingDirectory;
        foreach (var (name, value) in command.Environment)
        {
            if (value is null) { start.Environment.Remove(name); }
            else { start.Environment[name] = value; }
        }
        return start;
    }

    static IProbeProcess? Launch(ProcessStartInfo start, bool stdio, bool custodied)
    {
        Process process;
        // Through the host's shared gate, as every Windows host start is: a start beside it could
        // otherwise inherit, and hold open, the pipes of a version check started at the same moment.
        try { process = AgentBridge.Host.Core.Processes.ProcessLaunch.Start(start) ?? throw new InvalidOperationException(); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return null; }
        return new Started(process, stdio, custodied);
    }

    sealed class Started : IProbeProcess
    {
        readonly Process process;
        readonly bool custodied;

        public Started(Process process, bool stdio, bool custodied)
        {
            this.process = process;
            this.custodied = custodied;
            Id = process.Id;
            // Read and dropped, so a probe that writes to standard error never blocks on a full pipe.
            _ = Drain(process.StandardError);
            if (stdio)
            {
                Input = process.StandardInput.BaseStream;
                Reader = process.StandardOutput.BaseStream;
                Output = Task.FromResult("");
            }
            else
            {
                // No standard input: what it would read is the end of it.
                process.StandardInput.Close();
                Output = Collect(process.StandardOutput);
            }
            Exited = Wait(process);
        }

        public int Id { get; }
        public Task<int> Exited { get; }
        public Task<string> Output { get; }
        public Stream? Input { get; }
        public Stream? Reader { get; }

        public void CloseInput()
        {
            try
            {
                // A custodian takes the end of its input for this host gone, and keeps Codex's open
                // (#6729); this host's own close says so first.
                if (custodied) { process.StandardInput.BaseStream.Write([ProbeCustodian.Close]); }
                process.StandardInput.Close();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        // Lets go of the process, never ends it.
        public void Dispose() => process.Dispose();

        static async Task<int> Wait(Process process)
        {
            await process.WaitForExitAsync();
            return process.ExitCode;
        }

        static async Task Drain(StreamReader reader)
        {
            var buffer = new char[4096];
            try { while (await reader.ReadAsync(buffer) > 0) { } }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        static async Task<string> Collect(StreamReader reader)
        {
            var text = new StringBuilder();
            var buffer = new char[4096];
            try
            {
                int read;
                while ((read = await reader.ReadAsync(buffer)) > 0)
                {
                    if (text.Length < MaxOutput) { text.Append(buffer, 0, Math.Min(read, MaxOutput - text.Length)); }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            return text.ToString();
        }
    }
}

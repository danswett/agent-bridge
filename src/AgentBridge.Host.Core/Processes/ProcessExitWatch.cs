using System.Diagnostics;

namespace AgentBridge.Host.Core.Processes;

// Hears a session's process end from its handle, so discovery need not list processes every
// second to notice (#7705, #2838). Windows only: elsewhere .NET learns a process that is not its
// child has exited by polling it, which saves nothing. Null when the process cannot be watched
// (gone, denied, or a different process now holding the pid), and discovery keeps polling it.
public static class ProcessExitWatch
{
    static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(1);

    public static Func<int, DateTimeOffset?, Action, IDisposable?>? Default { get; } =
        OperatingSystem.IsWindows() ? Watch : null;

    static IDisposable? Watch(int pid, DateTimeOffset? started, Action exited)
    {
        // Undated, a reused pid could not be told from the session's own process.
        if (started is not { } expected) { return null; }
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            var actual = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
            if ((actual - expected).Duration() > StartTolerance) { process.Dispose(); return null; }
            var watch = new Watcher(process, exited);
            process.Exited += watch.OnExited;
            process.EnableRaisingEvents = true;
            // Gone before the handler was set: said now, as no event will.
            if (process.HasExited) { watch.OnExited(process, EventArgs.Empty); }
            return watch;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            process?.Dispose();
            return null;
        }
    }

    sealed class Watcher(Process process, Action exited) : IDisposable
    {
        int _done;

        public void OnExited(object? sender, EventArgs e)
        {
            if (Volatile.Read(ref _done) != 0) { return; }
            try { exited(); }
            catch (Exception) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) { return; }
            process.Exited -= OnExited;
            process.Dispose();
        }
    }
}

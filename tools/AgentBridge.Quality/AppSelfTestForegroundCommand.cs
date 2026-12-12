using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality;

static class AppSelfTestForegroundCommand
{
    const string Usage = """
          app-self-test-foreground
              On hosted Windows Arm64 only, minimize a foreground Windows Terminal and
              wait for minimization or exit and foreground release before the self-test.
        """;

    internal sealed record Window(nint Handle, uint ProcessId, string ClassName, string ProcessName, string Title);
    internal interface IDesktop
    {
        Window? Foreground();
        bool Minimize(Window window);
        bool IsMinimizedOrGone(Window window);
    }

    [QualityCommand("app-self-test-foreground", Usage)]
    internal static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        if (args.Count != 0) { output.WriteLine(Usage); return 2; }
        var hostedArm64 = OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.Arm64
            && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true"
            && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";
        var clock = Stopwatch.StartNew();
        return Prepare(hostedArm64, new NativeDesktop(output), () => clock.Elapsed, () => Thread.Sleep(50), output);
    }

    static bool IsTerminal(Window window) => window.ClassName == "CASCADIA_HOSTING_WINDOW_CLASS"
        && string.Equals(window.ProcessName, "WindowsTerminal", StringComparison.OrdinalIgnoreCase);

    static bool SameOwner(Window first, Window second) => first.Handle == second.Handle && first.ProcessId == second.ProcessId;

    static string Describe(Window window) => JsonSerializer.Serialize(new
    {
        handle = $"0x{window.Handle:X}", window.ProcessId, window.ClassName, window.ProcessName, window.Title
    });

    internal static int Prepare(bool hostedArm64, IDesktop desktop, Func<TimeSpan> elapsed, Action wait, TextWriter output)
    {
        if (!hostedArm64) { output.WriteLine("Foreground preparation refused outside hosted Windows Arm64."); return 2; }
        var started = elapsed();
        Window? StableForeground()
        {
            Window? sample;
            while ((sample = desktop.Foreground()) is null)
            {
                if (elapsed() - started >= TimeSpan.FromSeconds(5))
                {
                    output.WriteLine("Foreground owner remained unstable; self-test not started.");
                    return null;
                }
                wait();
            }
            return sample;
        }
        var before = StableForeground();
        if (before is null) { return 1; }
        output.WriteLine($"Foreground before installed self-test: {Describe(before)}");
        if (!IsTerminal(before)) { return 0; }
        var confirmed = StableForeground();
        if (confirmed is null) { return 1; }
        if (!SameOwner(confirmed, before) || !IsTerminal(confirmed))
        {
            output.WriteLine($"Foreground changed before minimization; no window changed: {Describe(confirmed)}");
            return 1;
        }
        if (!desktop.Minimize(before)) { output.WriteLine("Terminal minimize request refused; self-test not started."); return 1; }
        // ShowWindowAsync acknowledges a request, not completion in the terminal's UI thread.
        while (true)
        {
            var minimized = desktop.IsMinimizedOrGone(before);
            var after = desktop.Foreground();
            if (minimized && after is not null && !SameOwner(after, before) && !IsTerminal(after))
            {
                output.WriteLine($"Terminal minimized or gone; foreground after preparation: {Describe(after)}");
                return 0;
            }
            if (elapsed() - started >= TimeSpan.FromSeconds(5))
            {
                output.WriteLine($"Terminal did not minimize and release foreground; minimized or gone: {minimized}; foreground: {(after is null ? "unstable" : Describe(after))}");
                return 1;
            }
            wait();
        }
    }

    sealed class NativeDesktop(TextWriter output) : IDesktop
    {
        public Window? Foreground()
        {
            var handle = GetForegroundWindow();
            if (handle == 0) { return new(0, 0, "", "", ""); }
            GetWindowThreadProcessId(handle, out var pid);
            try
            {
                var className = new StringBuilder(257);
                if (GetClassNameW(handle, className, className.Capacity) == 0) { throw new InvalidOperationException($"Foreground class lookup failed ({Marshal.GetLastPInvokeError()})."); }
                var title = new StringBuilder(513);
                if (GetWindowTextW(handle, title, title.Capacity) == 0 && Marshal.GetLastPInvokeError() != 0)
                    throw new InvalidOperationException($"Foreground title lookup failed ({Marshal.GetLastPInvokeError()}).");
                using var process = Process.GetProcessById(checked((int)pid));
                var window = new Window(handle, pid, className.ToString(), process.ProcessName, title.ToString());
                return Changed(handle, pid) ? Unstable() : window;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (Changed(handle, pid)) { return Unstable(); }
                throw new InvalidOperationException($"Foreground owner lookup failed: {error.Message}", error);
            }
        }

        Window? Unstable() { output.WriteLine("Foreground changed during owner lookup; waiting for a stable sample."); return null; }
        static bool Changed(nint handle, uint pid)
        {
            GetWindowThreadProcessId(handle, out var currentPid);
            return currentPid != pid || GetForegroundWindow() != handle || !IsWindow(handle);
        }

        public bool Minimize(Window window)
        {
            if (Foreground() is not { } current || !SameOwner(current, window) || !IsTerminal(current))
            { output.WriteLine("Foreground changed before native minimization; no window changed."); return false; }
            var accepted = ShowWindowAsync(window.Handle, 6);
            output.WriteLine($"Terminal minimize requested: {accepted}; Win32 error: {(accepted ? 0 : Marshal.GetLastPInvokeError())}");
            return accepted;
        }

        public bool IsMinimizedOrGone(Window window)
        {
            if (!IsWindow(window.Handle)) { return true; }
            GetWindowThreadProcessId(window.Handle, out var pid);
            if (pid != window.ProcessId)
            {
                if (pid != 0 || !IsWindow(window.Handle)) { return true; }
                throw new InvalidOperationException("Terminal ownership lookup failed during minimization.");
            }
            return IsIconic(window.Handle);
        }
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    static extern int GetClassNameW(nint window, StringBuilder name, int maximum);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    static extern int GetWindowTextW(nint window, StringBuilder text, int maximum);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWindow(nint window);
}

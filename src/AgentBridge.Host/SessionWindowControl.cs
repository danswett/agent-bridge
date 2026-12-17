using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Attaching belongs in a disposable process: closing that console must never kill the host.
internal sealed class SessionWindowControl(Action<string> log)
{
    public async Task<ShowWindowResult> ShowAsync(SessionProcess target)
    {
        if (!OperatingSystem.IsWindows() || target is not { Id: > 0, StartedAt: { } created })
        { return new(ShowWindowOutcome.Refused, "the session has no verified Windows console process"); }
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "agent-bridge-host.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "--show-session-window", target.Id.ToString(CultureInfo.InvariantCulture), created.ToFileTime().ToString(CultureInfo.InvariantCulture) })
            { start.ArgumentList.Add(argument); }
            using var process = ProcessLaunch.Start(start) ?? throw new InvalidOperationException("the console window helper did not start");
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
                var errors = process.StandardError.ReadToEndAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
                await errors;
                return process.ExitCode == 0 && JsonSerializer.Deserialize<ShowWindowResult>(await output, ProtocolJson.Options) is { } result
                    ? result : new(ShowWindowOutcome.Failed, "the console window helper returned no outcome");
            }
            finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); } }
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or OperationCanceledException or JsonException)
        {
            log($"show session window failed: {e.GetType().Name}");
            return new(ShowWindowOutcome.Failed, "the console window helper failed or stopped responding");
        }
    }

    [SupportedOSPlatform("windows")]
    internal static ShowWindowResult Run(uint pid, long created)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == 0) { return new(ShowWindowOutcome.Refused, "the session process could not be verified"); }
        try
        {
            bool Current() => GetExitCodeProcess(process, out var code) && code == 259
                && GetProcessTimes(process, out var actual, out _, out _, out _) && actual == created;
            if (!Current()) { return new(ShowWindowOutcome.Refused, "the session process has ended or changed"); }
            FreeConsole();
            if (!AttachConsole(pid)) { return new(ShowWindowOutcome.Failed, "the session console could not be attached"); }
            ConsoleCancelEventHandler keepAlive = (_, e) => e.Cancel = true;
            Console.CancelKeyPress += keepAlive;
            try
            {
                var window = GetConsoleWindow();
                if (window == 0 || !Current()) { return new(ShowWindowOutcome.Refused, "the session console has ended"); }
                ShowWindow(window, 9);
                if (!Current() || !IsWindowVisible(window)) { return new(ShowWindowOutcome.Failed, "the session console could not be shown"); }
                return new(ShowWindowOutcome.Shown, SetForegroundWindow(window) ? null
                    : "the window is visible on the host machine; Windows kept the current foreground window, so select it in the taskbar");
            }
            finally { Console.CancelKeyPress -= keepAlive; FreeConsole(); }
        }
        finally { CloseHandle(process); }
    }

    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint process, out uint code);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(nint process, out long created, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll")] static extern nint GetConsoleWindow();
    [DllImport("user32.dll")] static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
}

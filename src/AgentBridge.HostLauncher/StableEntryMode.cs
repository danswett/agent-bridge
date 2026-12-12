using System.Diagnostics;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Processes;

namespace AgentBridge.HostLauncher;

public static class StableEntryMode
{
    internal static async Task<int?> RunGuardedAsync(string? image, string[] args, Action<string> log,
        Func<ProcessStartInfo, Task<int>>? run = null)
    {
        try
        {
            return await RunAsync(image ?? throw new InvalidOperationException("Missing launcher image path."),
                args, run).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            log($"stable-entry failed: {e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    public static async Task<int?> RunAsync(string image, string[] args, Func<ProcessStartInfo, Task<int>>? run = null)
    {
        image = Path.GetFullPath(image);
        var root = Path.GetDirectoryName(image)!;
        var entry = Path.GetFileName(image);
        if (entry is not ("AgentBridge.exe" or "agent-bridge-hostw.exe")
            || !File.Exists(Path.Combine(root, "Update.exe"))
            || SlotEntry.RootForPayload(root) is not null) { return null; }
        // Only the root copies bootstrap. A payload's ordinary hostw retains its supervisor role.
        // A slot launcher hands host.restart back as Switch (HostLauncherContract): the pointer is
        // read again and the active slot's launcher started, exactly once for each Switch, after
        // the old one has ended and its slot lease is let go.
        var resumed = false;
        while (true)
        {
            int code;
            using (var launch = SlotEntry.Resolve(root, entry))
            {
                var info = new ProcessStartInfo(launch.Executable)
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = launch.Directory
                };
                foreach (var arg in args) { info.ArgumentList.Add(arg); }
                if (entry == "agent-bridge-hostw.exe") { info.Environment[AgentBridge.Local.HostLauncherContract.StableEntryVariable] = resumed ? "switch" : "1"; }
                code = await (run ?? Start)(info).ConfigureAwait(false);
            }
            if (entry != "agent-bridge-hostw.exe" || code != AgentBridge.Local.HostLauncherContract.Switch) { return code; }
            resumed = true;
        }
    }

    static async Task<int> Start(ProcessStartInfo info)
    {
        using var child = ProcessLaunch.Start(info) ?? throw new InvalidOperationException("Stable entry did not start.");
        await child.WaitForExitAsync().ConfigureAwait(false);
        return child.ExitCode;
    }
}

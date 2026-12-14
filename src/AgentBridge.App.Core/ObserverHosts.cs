using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// U4 N3b of #6367 (no-restart-update-architecture.md section 5 steps 3-4): how the root observer asks, finds and starts
// this machine's processes for one switch. The old host is asked over its profile's pipe for host.restart naming the
// switch (it writes the baseline before it leaves, or refuses and stays); the root alias is started as a switch's
// (AGENT_BRIDGE_STABLE_ENTRY=switch, so its first slot launcher leaves the stop marker standing); the new pair is the one
// running from the transaction's slot (InstallProcesses); a process is alive unless its exit is proven. No caller yet.
public sealed class ObserverHosts(string root, string profileFolder, string profile, InstallProcesses install, Action<ProcessStartInfo>? start = null)
{
    public TimeSpan AskWait { get; init; } = TimeSpan.FromSeconds(5);

    public SwitchCompletion.Hosts For(UpdateTransaction.Record record) => new(
        ct => AskSwitchAsync(profileFolder, record, AskWait, ct),
        WriterIntent.Alive,
        () => (start ?? Start)(RootAliasStart(root, profile)),
        () => install.PairIn(record.Next.Slot.RelativePath));

    // host.restart for this switch: {"switch":{"transaction","generation"}}. A refusal (no baseline) is the host's error.
    public static async Task AskSwitchAsync(string profileFolder, UpdateTransaction.Record record, TimeSpan wait, CancellationToken ct)
    {
        await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(profileFolder), wait, ct);
        using var body = JsonSerializer.SerializeToDocument(new { @switch = new { transaction = record.Transaction, generation = record.Generation } });
        await channel.CallAsync(HostOps.Restart, body.RootElement).WaitAsync(wait, ct);
    }

    // The root alias as a logon task starts it (serve --profile), marked as started for a switch.
    public static ProcessStartInfo RootAliasStart(string root, string profile)
    {
        var info = new ProcessStartInfo(Path.Combine(Path.GetFullPath(root), OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetFullPath(root),
        };
        foreach (var arg in new[] { "serve", "--profile", profile }) { info.ArgumentList.Add(arg); }
        info.Environment[HostLauncherContract.StableEntryVariable] = "switch";
        return info;
    }

    static void Start(ProcessStartInfo info)
    {
        using var started = ProcessLaunch.Start(info) ?? throw new InvalidOperationException("the root alias did not start");
    }
}

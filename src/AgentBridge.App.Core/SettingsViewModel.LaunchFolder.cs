using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public sealed record LaunchFolderConsent(string Host, string Path, string Baseline)
{
    public string Text => $"Create and approve {Path} as the default Slipgates launch folder (the worktree parent), then open Copilot CLI there with standard permission prompts? "
        + "Agents can access this folder and its subfolders. Choosing Trust and remember this folder yourself on Launch makes Copilot CLI keep trusting it in future sessions; plain Trust lasts only for that session. "
        + "This does not grant device authorization, change permission defaults, or edit CLI trust. Cancel changes nothing.";
}

public sealed partial class SettingsViewModel
{
    public bool CanSetUpLaunchFolder => HostRunning && host.Can(HostOps.LaunchFolder) && !Busy
        && Status?.ReadOnly is null && Status?.AgentHaBridge is null;
    public event Action? LaunchFolderOpened;

    public async Task<LaunchFolderConsent?> PreviewLaunchFolderAsync()
    {
        LaunchFolderConsent? consent = null;
        if (!CanSetUpLaunchFolder) { return null; }
        await RunAsync(async () =>
        {
            var instance = host.HostInstance ?? throw new InvalidOperationException("The host is not known.");
            var preview = await host.CallAsync(HostOps.LaunchFolder, new { }, null, knownHost: true, onlyTo: instance, out _);
            consent = new(instance, preview.GetProperty("path").GetString()!, preview.GetProperty("baseline").GetString()!);
        });
        return consent;
    }

    public Task OpenLaunchFolderAsync(LaunchFolderConsent consent) => RunAsync(async () =>
    {
        if (!HostRunning || !host.Can(HostOps.LaunchFolder) || Status?.ReadOnly is not null || Status?.AgentHaBridge is not null)
        { throw new InvalidOperationException("Launch-folder setup is unavailable. Nothing was requested."); }
        var result = Received.Read<LaunchResult>(await host.CallAsync(HostOps.LaunchFolder,
            new { path = consent.Path, baseline = consent.Baseline, confirmed = true, request = Guid.NewGuid().ToString("D") },
            TimeSpan.FromSeconds(120), knownHost: true, onlyTo: consent.Host, out _));
        if (result.Outcome != LaunchOutcome.Started && (result.Outcome != LaunchOutcome.Unconfirmed || result.Trust is null))
        { throw new InvalidOperationException($"Launch-folder settings may have been saved. Copilot launch was not confirmed: {result.Reason}"); }
        LaunchFolderOpened?.Invoke();
    });
}

using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public sealed partial class SettingsViewModel
{
    string workspaceApprovalStatus = "";
    DateTimeOffset? workspaceApprovalRun;
    public bool CanApproveWorkspace => HostRunning && host.Can(HostOps.WorkspacesCapability) && !Busy && !AgentInstallInProgress
        && Status is { ReadOnly: null, AgentHaBridge: null };
    public string WorkspaceApprovalAvailability => !HostRunning ? "Connect the host on this machine to approve a project folder."
        : !host.Can(HostOps.WorkspacesCapability) ? "Update this machine's Windows app and host to approve folders here."
        : Status is not { ReadOnly: null, AgentHaBridge: null } ? "Folder approval is unavailable while this host is read-only. Review its status above."
        : Busy || AgentInstallInProgress ? "Wait for the current Settings action to finish before adding a folder." : "";
    public string WorkspaceApprovalStatus
    {
        get => workspaceApprovalStatus;
        private set => Set(ref workspaceApprovalStatus, value);
    }

    public const string WorkspaceApprovalScope = $"Approve only this exact folder for {Product.Name} to start sessions in. Subfolders are not included. This does not grant CLI folder trust, hook trust, Allow all permissions, or permission to answer trust prompts from another device.";
    public const string WorkspaceRestartGuidance = "Restart the host using Restart under Host on this machine when it is safe, then reload launch choices. Existing sessions are not restarted. Complete any CLI trust or permission prompts yourself.";
        public const string WorkspaceLiveGuidance = "The host applied it without a restart; reload launch choices to start a session there. Existing sessions are not restarted. Complete any CLI trust or permission prompts yourself.";

    public void WorkspaceApprovalFailed() => WorkspaceApprovalStatus = "The folder picker or approval dialog could not open. Close other dialogs and try again on this machine.";

    public bool ValidateWorkspaceApprovalPath(string path)
    {
        if (WorkspacePathDisplay.CanShow(path)) { return true; }
        WorkspaceApprovalStatus = AddFolderTexts.Unshowable;
        return false;
    }

    void RefreshWorkspaceApproval()
    {
        if (HostRunning && workspaceApprovalRun is { } run && Status?.StartedAt != run)
        {
            workspaceApprovalRun = null;
            WorkspaceApprovalStatus = "";
        }
    }

    // Called only after the person's picker and confirmation. The host reclassifies the local app;
    // no relay, script, config writer or automatic retry is used here.
    public Task ApproveWorkspaceAsync(string path, string? label)
    {
        if (!CanApproveWorkspace)
        {
            WorkspaceApprovalStatus = "Folder approval is unavailable. Use the local Windows app with a connected, writable host that supports project folders.";
            return Task.CompletedTask;
        }
        if (!ValidateWorkspaceApprovalPath(path)) { return Task.CompletedTask; }
        return RunAsync(async () =>
        {
            var run = Status?.StartedAt;
            workspaceApprovalRun = run;
            WorkspaceApprovalStatus = "Folder approval is not confirmed until the host replies. After a lost connection, you may add the same folder again; the host will report if it is already approved.";
            var reply = await host.CallAsync<WorkspaceApprovalReply>(HostOps.WorkspaceAdd, new { path, label });
            if (Status?.StartedAt != run) { return; }
            WorkspaceApprovalStatus = reply switch
            {
                { Result: "added", RestartRequired: true } => $"Folder approval saved. {WorkspaceRestartGuidance}",
                { Result: "added", RestartRequired: false } => $"Folder approved. {WorkspaceLiveGuidance}",
                { Result: "refused" } => reply.Code switch
                {
                    "already-approved" => $"This folder is already approved. If it is missing from launch choices, {WorkspaceRestartGuidance}",
                    "label-in-use" => "That label is already used. Add the folder again with a different label.",
                    "invalid-request" => "The host rejected the folder details. Add the folder again and replace the optional label with a simple name.",
                    "not-a-path" or "missing" => "The folder is unavailable. Choose an existing folder on this machine.",
                    "system-folder" => "System folders and drive roots cannot be approved. Choose a project folder.",
                    "not-local" => "Choose a folder on this machine's fixed drive, not a network or removable drive.",
                    "too-many" => "The host's approved-folder limit has been reached. No folder was added.",
                    "busy" => "Another change is in progress. No folder was added; try again after it finishes.",
                    "unwritable" or "config-unreadable" => "The host could not read or save its configuration. No folder approval was confirmed.",
                    "person-only" => "Only a person in the local Windows app may approve a folder.",
                    _ => "The host refused folder approval. No folder approval was confirmed.",
                },
                _ => "The host did not confirm folder approval. You may add the same folder again; the host will report if it is already approved.",
            };
            RefreshWorkspaceApproval();
        });
    }

    // RestartRequired stays null when the host omits it, so a bare "added" is not treated as confirmed.
    sealed record WorkspaceApprovalReply(string? Result = null, string? Code = null, bool? RestartRequired = null);
}

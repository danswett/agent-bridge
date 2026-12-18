using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData('\u202E')]
    [InlineData('\u200B')]
    [InlineData('\n')]
    [InlineData('\u2028')]
    [InlineData('\u2029')]
    [InlineData('\uE000')]
    public async Task Workspace_approval_refuses_paths_that_cannot_be_read_safely(char hidden)
    {
        await Connected();
        var path = @"C:\projects\repo" + hidden + "x";
        Assert.False(settings.ValidateWorkspaceApprovalPath(path));
        await settings.ApproveWorkspaceAsync(path, "Project");
        Assert.Equal(AddFolderTexts.Unshowable, settings.WorkspaceApprovalStatus);
        Assert.Empty(host.Sent(HostOps.WorkspaceAdd));
    }

    [Theory]
    [InlineData(1024, true)]
    [InlineData(1025, false)]
    public async Task Workspace_approval_limits_the_path_to_what_the_confirmation_can_show(int length, bool allowed)
    {
        await Connected();
        host.On(HostOps.WorkspaceAdd, _ => new { result = "added", restartRequired = true });
        var path = @"C:\projects\".PadRight(length, 'x');
        Assert.Equal(allowed, settings.ValidateWorkspaceApprovalPath(path));
        await settings.ApproveWorkspaceAsync(path, "Project");
        if (allowed)
        {
            Assert.StartsWith("Folder approval saved.", settings.WorkspaceApprovalStatus);
            Assert.Single(host.Sent(HostOps.WorkspaceAdd));
        }
        else
        {
            Assert.Equal(AddFolderTexts.Unshowable, settings.WorkspaceApprovalStatus);
            Assert.Empty(host.Sent(HostOps.WorkspaceAdd));
        }
    }

    [Fact]
    public async Task Workspace_approval_sends_only_the_confirmed_folder_and_label_without_restarting_or_trusting()
    {
        await Connected();
        host.On(HostOps.WorkspaceAdd, _ => new { result = "added", restartRequired = true });
        await settings.ApproveWorkspaceAsync(@"C:\projects\folder with spaces", "My project");
        var sent = Assert.Single(host.Sent(HostOps.WorkspaceAdd));
        Assert.Equal(["path", "label"], sent.EnumerateObject().Select(p => p.Name));
        Assert.Equal(@"C:\projects\folder with spaces", sent.GetProperty("path").GetString());
        Assert.Equal("My project", sent.GetProperty("label").GetString());
        Assert.StartsWith("Folder approval saved.", settings.WorkspaceApprovalStatus);
        Assert.Contains("Restart under Host on this machine", settings.WorkspaceApprovalStatus);
        Assert.Contains("reload launch choices", settings.WorkspaceApprovalStatus);
        Assert.DoesNotContain(host.Received, r => r.Op is HostOps.Restart or HostOps.Stop or HostOps.Settings or AgentBridge.Protocol.LaunchProtocol.Launch);
        Assert.True(settings.CanApproveWorkspace);
    }

    [Fact]
    public async Task Workspace_approval_from_a_live_host_asks_only_to_reload_launch_choices()
    {
        await Connected();
        host.On(HostOps.WorkspaceAdd, _ => new { result = "added", restartRequired = false });
        await settings.ApproveWorkspaceAsync(@"C:\projects\repo", null);
        Assert.Equal($"Folder approval saved. {SettingsViewModel.WorkspaceReadyGuidance}", settings.WorkspaceApprovalStatus);
        Assert.DoesNotContain("Restart under Host", settings.WorkspaceApprovalStatus);
    }

    [Theory]
    [InlineData("invalid-request", "simple name")]
    [InlineData("label-in-use", "different label")]
    [InlineData("already-approved", "already approved")]
    [InlineData("system-folder", "System folders")]
    [InlineData("not-local", "fixed drive")]
    [InlineData("busy", "Another change")]
    [InlineData("config-unreadable", "could not read or save")]
    [InlineData("person-only", "Only a person")]
    [InlineData("future-code", "refused")]
    public async Task Workspace_approval_refusals_are_actionable_and_never_report_success(string code, string words)
    {
        await Connected();
        host.On(HostOps.WorkspaceAdd, _ => new { result = "refused", code });
        await settings.ApproveWorkspaceAsync(@"C:\projects\repo", null);
        Assert.Contains(words, settings.WorkspaceApprovalStatus);
        Assert.DoesNotContain("approval saved", settings.WorkspaceApprovalStatus);
        Assert.Single(host.Sent(HostOps.WorkspaceAdd));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "read-only")]
    public async Task Workspace_approval_rechecks_the_host_after_the_persons_dialog(bool legacy, string? readOnly)
    {
        await ConnectedWith(FakeHost.StatusOf(agentHaBridge: legacy ? "legacy bridge" : null) with { ReadOnly = readOnly });
        Assert.False(settings.CanApproveWorkspace);
        Assert.Contains("read-only", settings.WorkspaceApprovalAvailability);
        await settings.ApproveWorkspaceAsync(@"C:\projects\repo", null);
        Assert.Empty(host.Sent(HostOps.WorkspaceAdd));
        Assert.Contains("unavailable", settings.WorkspaceApprovalStatus);
    }

    [Fact]
    public async Task Workspace_approval_is_unavailable_without_the_capability_or_connection()
    {
        await Connected();
        await connection.DisposeAsync();
        host.Capabilities.Remove(HostOps.WorkspacesCapability);
        connection = host.Connect(ui);
        settings = new SettingsViewModel(connection, manager, updater, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        await Connected();
        Assert.False(settings.CanApproveWorkspace);
        Assert.Contains("Update", settings.WorkspaceApprovalAvailability);
        await settings.ApproveWorkspaceAsync(@"C:\projects\repo", null);
        await host.StopAsync();
        await Wait.UntilAsync(() => !settings.HostRunning, "the host disconnected");
        Assert.False(settings.CanApproveWorkspace);
        Assert.Contains("Connect", settings.WorkspaceApprovalAvailability);
        await settings.ApproveWorkspaceAsync(@"C:\projects\repo", null);
        Assert.Empty(host.Sent(HostOps.WorkspaceAdd));
    }

    [Fact]
    public async Task Workspace_approval_prevents_overlapping_writes_and_does_not_retry_an_unconfirmed_response()
    {
        await Connected();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.WorkspaceAdd, async _ => { await FakeHost.Until(release.Task); return new { result = "added" }; });
        var first = settings.ApproveWorkspaceAsync(@"C:\projects\repo", null);
        try
        {
            await Wait.UntilAsync(() => host.Sent(HostOps.WorkspaceAdd).Count == 1, "folder approval");
            Assert.False(settings.CanApproveWorkspace);
            await settings.ApproveWorkspaceAsync(@"C:\projects\other", null);
        }
        finally { release.TrySetResult(); await first; }
        Assert.Single(host.Sent(HostOps.WorkspaceAdd));
        Assert.Contains("did not confirm", settings.WorkspaceApprovalStatus);
        Assert.DoesNotContain("approval saved", settings.WorkspaceApprovalStatus);
        Assert.True(settings.CanApproveWorkspace);
    }

    [Fact]
    public async Task Workspace_approval_shows_pipe_errors_without_claiming_success_or_retrying()
    {
        await Connected();
        host.On(HostOps.WorkspaceAdd, _ => throw new InvalidOperationException("person-only"));
        await settings.ApproveWorkspaceAsync(@"C:\projects\repo", null);
        Assert.NotNull(settings.Error);
        Assert.Contains("not confirmed", settings.WorkspaceApprovalStatus);
        Assert.Single(host.Sent(HostOps.WorkspaceAdd));
        Assert.True(settings.CanApproveWorkspace);
    }

    [Fact]
    public async Task Workspace_approval_clears_old_restart_guidance_when_the_host_has_restarted()
    {
        await Connected();
        host.On(HostOps.WorkspaceAdd, _ => new { result = "added", restartRequired = true });
        await settings.ApproveWorkspaceAsync(@"C:\projects\repo", null);
        await ConnectedWith(host.Status with { Settings = new(true, Name: "Renamed") });
        Assert.StartsWith("Folder approval saved.", settings.WorkspaceApprovalStatus);
        await ConnectedWith(host.Status with { StartedAt = host.Status.StartedAt.AddMinutes(1) });
        Assert.Equal("", settings.WorkspaceApprovalStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_approval_delayed_reply_applies_only_to_the_host_run_that_was_approved(bool restarted)
    {
        await Connected();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Held until released (the finally always does), not FakeHost.Until's Patience: on a starved runner the waits below can
        // outlast it, and the reply then lands before the reconnect it must follow (#8027).
        host.OnAsync(HostOps.WorkspaceAdd, async _ => { await release.Task; return new { result = "added", restartRequired = true }; });
        var approval = settings.ApproveWorkspaceAsync(@"C:\projects\repo", "Project");
        try
        {
            await Wait.UntilAsync(() => host.Sent(HostOps.WorkspaceAdd).Count == 1, "folder approval");
            await ConnectedWith(host.Status with { StartedAt = host.Status.StartedAt.AddMinutes(restarted ? 1 : 0) });
            if (restarted) { Assert.Equal("", settings.WorkspaceApprovalStatus); }
            else { Assert.Contains("not confirmed", settings.WorkspaceApprovalStatus); }
        }
        finally { release.TrySetResult(); await approval; }
        if (restarted)
        {
            Assert.Equal("", settings.WorkspaceApprovalStatus);
            await ConnectedWith(host.Status with { Settings = new(true, Name: "Renamed") });
            Assert.Equal("", settings.WorkspaceApprovalStatus);
        }
        else { Assert.StartsWith("Folder approval saved.", settings.WorkspaceApprovalStatus); }
        Assert.Single(host.Sent(HostOps.WorkspaceAdd));
        Assert.True(settings.CanApproveWorkspace);
    }
}

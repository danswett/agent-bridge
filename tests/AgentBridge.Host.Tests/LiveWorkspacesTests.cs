using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using Xunit;

// Phase 1 friction (Chief m111): a folder approved while the host runs is launchable at once; the launcher reads launch.workspaces live.
public sealed class LiveWorkspacesTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("live-ws-").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    string Config => Path.Combine(folder, HostSettings.FileName);

    void Approve(params string[] labels) => Write([.. labels.Select(l => (l, Dir(l)))]);

    void Write(params (string Label, string Path)[] workspaces) => File.WriteAllText(Config, "{\"launch\":{\"workspaces\":["
        + string.Join(",", workspaces.Select(w => $"{{\"label\":\"{w.Label}\",\"path\":\"{w.Path.Replace("\\", "\\\\")}\"}}")) + "]}}");

    string Dir(string label) => Directory.CreateDirectory(Path.Combine(folder, label)).FullName;

    LaunchService Launcher(LiveWorkspaces? live) => new(new DeliveryGate(), null!, null!, null!, null!, null!, null!,
        new LaunchServiceOptions
        {
            CopilotHome = ".", ClaudeHome = ".", CodexHome = ".",
            Config = LaunchConfig.Default with { Workspaces = [new("started", Dir("started"), false)] },
            CurrentWorkspaces = live is null ? null : live.Read,
        });

    static string[] Labels(LaunchService launcher) => launcher.FleetConfig.Workspaces.Select(w => w.Label).ToArray();

    [Fact]
    public void An_approval_or_removal_while_the_host_runs_applies_to_the_launcher_without_a_restart()
    {
        Approve("started");
        var launcher = Launcher(new LiveWorkspaces(folder, [new("started", Dir("started"), false)]));
        Assert.Equal(["started"], Labels(launcher));

        Approve("started", "repos");
        Assert.Equal(["started", "repos"], Labels(launcher));

        Approve("repos");
        Assert.Equal(["repos"], Labels(launcher));
    }

    [Fact]
    public void A_launch_folder_removed_after_setup_is_not_approved_again_by_the_launcher()
    {
        Approve("started", "Slipgates");
        var launcher = Launcher(new LiveWorkspaces(folder, [new("started", Dir("started"), false)]));
        launcher.ApplyLaunchFolder(new("Slipgates", Dir("Slipgates"), false));
        Assert.Equal(["started", "Slipgates"], Labels(launcher));
        Assert.Equal("Slipgates", launcher.FleetConfig.DefaultWorkspace);

        Approve("started");
        Assert.Equal(["started"], Labels(launcher));
        Assert.NotEqual("Slipgates", launcher.FleetConfig.DefaultWorkspace);
    }

    [Fact]
    public void A_removed_launch_folder_never_makes_a_later_workspace_of_the_same_label_the_default()
    {
        Approve("started", "Slipgates");
        var launcher = Launcher(new LiveWorkspaces(folder, [new("started", Dir("started"), false)]));
        launcher.ApplyLaunchFolder(new("Slipgates", Dir("Slipgates"), false));
        Assert.Equal("Slipgates", launcher.FleetConfig.DefaultWorkspace);

        Write(("started", Dir("started")), ("Slipgates", Dir("other")));
        Assert.NotEqual("Slipgates", launcher.FleetConfig.DefaultWorkspace);
    }

    [Fact]
    public void A_launch_folder_seen_removed_is_not_made_the_default_again_by_a_later_approval()
    {
        Approve("started", "Slipgates");
        var launcher = Launcher(new LiveWorkspaces(folder, [new("started", Dir("started"), false)]));
        launcher.ApplyLaunchFolder(new("Slipgates", Dir("Slipgates"), false));
        Assert.Equal("Slipgates", launcher.FleetConfig.DefaultWorkspace);

        Approve("started");
        Assert.NotEqual("Slipgates", launcher.FleetConfig.DefaultWorkspace);
        Approve("started", "Slipgates");
        Assert.NotEqual("Slipgates", launcher.FleetConfig.DefaultWorkspace);
    }

    // #5156 review: right after setup the live list can still be the one read before the save; the launch must still find the folder.
    [Fact]
    public void A_launch_folder_not_yet_in_a_stale_live_list_is_still_offered_and_the_default()
    {
        Approve("started");
        var launcher = Launcher(new LiveWorkspaces(folder, [new("started", Dir("started"), false)]));
        launcher.ApplyLaunchFolder(new("Slipgates", Dir("Slipgates"), false));
        Assert.Equal(["started", "Slipgates"], Labels(launcher));
        Assert.Equal("Slipgates", launcher.FleetConfig.DefaultWorkspace);
        Approve("started", "Slipgates");
        Assert.Equal("Slipgates", launcher.FleetConfig.DefaultWorkspace);
        Approve("started");
        Assert.Equal(["started"], Labels(launcher));
    }

    [Fact]
    public void A_broken_or_deleted_file_keeps_the_last_list_read()
    {
        Approve("started", "repos");
        var live = new LiveWorkspaces(folder, []);
        Assert.Equal(["started", "repos"], live.Read().Select(w => w.Label));

        File.WriteAllText(Config, "{ not json");
        Assert.Equal(["started", "repos"], live.Read().Select(w => w.Label));

        File.WriteAllText(Config, "{\"launch\":{\"permissions\":\"alow\",\"workspaces\":[]}}");
        Assert.Equal(["started", "repos"], live.Read().Select(w => w.Label));

        File.Delete(Config);
        Assert.Equal(["started", "repos"], live.Read().Select(w => w.Label));

        Approve("repos");
        Assert.Equal(["repos"], live.Read().Select(w => w.Label));
    }

    [Fact]
    public void Without_a_live_reader_the_launcher_keeps_its_start_list()
    {
        Approve("started", "repos");
        Assert.Equal(["started"], Labels(Launcher(null)));
    }
}

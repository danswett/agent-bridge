using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// #8951: a launch records the lifecycle class it claimed (manual when none) and its end-when-idle; a resume or restore keeps the
// recorded class and never ends when idle.
public sealed partial class LaunchFlowTests
{
    [Theory]
    [InlineData("reviewer-once", true, "reviewer-once", true)]
    [InlineData("persistent", null, "persistent", false)]
    [InlineData(null, null, "manual", false)]
    public async Task A_launch_records_its_claimed_lifecycle_class_and_keeps_it_across_a_host_restart(string? claimed, bool? endWhenIdle, string recorded, bool ends)
    {
        var result = await Launcher(Config()).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App",
            Lifecycle = claimed, EndWhenIdle = endWhenIdle }, "phone");
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        var process = source.ProcessOf(result.Session!)!;
        Assert.Equal(new LaunchLifecycle(recorded, ends), Launcher(Config()).LifecycleOf(result.Session!, process));
    }

    [Theory]
    [InlineData(true, "builder-assignment", "builder-assignment")]
    [InlineData(false, "builder-assignment", "builder-assignment")]
    [InlineData(false, null, "manual")]   // an older host's record: unknown, so the resume is protected
    public async Task A_resume_or_restore_keeps_the_recorded_lifecycle_class_and_never_ends_when_idle(bool restore, string? stored, string expected)
    {
        Resumable(FleetId, app, "A builder");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(f.Root, "profile")).FullName, "launch-provenance.json"), System.Text.Json.JsonSerializer.Serialize(
            new Dictionary<Guid, object> { [Guid.NewGuid()] = new { session = FleetId, process = new { id = 4242, startedAt = DateTimeOffset.Parse("2026-11-23T00:00:00Z") }, lifecycle = stored, endWhenIdle = true } },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        var launcher = Launcher(Config());

        var result = restore
            ? await launcher.ResumeAsync(new ResumeAsk(FleetId, AgentKind.Copilot,
                new RestoreLaunch("copilot", "App", null, null, null, null, null, LaunchProtocol.Ask), RestoreRecorder.RestorePrincipal))
            : await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Resume = FleetId }, "phone");

        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.Equal(new LaunchLifecycle(expected, false), launcher.LifecycleOf(FleetId, source.ProcessOf(FleetId)));
    }
}
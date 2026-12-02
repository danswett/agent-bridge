using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using Xunit;

public sealed class HostConfigWriteFenceTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-config-fence-").FullName;
    string PathName => Path.Combine(folder, HostSettings.FileName);
    public void Dispose() => Directory.Delete(folder, true);

    [Theory]
    [InlineData("absent"), InlineData("held"), InlineData("read-only")]
    public void Reading_fleet_workers_needs_no_writer_lease(string lease)
    {
        if (lease == "read-only" && !OperatingSystem.IsWindows()) { return; }
        var work = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;
        var before = JsonSerializer.Serialize(new { version = 1,
            launch = new { workspaces = new[] { new { path = work, fleetWorkers = true } } } });
        File.WriteAllText(PathName, before);
        var lockPath = PathName + ".lock";
        using var held = lease == "held" ? HostConfigFile.Lock(folder) : null;
        if (lease == "read-only")
        {
            File.WriteAllText(lockPath, "");
            File.SetAttributes(lockPath, FileAttributes.ReadOnly);
        }
        var logged = new List<string>();
        try
        {
            var result = FleetWorkerSettings.Handle(folder, JsonSerializer.SerializeToElement(new { workspace = work }), logged.Add);
            Assert.True(JsonSerializer.SerializeToElement(result).GetProperty("value").GetBoolean());
            Assert.Equal(before, File.ReadAllText(PathName));
            Assert.Equal(lease != "absent", File.Exists(lockPath));
            Assert.Empty(logged);
        }
        finally
        {
            if (lease == "read-only") { File.SetAttributes(lockPath, FileAttributes.Normal); }
        }
    }

    [Theory]
    [InlineData("cli-set"), InlineData("cli-remove"), InlineData("app")]
    [InlineData("workspace-add"), InlineData("workspace-remove")]
    [InlineData("fleet-workers")]
    public async Task Existing_writers_refuse_without_changing_config_when_another_writer_holds_the_file_lease(string writer)
    {
        var work = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;
        var added = Directory.CreateDirectory(Path.Combine(folder, "new")).FullName;
        var before = JsonSerializer.Serialize(new { version = 1, name = "before",
            launch = new { workspaces = new[] { new { path = work, label = "work" } } } });
        File.WriteAllText(PathName, before);
        var baseline = WorkspaceApproval.List(folder).Baseline;
        using (HostConfigFile.Lock(folder))
        {
            await Task.Run(() =>
            {
                using var error = new StringWriter();
                switch (writer)
                {
                    case "cli-set":
                        Assert.Equal(1, ConfigCommands.Run(["config", "set", "agentMessaging.laneDelivery", "true"], folder, TextWriter.Null, error));
                        Assert.NotEqual("", error.ToString());
                        break;
                    case "cli-remove":
                        Assert.Equal(1, ConfigCommands.Run(["workspace", "remove", "work"], folder, TextWriter.Null, error));
                        Assert.NotEqual("", error.ToString());
                        break;
                    case "app":
                        Assert.Throws<IOException>(() => HostConfigFile.Patch(folder, null, "after"));
                        break;
                    case "workspace-add":
                        Assert.Equal(WorkspaceApproval.Unwritable, WorkspaceApproval.Add(folder, added, "new", false, _ => false).Code);
                        break;
                    case "fleet-workers":
                        var data = JsonSerializer.SerializeToElement(new { workspace = work, fleetWorkers = true });
                        var refusal = Assert.Throws<InvalidOperationException>(() => FleetWorkerSettings.Handle(folder, data, _ => { }));
                        Assert.Contains("could not be read or saved", refusal.Message);
                        break;
                    default:
                        Assert.Equal(WorkspaceApproval.Unwritable, WorkspaceApproval.Remove(folder, work, baseline).Code);
                        break;
                }
            });
            Assert.Equal(before, File.ReadAllText(PathName));
        }
    }

    [Fact]
    public void Releasing_a_lease_keeps_the_existing_person_writers_usable_and_preserves_other_choices()
    {
        using (HostConfigFile.Lock(folder)) { }
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.laneDelivery", "true"], folder, TextWriter.Null, TextWriter.Null));
        HostConfigFile.Patch(folder, null, "fixture");
        var work = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;
        Assert.Equal(WorkspaceApproval.Added, WorkspaceApproval.Add(folder, work, "work", false, _ => false).Code);
        var fleet = FleetWorkerSettings.Handle(folder, JsonSerializer.SerializeToElement(new { workspace = work, fleetWorkers = true }), _ => { });
        Assert.True(JsonSerializer.SerializeToElement(fleet).GetProperty("value").GetBoolean());
        Assert.Equal(0, ConfigCommands.Run(["workspace", "remove", "work"], folder, TextWriter.Null, TextWriter.Null));
        var root = JsonNode.Parse(File.ReadAllText(PathName))!;
        Assert.Equal("fixture", root["name"]!.GetValue<string>());
        Assert.True(root["agentMessaging"]!["laneDelivery"]!.GetValue<bool>());
        Assert.Empty(root["launch"]!["workspaces"]!.AsArray());
    }
}

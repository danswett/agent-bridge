using AgentBridge.App.Core;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using Xunit;

public sealed class SupervisorStartTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-supstart-" + Guid.NewGuid().ToString("N"));
    readonly FakeTasks tasks = new();

    public SupervisorStartTests()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, SupervisorContract.Launcher), "");
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    string Ensure(bool running = false) => SupervisorStart.Ensure(root, tasks, @"HOST\person", "S-1-5-21-1", _ => running);

    [Fact]
    public void Until_the_owner_is_the_supervisor_no_task_is_registered_or_run()
    {
        Ensure();
        File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), """{"Owner":"app"}""");
        Ensure();
        Assert.Empty(tasks.Registered);
        Assert.Empty(tasks.Ran);
    }

    [Fact]
    public void Owned_it_registers_the_roots_supervise_task_once_and_runs_it_only_when_none_runs()
    {
        File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), """{"Owner":"supervisor"}""");
        var name = SupervisorStart.TaskName(root, "S-1-5-21-1");
        Assert.Equal("supervisor: started", Ensure());
        var xml = Assert.Single(tasks.Registered).Value;
        Assert.Contains(Path.Combine(root, SupervisorContract.Launcher), xml, StringComparison.Ordinal);
        Assert.Contains("<Arguments>supervise</Arguments>", xml, StringComparison.Ordinal);
        Assert.Equal([name], tasks.Ran);

        Assert.Equal("supervisor: running", Ensure(running: true));
        tasks.Registered[name] = "kept";
        Ensure();
        Assert.Equal("kept", tasks.Registered[name]);
        Assert.Equal([name, name], tasks.Ran);

        // One per user and root.
        Assert.NotEqual(name, SupervisorStart.TaskName(root, "S-1-5-21-2"));
        Assert.NotEqual(name, SupervisorStart.TaskName(root + "2", "S-1-5-21-1"));
        Assert.Equal(name, SupervisorStart.TaskName(root.ToUpperInvariant() + Path.DirectorySeparatorChar, "S-1-5-21-1"));
    }

    [Fact]
    public void Owned_without_its_launcher_nothing_is_registered()
    {
        File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), """{"Owner":"supervisor"}""");
        File.Delete(Path.Combine(root, SupervisorContract.Launcher));
        Assert.Contains("not there", Ensure(), StringComparison.Ordinal);
        Assert.Empty(tasks.Registered);
    }
}

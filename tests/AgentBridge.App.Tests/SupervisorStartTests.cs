using System.Xml.Linq;
using AgentBridge.App.Core;
using AgentBridge.HostLauncher;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using Xunit;

// How the supervisor is started (#8401): its own sign-in task per user and root, put right and run by the app and by
// every hostw serve of a supervisor-owned root; nothing at all until update-owner.json names the supervisor.
public sealed class SupervisorStartTests : IDisposable
{
    const string Me = @"HOST\person", Sid = "S-1-5-21-1";
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-supstart-" + Guid.NewGuid().ToString("N"));
    readonly FakeTasks tasks = new();

    public SupervisorStartTests()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, SupervisorContract.Launcher), "");
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    string Name => SupervisorStart.TaskName(root, Sid);

    string Ensure(bool running = false) => SupervisorStart.Ensure(root, tasks, Me, Sid, _ => running);

    bool Verified() => SupervisorStart.Verified(root, tasks, Me, Sid);

    void Own() => File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), """{"Owner":"supervisor"}""");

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
    public void Owned_it_registers_the_roots_supervise_task_and_runs_it_only_when_none_runs()
    {
        Own();
        Assert.Equal("supervisor: started", Ensure());
        var xml = Assert.Single(tasks.Registered).Value;
        Assert.Contains(Path.Combine(root, SupervisorContract.Launcher), xml, StringComparison.Ordinal);
        Assert.Contains("<Arguments>supervise</Arguments>", xml, StringComparison.Ordinal);
        Assert.Equal([Name], tasks.Ran);
        Assert.True(Verified());

        Assert.Equal("supervisor: running", Ensure(running: true));
        Assert.Equal([Name], tasks.Ran);

        // One per user and root.
        Assert.NotEqual(Name, SupervisorStart.TaskName(root, "S-1-5-21-2"));
        Assert.NotEqual(Name, SupervisorStart.TaskName(root + "2", Sid));
        Assert.Equal(Name, SupervisorStart.TaskName(root.ToUpperInvariant() + Path.DirectorySeparatorChar, Sid));
    }

    // Copilot on #8783: a supervisor started before its task existed still gets one, so it comes back after a sign-out.
    [Fact]
    public void A_running_supervisor_whose_task_is_missing_or_wrong_still_gets_it_put_right_and_is_not_run_again()
    {
        Own();
        Assert.Contains("put right", Ensure(running: true), StringComparison.Ordinal);
        Assert.True(Verified());
        tasks.Registered[Name] = "not xml";
        Ensure(running: true);
        Assert.True(Verified());
        Assert.Empty(tasks.Ran);
    }

    [Fact]
    public void Owned_without_its_launcher_nothing_is_registered()
    {
        Own();
        File.Delete(Path.Combine(root, SupervisorContract.Launcher));
        Assert.Contains("not there", Ensure(), StringComparison.Ordinal);
        Assert.Empty(tasks.Registered);
    }

    // Copilot on #8783 and #8804: only a task that starts this user's unelevated supervisor at this user's sign-in counts,
    // and one Task Scheduler cannot read is not verified rather than an exception.
    [Fact]
    public void Its_task_is_verified_only_as_Ensure_registers_it()
    {
        Own();
        Ensure();
        var xml = tasks.Registered[Name];
        string Set(string parent, string element, string value)
        {
            var doc = XDocument.Parse(xml);
            doc.Descendants().Single(e => e.Name.LocalName == element && e.Parent!.Name.LocalName == parent).Value = value;
            return doc.ToString();
        }
        tasks.Registered[Name] = Set("LogonTrigger", "UserId", Sid);
        Assert.True(Verified());
        foreach (var broken in new[]
        {
            Set("LogonTrigger", "Enabled", "false"),
            Set("Settings", "Enabled", "false"),
            Set("LogonTrigger", "UserId", @"HOST\someone-else"),
            Set("Principal", "UserId", @"HOST\someone-else"),
            Set("Principal", "RunLevel", "HighestAvailable"),
            Set("Principal", "LogonType", "Password"),
            Set("Exec", "Arguments", "serve"),
            Set("Exec", "Command", Path.Combine(root, "other.exe")),
            xml.Replace("LogonTrigger", "BootTrigger", StringComparison.Ordinal),
        })
        {
            tasks.Registered[Name] = broken;
            Assert.False(Verified());
        }
        tasks.Registered[Name] = xml;
        tasks.XmlFails.Add(Name);
        Assert.False(Verified());
    }

    // A slot's hostw serve brings the supervisor up only once the supervisor owns the root; a failure is logged and never
    // stops the host.
    [Fact]
    public void A_hostw_serve_ensures_the_supervisor_only_once_it_owns_the_root()
    {
        var slot = Directory.CreateDirectory(Path.Combine(root, "slots", "1.2.3-ab")).FullName;
        var asked = new List<string>();
        var logged = new List<string>();
        Func<string, string> ensure = r => { asked.Add(r); return "supervisor: started"; };
        SupervisorMode.EnsureSupervisor(slot, ["serve", "--profile", "p"], logged.Add, ensure);
        Assert.Empty(asked);

        Own();
        SupervisorMode.EnsureSupervisor(slot, ["status"], logged.Add, ensure);
        SupervisorMode.EnsureSupervisor(Path.Combine(root, "elsewhere"), ["serve"], logged.Add, ensure);
        Assert.Empty(asked);
        SupervisorMode.EnsureSupervisor(slot, ["serve", "--profile", "p"], logged.Add, ensure);
        Assert.Equal([Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))], asked);
        SupervisorMode.EnsureSupervisor(slot, ["serve"], logged.Add, _ => throw new System.Runtime.InteropServices.COMException("no task"));
        Assert.Equal(["supervisor: started", "supervisor: not started: no task"], logged);
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// How the supervisor (#8401 S3) is started: its own logon task per user and root, which runs the root's
// agent-bridge-hostw supervise at sign-in, and which the app runs when it finds no supervisor. Task Scheduler starts it
// outside any host's job, so stopping a host never ends it. Until the root's update-owner.json names the supervisor,
// nothing here registers, runs or changes anything.
public static class SupervisorStart
{
    public static string TaskName(string root, string userSid) =>
        $"AgentBridgeSupervisor_{Hash(userSid)}_{Hash(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant())}";

    // The installed app's start (Windows): as this person, through Task Scheduler.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static string Ensure(string root)
    {
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        return Ensure(root, new WindowsLogonTasks(), me.Name, me.User?.Value ?? Environment.UserName);
    }

    // What was done, for the log. running: whether this user's supervisor for the root is up (Running, unless a test
    // says).
    public static string Ensure(string root, ILogonTasks tasks, string userId, string userSid, Func<string, bool>? running = null)
    {
        if (!UpdateOwner.Supervisor(root)) { return "supervisor: not started, since the update owner is not the supervisor"; }
        if ((running ?? Running)(root)) { return "supervisor: running"; }
        var launcher = Path.Combine(root, SupervisorContract.Launcher);
        if (!File.Exists(launcher)) { return $"supervisor: not started, since {launcher} is not there"; }
        var name = TaskName(root, userSid);
        if (!tasks.Exists(name))
        {
            tasks.Register(name, LogonTaskXml.Build(userId, launcher, ["supervise"],
                $"{Product.Name} supervisor: starts this installation's hosts and will install its updates."));
        }
        tasks.Run(name);
        return "supervisor: started";
    }

    // Whether this user's supervisor task for the root is registered as Ensure registers it: an enabled task, an enabled sign-in trigger
    // and the root's launcher running supervise. Until it is, no profile's own task loses its trigger (S3c), so a
    // sign-in always starts the hosts one way or the other.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool Verified(string root)
    {
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        return Verified(root, new WindowsLogonTasks(), me.User?.Value ?? Environment.UserName);
    }

    public static bool Verified(string root, ILogonTasks tasks, string userSid)
    {
        try
        {
            if (tasks.Xml(TaskName(root, userSid)) is not { } xml) { return false; }
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var task = XDocument.Parse(xml);
            // A task disabled as a whole never runs, whatever its trigger says: both must be enabled.
            var taskEnabled = (string?)task.Root?.Element(ns + "Settings")?.Element(ns + "Enabled") != "false";
            var signIn = taskEnabled && task.Descendants(ns + "LogonTrigger").Any(t => (string?)t.Element(ns + "Enabled") != "false");
            var exec = task.Descendants(ns + "Exec").FirstOrDefault();
            var command = ((string?)exec?.Element(ns + "Command"))?.Trim().Trim('"');
            var launcher = Path.Combine(root, SupervisorContract.Launcher);
            return signIn && command is not null && (string?)exec!.Element(ns + "Arguments") == "supervise"
                && string.Equals(Path.GetFullPath(command), Path.GetFullPath(launcher), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is System.Xml.XmlException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    // The supervisor holds its mutex for as long as it runs (SupervisorMode).
    public static bool Running(string root)
    {
        if (!Mutex.TryOpenExisting(SupervisorContract.MutexName(root), out var held)) { return false; }
        held.Dispose();
        return true;
    }

    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 4).ToLowerInvariant();
}

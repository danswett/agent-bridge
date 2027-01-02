using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// How the update supervisor (#8401, docs/protocol/v1-supervisor.md) is started: its own sign-in task per user and root,
// which runs the root's agent-bridge-hostw supervise, and which the app and every hostw serve run when they find no
// supervisor. Task Scheduler starts it outside any host's job, so ending a host never ends it. Until the root's
// update-owner.json names the supervisor, nothing here registers, runs or reads anything else.
public static class SupervisorStart
{
    static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public static string TaskName(string root, string userSid) =>
        $"AgentBridgeSupervisor_{Hash(userSid)}_{Hash(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant())}";

    // As this person, through Task Scheduler.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static string Ensure(string root)
    {
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        return Ensure(root, new WindowsLogonTasks(), me.Name, me.User?.Value ?? Environment.UserName);
    }

    // What was done, for the log. The task is put right whether or not a supervisor runs now (Copilot on #8783: one started
    // directly before its task existed would otherwise never get one, and not come back after a sign-out); it is run only
    // when none runs. running: whether this user's supervisor for the root is up (Running, unless a test says).
    public static string Ensure(string root, ILogonTasks tasks, string userId, string userSid, Func<string, bool>? running = null)
    {
        if (!UpdateOwner.Supervisor(root)) { return "supervisor: not started, since the update owner is not the supervisor"; }
        var launcher = Path.Combine(root, SupervisorContract.Launcher);
        if (!File.Exists(launcher)) { return $"supervisor: not started, since {launcher} is not there"; }
        var name = TaskName(root, userSid);
        var registered = !Verified(root, tasks, userId, userSid);
        if (registered)
        {
            tasks.Register(name, LogonTaskXml.Build(userId, launcher, ["supervise"],
                $"{Product.Name} supervisor: starts this installation's hosts and installs its updates."));
        }
        if ((running ?? Running)(root)) { return registered ? "supervisor: running; its sign-in task was put right" : "supervisor: running"; }
        tasks.Run(name);
        return "supervisor: started";
    }

    // Whether this user's supervisor task for the root is as Ensure registers it, so a sign-in starts it: the task and a
    // sign-in trigger for this user enabled, run as this user with an interactive token and least privilege (an elevated
    // supervisor refuses to run), and its one action the root's launcher with supervise (Copilot on #8783, #8804). A task
    // that cannot be read, Task Scheduler's own failures included, is not verified.
    public static bool Verified(string root, ILogonTasks tasks, string userId, string userSid)
    {
        bool Me(XElement? e) => (string?)e is { } who && (Same(who, userId) || Same(who, userSid));
        try
        {
            if (tasks.Xml(TaskName(root, userSid)) is not { } xml || XDocument.Parse(xml).Root is not { } task) { return false; }
            var enabled = (string?)task.Element(Ns + "Settings")?.Element(Ns + "Enabled") != "false";
            // A sign-in trigger that names no user fires at every user's, this one's too.
            var signIn = task.Descendants(Ns + "LogonTrigger").Any(t => (string?)t.Element(Ns + "Enabled") != "false"
                && (t.Element(Ns + "UserId") is not { } user || Me(user)));
            var asMe = task.Descendants(Ns + "Principal").ToList() is [var p] && Me(p.Element(Ns + "UserId"))
                && (string?)p.Element(Ns + "LogonType") == "InteractiveToken" && (string?)p.Element(Ns + "RunLevel") == "LeastPrivilege";
            var runs = task.Element(Ns + "Actions")?.Elements().ToList() is [var exec] && exec.Name == Ns + "Exec"
                && (string?)exec.Element(Ns + "Arguments") == "supervise"
                && ((string?)exec.Element(Ns + "Command"))?.Trim().Trim('"') is { } command
                && string.Equals(Path.GetFullPath(command), Path.GetFullPath(Path.Combine(root, SupervisorContract.Launcher)), StringComparison.OrdinalIgnoreCase);
            return enabled && signIn && asMe && runs;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return false; }
    }

    // The supervisor holds its mutex for as long as it runs (SupervisorMode).
    public static bool Running(string root)
    {
        if (!Mutex.TryOpenExisting(SupervisorContract.MutexName(root), out var held)) { return false; }
        held.Dispose();
        return true;
    }

    static bool Same(string a, string b) => string.Equals(a.Trim(), b, StringComparison.OrdinalIgnoreCase);

    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 4).ToLowerInvariant();
}

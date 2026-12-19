using System.Security.Cryptography;
using System.Text;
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

    // The supervisor holds its mutex for as long as it runs (SupervisorMode).
    public static bool Running(string root)
    {
        if (!Mutex.TryOpenExisting(SupervisorContract.MutexName(root), out var held)) { return false; }
        held.Dispose();
        return true;
    }

    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 4).ToLowerInvariant();
}

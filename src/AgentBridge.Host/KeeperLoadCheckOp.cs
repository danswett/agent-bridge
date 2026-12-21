using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Inbox.Launch;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Headless resume (#7992): the keeper.load-check pipe op, the fence at the keeper's ACP session/load, which takes no lock. Convert to headless
// checked for another holder before the keeper was spawned (LaunchService.ResumeOneAsync); one that resumed the session since, while the
// keeper started its runtime and initialized it, would split one conversation. So just before session/load the keeper asks again. The
// keeper is identified by the pipe as for keeper.session and must be the one registered for the request; the session is the launch row's,
// never the keeper's word. runtime names the keeper's own `copilot --acp` child, which must be the keeper's child and is no other holder
// (nor its launcher or self-relaunch, ISessionSource.OtherHolder). Anything the host cannot read is refused "holders-unknown"; the keeper
// fails the resume closed on any refusal. The headless switch admits new launches only (session-adoption.md): while it is off a keeper
// registered for an admitted session still passes every check here, so that session recovers after an update.
public sealed class KeeperLoadCheckOp(Func<bool> enabled, Func<HeadlessLaunch?> launch, ISessionSource sessions, Func<IProtocolChannel, KeeperProcess?>? client = null,
    Func<int, (int? Parent, DateTimeOffset? StartedAt)>? process = null)
{
    public const string Op = "keeper.load-check";
    public const string HoldersUnknown = "holders-unknown";

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? KeeperRegisterOp.PipeClient;
    readonly Func<int, (int? Parent, DateTimeOffset? StartedAt)> process = process ?? Read;

    public object Handle(IProtocolChannel channel, JsonElement data)
    {
        if (launch() is not { } headless)
        {
            return enabled() ? Refused("unavailable", "headless launch is not available on this host yet")
                : Refused(KeeperRegisterOp.HeadlessOff, "agents.headless.copilot is off on this host");
        }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 2
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || !data.TryGetProperty("runtime", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var runtime) || runtime <= 0)
        {
            return Refused("bad-argument", "keeper.load-check takes exactly a request and a runtime");
        }
        if (this.client(channel) is not { } keeper) { return Refused(KeeperRegistration.NotSpawned, "the keeper process could not be read"); }
        var (session, refused) = headless.Loading(request, keeper.Identity);
        if (session is null) { return Refused(refused ?? "no-session", "the load check was refused"); }
        // A pid is reused only once its process has gone; the keeper is live on this pipe, so a process started no earlier than it whose
        // parent has its pid is its child.
        if (runtime == keeper.Pid || process(runtime) is not { Parent: { } parent, StartedAt: { } started } || parent != keeper.Pid || started < keeper.StartedAt)
        {
            return Refused(HoldersUnknown, "the keeper's runtime could not be read");
        }
        string? holder;
        try { holder = sessions.OtherHolder(session, new HashSet<SessionProcess> { new(runtime, started) }); }
        catch (Exception e) when (e is not OutOfMemoryException) { holder = HoldersUnknown; }
        return holder is null ? new { result = "clear" } : Refused(holder, "another runtime may hold the session");
    }

    static (int? Parent, DateTimeOffset? StartedAt) Read(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            var started = new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero);
            var parent = AgentBridge.Hooks.Ancestry.ParentOf(pid);
            // The same process still, so the parent read is its own and not a later process's given the same pid.
            using var again = Process.GetProcessById(pid);
            return new DateTimeOffset(again.StartTime.ToUniversalTime(), TimeSpan.Zero) == started ? (parent, started) : (null, null);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { return (null, null); }
    }

    static object Refused(string reason, string message) => new { result = "refused", reason, message };
}
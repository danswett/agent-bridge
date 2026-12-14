using System.Text.Json;
using AgentBridge.Inbox.Launch;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// L3 of headless launch (inbox-contract §6, agreed with MESSAGING Dec 13 17:57): the keeper.session pipe op. After ACP session/new the keeper
// names its session before any prompt; the host takes it only from the keeper registered for that request, identified by the pipe as for
// keeper.register, and persists the session's input as inbox-owned (HeadlessLaunch.CommitSession) before acking. A refusal means the keeper
// ends its runtime. Publishing the session with its launch provenance is composed with the headless launch path; until then a host with
// agents.headless.copilot on refuses "unavailable". DARK.
public sealed class KeeperSessionOp(Func<bool> enabled, Func<HeadlessLaunch?> launch, Func<IProtocolChannel, KeeperProcess?>? client = null,
    Action<Guid, string>? committed = null)
{
    public const string Op = "keeper.session";

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? KeeperRegisterOp.PipeClient;

    public object Handle(IProtocolChannel channel, JsonElement data)
    {
        if (!enabled()) { return Refused(KeeperRegisterOp.HeadlessOff, "agents.headless.copilot is off on this host"); }
        if (launch() is not { } headless) { return Refused("unavailable", "headless launch is not available on this host yet"); }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 2
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || !data.TryGetProperty("session", out var s) || s.ValueKind != JsonValueKind.String || s.GetString() is not { } session)
        {
            return Refused("bad-argument", "keeper.session takes exactly a request and a session");
        }
        if (this.client(channel) is not { } keeper) { return Refused(KeeperRegistration.NotSpawned, "the keeper process could not be read"); }
        var refused = headless.CommitSession(request, keeper.Identity, session);
        if (refused is not null) { return Refused(refused, "the session was refused"); }
        // L3c-2: the launch waiting for this keeper learns its session (HeadlessLauncher), after the session is inbox-owned.
        committed?.Invoke(request, session);
        return new { result = "committed" };
    }

    static object Refused(string reason, string message) => new { result = "refused", reason, message };
}

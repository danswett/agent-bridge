using System.Text.Json;
using AgentBridge.Inbox.Launch;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// L3 of headless launch (inbox-contract §6, agreed with MESSAGING Dec 13 17:57): the keeper.session pipe op. After ACP session/new the keeper
// names its session before any prompt; the host takes it only from the keeper registered for that request, identified by the pipe as for
// keeper.register, and persists the session's input as inbox-owned (HeadlessLaunch.CommitSession) before acking. A refusal means the keeper
// ends its runtime. agents.headless.copilot admits new launches only (session-adoption.md section 4): an admitted keeper names, and
// re-names after a host restart, its session while it is off. Until the path is composed the op refuses, naming the setting while it is off.
public sealed class KeeperSessionOp(Func<bool> enabled, Func<HeadlessLaunch?> launch, Func<IProtocolChannel, KeeperProcess?>? client = null,
    Action<Guid, string>? committed = null, Action<Guid, string>? refusedNaming = null, Func<Guid, Func<string?>, string?>? claim = null)
{
    public const string Op = "keeper.session";
    // The store's refusal of a keeper naming another session than the one it named (InboxStore.NameSession).
    public const string SessionNamed = "session-named";

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? KeeperRegisterOp.PipeClient;

    public object Handle(IProtocolChannel channel, JsonElement data)
    {
        if (launch() is not { } headless)
        {
            return enabled() ? Refused("unavailable", "headless launch is not available on this host yet")
                : Refused(KeeperRegisterOp.HeadlessOff, "agents.headless.copilot is off on this host");
        }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 2
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || !data.TryGetProperty("session", out var s) || s.ValueKind != JsonValueKind.String || s.GetString() is not { } session)
        {
            return Refused("bad-argument", "keeper.session takes exactly a request and a session");
        }
        if (this.client(channel) is not { } keeper) { return Refused(KeeperRegistration.NotSpawned, "the keeper process could not be read"); }
        // The commit runs under the launch's claim (HeadlessLauncher.CommitClaimed): a launch given up refuses its keeper's session (given-up).
        var refused = claim is null ? headless.CommitSession(request, keeper.Identity, session)
            : claim(request, () => headless.CommitSession(request, keeper.Identity, session));
        if (refused is not null)
        {
            // H2: a keeper naming a second, different session loses its launch's agent credential (Eng ruling, Dec 14).
            if (refused == SessionNamed) { refusedNaming?.Invoke(request, refused); }
            return Refused(refused, "the session was refused");
        }
        // L3c-2: the launch waiting for this keeper learns its session (HeadlessLauncher), after the session is inbox-owned.
        committed?.Invoke(request, session);
        // R5: this host takes what a question asks, and its close, on keeper.question (KeeperQuestionOp).
        return new { result = "committed", questionContent = true };
    }

    static object Refused(string reason, string message) => new { result = "refused", reason, message };
}

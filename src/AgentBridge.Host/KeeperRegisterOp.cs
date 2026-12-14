using System.Text.Json;
using AgentBridge.Inbox.Launch;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// L1a-2b of headless launch (inbox-contract §6 and §7.6, r-t): the keeper.register pipe op. The keeper is the pipe client, and its identity is
// what the host reads from the pipe (the client process's pid and start time), never anything it says; with the one-shot nonce of its launch
// row that is its binding (MESSAGING and LANE-NATIVE, Dec 13). KeeperRegistration admits only the process this host spawned for that request
// and nonce, or an ack replay from the process the row already holds. Dark while agents.headless.copilot is off on this host: the refusal
// names the setting. The registration is composed with the headless launch path (L3); until then a host with the setting on refuses
// "unavailable".
// What the host tells its registered keeper (none of it secret: the launch's account is applied to the keeper's environment at spawn).
public sealed record KeeperHostDetails(string Account, string Store, string Copilot);

public sealed class KeeperRegisterOp(Func<bool> enabled, Func<KeeperRegistration?> registration, Func<IProtocolChannel, KeeperProcess?>? client = null,
    Func<KeeperHostDetails?>? details = null, Action<Guid, IProtocolChannel>? registered = null)
{
    public const string Op = "keeper.register";
    public const string HeadlessOff = "headless-off";
    // The keeper protocol (Eng's L5 condition 3): a keeper of another version is refused, never half-served; the store schema it shares with
    // the host must stay compatible with every version this accepts.
    public const int Version = 1;

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? PipeClient;

    public async Task<object> HandleAsync(IProtocolChannel channel, JsonElement data, CancellationToken ct = default)
    {
        if (!enabled()) { return Refused(HeadlessOff, "agents.headless.copilot is off on this host"); }
        if (registration() is not { } admit) { return Refused("unavailable", "headless launch is not available on this host yet"); }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 3
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || !data.TryGetProperty("nonce", out var n) || n.ValueKind != JsonValueKind.String || !Guid.TryParseExact(n.GetString(), "D", out var nonce)
            || !data.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version))
        {
            return Refused("bad-argument", "keeper.register takes exactly a request, a nonce and a version");
        }
        if (version != Version) { return Refused("version", $"this host serves keeper version {Version}"); }
        if (details?.Invoke() is not { } host) { return Refused("unavailable", "headless launch is not available on this host yet"); }
        var refused = await admit.RegisterAsync(request, nonce, this.client(channel), ct);
        if (refused is not null) { return Refused(refused, "the registration was refused"); }
        // L4: the host reaches this keeper on this connection (KeeperChannels).
        registered?.Invoke(request, channel);
        return new { result = "registered", account = host.Account, store = host.Store, copilot = host.Copilot };
    }

    // The client process itself, nearest first in the pipe peer's ancestry; null when the host could not read its pid or start time.
    internal static KeeperProcess? PipeClient(IProtocolChannel channel) =>
        (channel as LocalChannel)?.Peer?.Ancestry.Processes is [{ Id: > 0, StartedAt: { } started } self, ..] ? new KeeperProcess(self.Id, started) : null;

    static object Refused(string reason, string message) => new { result = "refused", reason, message };
}

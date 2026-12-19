using System.Text.Json;
using AgentBridge.Inbox.Launch;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// L1a-2b of headless launch (inbox-contract §6 and §7.6, r-t): the keeper.register pipe op. The keeper is the pipe client, and its identity is
// what the host reads from the pipe (the client process's pid and start time), never anything it says; with the one-shot nonce of its launch
// row that is its binding (MESSAGING and LANE-NATIVE, Dec 13). KeeperRegistration admits only the process this host spawned for that request
// and nonce, or an ack replay from the process the row already holds. The person's agents.headless.copilot admits NEW launches only
// (session-adoption.md section 4): a keeper spawned before it was turned off, or one replaying its ack after a host restart, still
// registers. Until the registration is composed with the headless launch path (L3) the op refuses, naming the setting while it is off.
// What the host tells its registered keeper (none of it secret: the launch's account is applied to the keeper's environment at spawn).
// Codex: the codex executable, on a host that serves Codex keepers (X4); null otherwise, and then not in the ack at all.
// Copilot: null only on a host with no Copilot CLI, and only ever told to a Codex keeper (reviews of #8072 and #8078: a host with
// Codex and no Copilot refused its own Codex keeper `unavailable`); a Copilot keeper is still refused there, before it is admitted.
public sealed record KeeperHostDetails(string Account, string Store, string? Copilot, string? Codex = null);

// details: what the keeper of this launch request is told, or null when the host cannot serve it (HeadlessLauncher.Details).
public sealed class KeeperRegisterOp(Func<bool> enabled, Func<KeeperRegistration?> registration, Func<IProtocolChannel, KeeperProcess?>? client = null,
    Func<Guid, KeeperHostDetails?>? details = null, Action<Guid, IProtocolChannel>? registered = null)
{
    public const string Op = "keeper.register";
    public const string HeadlessOff = "headless-off";
    // The keeper protocol (Eng's L5 condition 3): a keeper of another version is refused, never half-served; the store schema it shares with
    // the host must stay compatible with every version this accepts.
    public const int Version = 1;

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? PipeClient;

    public async Task<object> HandleAsync(IProtocolChannel channel, JsonElement data, CancellationToken ct = default)
    {
        if (registration() is not { } admit)
        {
            return enabled() ? Refused("unavailable", "headless launch is not available on this host yet")
                : Refused(HeadlessOff, "agents.headless.copilot is off on this host");
        }
        // A keeper from before the version field sends a request and a nonce only: another version, refused as one.
        if (data.ValueKind == JsonValueKind.Object && data.EnumerateObject().Count() == 2 && Uuid(data, "request") && Uuid(data, "nonce"))
        { return Refused("version", $"this host serves keeper version {Version}"); }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 3
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || !data.TryGetProperty("nonce", out var n) || n.ValueKind != JsonValueKind.String || !Guid.TryParseExact(n.GetString(), "D", out var nonce)
            || !data.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version))
        {
            return Refused("bad-argument", "keeper.register takes exactly a request, a nonce and a version");
        }
        if (version != Version) { return Refused("version", $"this host serves keeper version {Version}"); }
        // A client the host cannot read is refused as one before the host says anything of its own availability.
        if (this.client(channel) is not { } keeper) { return Refused(KeeperRegistration.NotSpawned, "the keeper process could not be read"); }
        if (details?.Invoke(request) is not { } host) { return Refused("unavailable", "headless launch is not available on this host yet"); }
        var refused = await admit.RegisterAsync(request, nonce, keeper, ct);
        if (refused is not null) { return Refused(refused, "the registration was refused"); }
        // L4: the host reaches this keeper on this connection (KeeperChannels).
        registered?.Invoke(request, channel);
        // A runtime this host does not have is left out of the ack, never sent as null: with both it is the ack it always was.
        var ack = new Dictionary<string, string> { ["result"] = "registered", ["account"] = host.Account, ["store"] = host.Store };
        if (host.Copilot is { } copilot) { ack["copilot"] = copilot; }
        if (host.Codex is { } codex) { ack["codex"] = codex; }
        return ack;
    }

    internal static KeeperProcess? PipeClient(IProtocolChannel channel) => PipeClient((channel as LocalChannel)?.Peer);

    // The client process itself: the first in the pipe peer's ancestry and the very pid the pipe reported, never an ancestor; null when
    // the host could not read its pid or start time.
    internal static KeeperProcess? PipeClient(PipePeer? peer) =>
        peer is { ProcessId: > 0 } && peer.Ancestry.Processes is [{ StartedAt: { } started } self, ..] && self.Id == peer.ProcessId
            ? new KeeperProcess(self.Id, started) : null;

    static bool Uuid(JsonElement data, string name) =>
        data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParseExact(v.GetString(), "D", out _);

    static object Refused(string reason, string message) => new { result = "refused", reason, message };
}

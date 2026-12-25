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
// Forms (L1, Eng R5 Dec 18) is the person's agents.headless.forms: additive on the ack with no Version bump, and absent means on.
// Claude: the claude executable, on a host that serves Claude keepers (agents.headless.claude on and an executable a keeper can
// run); null otherwise, and then not in the ack at all.
// ClaudeMcp: the --mcp-config text a Claude keeper starts Claude with (ClaudePermissions.McpConfig), read from the ack's "mcp".
public sealed record KeeperHostDetails(string Account, string Store, string Copilot, bool Forms = true, string? Claude = null, string? ClaudeMcp = null);

// #8542: this profile's MCP server as the host would register it now, for a Claude keeper to name on Claude's line.
public sealed record KeeperMcp(string Command, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Env);

public sealed class KeeperRegisterOp(Func<bool> enabled, Func<KeeperRegistration?> registration, Func<IProtocolChannel, KeeperProcess?>? client = null,
    Func<KeeperHostDetails?>? details = null, Action<Guid, IProtocolChannel, string?>? registered = null, Func<IProtocolChannel, string?>? release = null,
    Func<bool>? forms = null, Func<KeeperMcp?>? mcp = null)
{
    public const string Op = "keeper.register";
    public const string HeadlessOff = "headless-off";
    // The keeper protocol (Eng's L5 condition 3): a keeper of a version outside MinAccepted..Version is refused, never half-served; the store
    // schema it shares with the host must stay compatible with every version this accepts (#8439 item 3: a range, not an exact match).
    public const int Version = 1;
    public const int MinAccepted = 1;

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? PipeClient;
    readonly Func<IProtocolChannel, string?> release = release ?? PipeRelease;

    public async Task<object> HandleAsync(IProtocolChannel channel, JsonElement data, CancellationToken ct = default)
    {
        if (registration() is not { } admit)
        {
            return enabled() ? Refused("unavailable", "headless launch is not available on this host yet")
                : Refused(HeadlessOff, "agents.headless.copilot is off on this host");
        }
        // A keeper from before the version field sends a request and a nonce only: another version, refused as one.
        if (data.ValueKind == JsonValueKind.Object && data.EnumerateObject().Count() == 2 && Uuid(data, "request") && Uuid(data, "nonce"))
        { return Refused("version", Served); }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 3
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || !data.TryGetProperty("nonce", out var n) || n.ValueKind != JsonValueKind.String || !Guid.TryParseExact(n.GetString(), "D", out var nonce)
            || !data.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version))
        {
            return Refused("bad-argument", "keeper.register takes exactly a request, a nonce and a version");
        }
        if (version is < MinAccepted or > Version) { return Refused("version", Served); }
        // A client the host cannot read is refused as one before the host says anything of its own availability.
        if (this.client(channel) is not { } keeper) { return Refused(KeeperRegistration.NotSpawned, "the keeper process could not be read"); }
        if (details?.Invoke() is not { } host) { return Refused("unavailable", "headless launch is not available on this host yet"); }
        var refused = await admit.RegisterAsync(request, nonce, keeper, ct);
        if (refused is not null) { return Refused(refused, "the registration was refused"); }
        // L4: the host reaches this keeper on this connection (KeeperChannels).
        registered?.Invoke(request, channel, this.release(channel));
        // A claude this host does not serve is left out of the ack, never sent as null: without it the ack is the one it always was.
        var ack = new Dictionary<string, object>
        {
            ["result"] = "registered", ["account"] = host.Account, ["store"] = host.Store, ["copilot"] = host.Copilot, ["forms"] = forms?.Invoke() ?? host.Forms,
        };
        if (host.Claude is { } claude)
        {
            ack["claude"] = claude;
            // Resolved at each registration, never kept: an update's new shim folder is what the next keeper's Claude runs (#8542).
            if (mcp?.Invoke() is { } server) { ack["mcp"] = new { command = server.Command, args = server.Args, env = server.Env }; }
        }
        return ack;
    }

    // The person's agents.headless.forms as read now. A config the host cannot read turns forms off: a form opens only on a stated or
    // default on, never on a file nobody can read.
    internal static bool FormsOn((AgentPolicy Policy, string? Problem) agents) => agents is { Problem: null, Policy.HeadlessForms: true };

    internal static KeeperProcess? PipeClient(IProtocolChannel channel) => PipeClient((channel as LocalChannel)?.Peer);

    // The client process itself: the first in the pipe peer's ancestry and the very pid the pipe reported, never an ancestor; null when
    // the host could not read its pid or start time.
    internal static KeeperProcess? PipeClient(PipePeer? peer) =>
        peer is { ProcessId: > 0 } && peer.Ancestry.Processes is [{ StartedAt: { } started } self, ..] && self.Id == peer.ProcessId
            ? new KeeperProcess(self.Id, started) : null;

    // #8439: the keeper's release, the product version of the pipe client's own image (the pid the pipe reported, never an ancestor, never
    // anything the keeper says); null when its image could not be read, which is counted as unknown, never as current.
    internal static string? PipeRelease(IProtocolChannel channel) => PipeRelease((channel as LocalChannel)?.Peer);

    internal static string? PipeRelease(PipePeer? peer)
    {
        if (peer is not { ProcessId: > 0 } || peer.Ancestry.Processes is not [{ Image: { } image } self, ..] || self.Id != peer.ProcessId) { return null; }
        // Only a fully qualified image: ProcessChain falls back to the bare name, which must never be read against this host's directory (#8649).
        try { return Path.IsPathFullyQualified(image) && File.Exists(image) && System.Diagnostics.FileVersionInfo.GetVersionInfo(image).ProductVersion is { Length: > 0 } v ? v.Split('+')[0] : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    static string Served => $"this host serves keeper versions {MinAccepted} to {Version}";

    static bool Uuid(JsonElement data, string name) =>
        data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParseExact(v.GetString(), "D", out _);

    static object Refused(string reason, string message) => new { result = "refused", reason, message };
}

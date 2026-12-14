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
public sealed class KeeperRegisterOp(Func<bool> enabled, Func<KeeperRegistration?> registration, Func<IProtocolChannel, KeeperProcess?>? client = null)
{
    public const string Op = "keeper.register";
    public const string HeadlessOff = "headless-off";

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? PipeClient;

    public async Task<object> HandleAsync(IProtocolChannel channel, JsonElement data, CancellationToken ct = default)
    {
        if (!enabled()) { return Refused(HeadlessOff, "agents.headless.copilot is off on this host"); }
        if (registration() is not { } admit) { return Refused("unavailable", "headless launch is not available on this host yet"); }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 2
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var request)
            || !data.TryGetProperty("nonce", out var n) || n.ValueKind != JsonValueKind.String || !Guid.TryParseExact(n.GetString(), "D", out var nonce))
        {
            return Refused("bad-argument", "keeper.register takes exactly a request and a nonce");
        }
        var refused = await admit.RegisterAsync(request, nonce, this.client(channel), ct);
        return refused is null ? new { result = "registered" } : Refused(refused, "the registration was refused");
    }

    // The client process itself, nearest first in the pipe peer's ancestry; null when the host could not read its pid or start time.
    internal static KeeperProcess? PipeClient(IProtocolChannel channel) =>
        (channel as LocalChannel)?.Peer?.Ancestry.Processes is [{ Id: > 0, StartedAt: { } started } self, ..] ? new KeeperProcess(self.Id, started) : null;

    static object Refused(string reason, string message) => new { result = "refused", reason, message };
}

using System.Text.Json;
using AgentBridge.Roster;

namespace AgentBridge.Relay;

// Inert per-socket seam for a host's signed transport lease epoch notice: no startup registration or capability
// advertisement. Account and host come only from the authenticated peer. The reply is the relay's acknowledgement:
// the durable epoch after the raise, which the host must see at its new lease before delegating to a successor.
// Connections held under a lower epoch are closed before the acknowledgement is sent.
public sealed class RelaySupervisorEpochs(SupervisorEpochStore store, SupervisorConnections connections,
    IRelayMessageRoster roster, IRelayMessagePeer peer, ILogger<RelaySupervisorEpochs> log, TimeProvider? time = null)
{
    const int MaxSignature = 96;
    static readonly string[] Fields = ["t", "request", "generation", "lease", "signature"];
    readonly TimeProvider clock = time ?? TimeProvider.System;

    public async Task HandleAsync(JsonElement message, CancellationToken ct = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, peer.Disconnected);
        var request = Guid.TryParseExact(Text(message, "request"), "D", out var id) ? id : Guid.Empty;
        long? lease = null;
        string? error = null;
        try
        {
            // Exact members: no payload-supplied account or host, and no last-wins duplicates.
            if (Text(message, "t") != "supervisor-epoch" || request == Guid.Empty ||
                !message.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(Fields.Order(StringComparer.Ordinal)) ||
                message.GetProperty("lease") is not { ValueKind: JsonValueKind.Number } number ||
                !number.TryGetInt64(out var requested) || requested <= 0 ||
                Text(message, "generation") is not { } generation || Signature(message) is not { } signature)
            { throw Refused("bad-request"); }
            if (peer.Kind != "host" || !await Bounded(peer.ApprovedAsync, lifetime.Token)) { throw Refused("not-approved"); }
            var trusted = await Bounded(t => roster.CurrentAsync(peer.Account, t), lifetime.Token) ?? throw Refused("unavailable");
            var notice = new SupervisorEpochNotice(peer.Account, generation, peer.Device, requested, signature);
            // Once the write may commit, the fence follows it whatever happens to this socket: the store bounds the raise
            // itself, and a raise left ambiguous (unavailable) is reconciled by the host's retry, which it must make
            // because it has no acknowledgement. Admission already reads the durable epoch.
            var current = await store.RaiseAsync(peer.Account, trusted, notice, CancellationToken.None);
            await connections.RaisedAsync(peer.Account, peer.Device, current);
            lease = current;
        }
        // The epoch store has already logged its own fixed refusal code.
        catch (SupervisorDelegationException e) { error = e.Code; }
        lifetime.Token.ThrowIfCancellationRequested();
        await peer.SendAsync(new Dictionary<string, object?>
        {
            ["t"] = "supervisor-epoch-result", ["request"] = request, ["lease"] = lease, ["error"] = error
        }, lifetime.Token).WaitAsync(lifetime.Token);
        lifetime.Token.ThrowIfCancellationRequested();
    }

    // A failed or late approval or roster read is an outage, never evidence; caller or disconnect cancellation
    // propagates with no reply.
    async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var result = await read(timeout.Token).WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or TimeoutException or
            InvalidDataException or InvalidOperationException or JsonException or RosterFormatException or
            HttpRequestException or Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException or
            OperationCanceledException)
        { throw Refused("unavailable"); }
    }

    SupervisorDelegationException Refused(string code)
    {
        log.LogWarning("Supervisor epoch notice refused: {Code}", code);
        return new SupervisorDelegationException(code);
    }

    static byte[]? Signature(JsonElement message)
    {
        var text = Text(message, "signature");
        var bytes = new byte[MaxSignature];
        return text is { Length: > 0 and <= MaxSignature } && Convert.TryFromBase64String(text, bytes, out var written)
            ? bytes[..written] : null;
    }

    static string? Text(JsonElement message, string name) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

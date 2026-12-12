using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.AgentEnvelope;

namespace AgentBridge.Host.Lite;

// S12b (#5658): agent.send --expects-reply writes the S12a reply marker before delivery. The store opens on first use so a damaged
// or locked marker file refuses that send instead of stopping the host.
public sealed class ReplyMarkers(string profileFolder, Func<string?> account, TimeProvider? time = null) : IDisposable
{
    readonly Lock gate = new();
    ReplyExpectations? store;

    internal Guid Expect(AgentCredential caller, string machine, string addressee)
    {
        if (account() is not { Length: > 0 } bound)
        {
            throw new InvalidOperationException("refused: replyUnbound: this host has no signed-in account to bind a reply marker to; nothing was sent");
        }
        try { return Open().Expect(bound, caller.Session, new SessionProcess(caller.RootPid, caller.RootStartUtc), machine, addressee).Correlation; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException("refused: replyMarkerUnwritable: the reply marker could not be written; nothing was sent", e);
        }
    }

    internal bool NotSent(Guid correlation) => Open().NotSent(correlation);

    internal string? Claim(Guid correlation, VerifiedEnvelope reply, Func<string, SessionProcess?> process, bool replay = false)
    {
        if (account() != reply.Body.Account || reply.Body.Principal.Kind != "agent") { return "replyMarkerBinding"; }
        try
        {
            var body = reply.Body;
            return Open().Claim(correlation, Guid.Parse(body.Request), body.Account, body.Principal.Machine,
                body.Principal.Session, body.Target.Session ?? "", process, replay);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        { return "replyMarkerUnwritable"; }
    }

    // #6430: production settlement goes through this wrapper; the receive path supplies evidence attributed to the exact
    // delivered request, never a transport ACK or a generic Working event.
    internal bool Delivered(Guid correlation, ReplyEvidence evidence) => Open().Delivered(correlation, evidence);
    internal bool Observe(Guid correlation, ReplyEvidence evidence, AgentBridge.Protocol.SessionStatus status) =>
        Open().Observe(correlation, evidence, status);

    internal TimeSpan? Ttl { get; init; }
    internal int? MaxBytes { get; init; }

    ReplyExpectations Open()
    {
        lock (gate) { return store ??= new ReplyExpectations(profileFolder, time ?? TimeProvider.System, Ttl, MaxBytes ?? int.MaxValue); }
    }

    public void Dispose()
    {
        lock (gate) { store?.Dispose(); }
    }
}

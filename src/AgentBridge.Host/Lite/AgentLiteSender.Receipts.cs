using System.Security.Cryptography;
using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Protocol;
using Codec = AgentBridge.Roster.Codec;

namespace AgentBridge.Host.Lite;

// #8954 sender B: agent.receipt for this credential's own unconfirmed agent.send (agent-lite.md "Receipt lookup").
public sealed partial class AgentLiteSender : ILiteReceipts
{
    public const string LookupOff = "lookup:off", LookupTimeout = "lookup:timeout", LookupUnsupported = "lookup:unsupported", LookupChannel = "lookup:channel",
        LookupRefused = "lookup:refused", LookupBadAnswer = "lookup:bad-answer", LookupMismatch = "lookup:mismatch", LookupUnavailable = "lookup:unavailable";

    // The link a probe goes over: straight to the peer, never through custody, so a lookup is never held or resent. Null with a custodial
    // link answers unsupported.
    internal ILiteLink? Probes { get; init; }

    public async Task<LiteReceiptReply?> ReceiptAsync(AgentCredential caller, string request, CancellationToken ct)
    {
        // agent.send's caller rules: only a live session credential's own record answers; anything else is unknown here and asks nobody.
        // Copilot review (#9134): checked before the mode, so messaging off answers lookup:off only for the caller's own record.
        if (caller.Kind != "session" || string.IsNullOrEmpty(caller.Session) || caller.Principal is not null || !credentialLive(caller)
            || receipts.Find(Tag(caller), request) is not { } sent) { return null; }
        LiteReceiptReply Unknown(string code) => new("unknown", code, request);
        bool Open() => sent.Peer != link.Self && mode is FleetMode fleet ? fleet.RelayOn : mode.On;
        if (!mode.On || !Open()) { return Unknown(LookupOff); }
        // A receipt carries no reply marker, so it cannot prove a reply send was accepted as one: asked of nobody.
        if (sent.Reply) { return Unknown(LookupUnsupported); }
        var probes = Probes ?? (link is CustodialLiteLink ? null : link);
        // Only a present host that advertises receipt is asked: a strict older host can drop the link on an unknown frame (#9133).
        if (probes is null || sent.Peer != link.Self
            && !probes.Presence.Any(p => p.Id == sent.Peer && p.Kind == "host" && PeerCaps.Has(p.Caps, PeerCaps.Receipt))) { return Unknown(LookupUnsupported); }
        if (link.Account != sent.From.Account || signer() is not { } key) { return Unknown(LookupUnavailable); }
        byte[] envelope;
        try { envelope = LiteProfile.SealReceipt(sent.From, new LiteTarget(sent.Peer, sent.Session, Zero12), request, time.GetUtcNow().ToUnixTimeSeconds(), key.Sign); }
        catch (EnvelopeException) { return Unknown(LookupUnavailable); }
        var message = new Dictionary<string, object?>
        {
            ["envelope"] = Codec.Base64Url(envelope), ["text"] = "", ["killEpoch"] = mode.KillEpoch, ["signPoint"] = Codec.Base64Url(key.Point),
        };

        using var timeout = new CancellationTokenSource(ackTimeout, time);
        using var flight = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var watching = new CancellationTokenSource();
        var switchedOff = false;
        // The same watch as a send: messaging switched off mid-lookup cancels it.
        async Task WatchAsync()
        {
            try
            {
                using var tick = new PeriodicTimer(watchEvery, time);
                while (await tick.WaitForNextTickAsync(watching.Token).ConfigureAwait(false))
                {
                    if (!Open()) { switchedOff = true; flight.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
        }
        var watcher = WatchAsync();
        try
        {
            var ack = await probes.SendAsync(sent.Peer, sent.From.Account, message, flight.Token).ConfigureAwait(false);
            if (ack.KillEpoch > mode.KillEpoch) { mode.RaiseEpoch(ack.KillEpoch); }
            if (switchedOff || !Open()) { return Unknown(LookupOff); }
            // The receiver refused the probe itself (an old host's lite-action, its rate, its mode): that says nothing of the send.
            if (ack.Status == "refused") { return Unknown(LookupRefused); }
            if (ack.Request != request) { return Unknown(LookupBadAnswer); }
            if (ack.Status == "unknown") { return new("unknown", null, request); }
            // Only receipt-refused proves a refusal; an older receipt carrying refused:<code> may follow typing, so it is no answer.
            var named = ack.Status == "receipt" ? ack.Code is "delivered" or "pending" or "queued" or "unconfirmed" or "in-flight"
                : ack.Status == "receipt-refused" && !string.IsNullOrEmpty(ack.Code);
            if (!named) { return Unknown(LookupBadAnswer); }
            if (ack.DataSha256 != sent.DataSha256) { return Unknown(LookupMismatch); }
            return ack.Status == "receipt" ? new(ack.Code!, null, request) : new("refused", ack.Code, request);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Unknown(switchedOff || !Open() ? LookupOff : LookupTimeout); }
        catch (TimeoutException) { return Unknown(LookupTimeout); }
        catch (Exception e) when (e is not OperationCanceledException) { return Unknown(switchedOff || !Open() ? LookupOff : LookupChannel); }
        finally { watching.Cancel(); await watcher.ConfigureAwait(false); }
    }

    // Keeps the record of an agent's send that ended unconfirmed, or that its caller reads as unconfirmed (keep); a script's send is never looked up.
    LiteOutcome Remember(LiteOutcome outcome, LiteSender from, string peer, string session, long issuedAt, byte[] data, bool reply, bool keep = false)
    {
        if ((keep || outcome.Kind == LiteKind.Unconfirmed) && from.Kind == "agent")
        { receipts.Add(new(from, outcome.Request, peer, session, issuedAt, EnvelopeBody.HashOf(data), reply)); }
        return outcome;
    }

    static string Tag(AgentCredential caller) => Codec.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(caller.Id))[..16]);
}

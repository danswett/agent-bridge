using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// The relay message put (X2 binds it to the relay message connection): one held message out, the relay's typed answer back.
internal interface IRelayMessagePut { Task<RelayMessageReceipt> PutAsync(RelayOutboxMessage message, CancellationToken ct); }

// X2b (#5662, #728): the agent send path's relay route. The request id is the message's stable id: the outbox takes
// custody of one sealed capsule under it before anything leaves, and a retry after a restart puts that same capsule
// again without resolving or resealing. Never reports more than the relay answered, and never falls back to the lite
// channel once custody is taken. Inert until X2 composes it; the plaintext carries the sender's signed lite envelope (O1).
internal sealed class RelayMessageSender(RelayMessageOutbox outbox, Func<string, (byte[] PublicKey, long Version)> resolveKey,
    IRelayMessagePut relay, TimeProvider? time = null, TimeSpan? timeout = null, TimeSpan? watchEvery = null)
{
    // The lite path's unpinned target instance; pinning a target incarnation waits on O1.
    internal const string AnyInstance = "AAAAAAAAAAAAAAAA", KeyUnavailable = "keyUnavailable", HandoffUnconfirmed = "handoff unconfirmed";

    // The seal callback had no signing key for a new capsule: refused, nothing held or put.
    internal sealed class NoSignerException : Exception;
    readonly TimeProvider time = time ?? TimeProvider.System;
    readonly TimeSpan timeout = timeout ?? TimeSpan.FromSeconds(10);
    readonly TimeSpan watchEvery = watchEvery ?? TimeSpan.FromMilliseconds(500);

    // `on` and `live` are the lite path's messaging switch and caller check, read again once custody is taken and during the put.
    // `seal` signs the lite envelope over the text (O1 sender evidence, RelayMessageEvidence), only for a request not yet held.
    internal async Task<LiteOutcome> SendAsync(string account, string self, string callerSession, LiteSendInput input, string request,
        Func<byte[], long, byte[]> seal, Func<bool> on, Func<bool> live, CancellationToken ct)
    {
        LiteOutcome Out(LiteKind kind, string? code, bool nothingSent = false) => new(kind, code, request) { NothingSent = nothingSent };
        var binding = new DurableMessageBinding(account, self, $"agent:{self}/{callerSession}", input.Machine, input.Session,
            AnyInstance, Guid.ParseExact(request, "D"));
        var body = Encoding.UTF8.GetBytes(input.Text);
        RelayOutboxMessage message;
        try { message = outbox.Prepare(binding, body, () => Resolve(input.Machine), text => RelayMessageEvidence.Pack(seal(text, time.GetUtcNow().ToUnixTimeSeconds()), text), input.Seat); }
        catch (CapsuleException e) { return Out(LiteKind.Refused, Refusal(e.Code, binding.Request), nothingSent: true); }
        catch (AgentBridge.AgentEnvelope.EnvelopeException) { return Out(LiteKind.Refused, AgentLiteSender.Malformed, nothingSent: true); }
        catch (NoSignerException) { return Out(LiteKind.Refused, AgentLiteSender.NoSigner, nothingSent: true); }
        catch (Exception e) when (Unwritable(e)) { return Out(LiteKind.Refused, LiteSenderOutbox.Unwritable, nothingSent: true); }
        finally { CryptographicOperations.ZeroMemory(body); }
        // Resolving the key may wait on the roster: messaging turned off or a caller that lapsed meanwhile puts nothing.
        if (!on()) { return Out(LiteKind.Off, "off", nothingSent: true); }
        if (!live()) { return Out(LiteKind.Refused, AgentLiteSender.NoCredential, nothingSent: true); }

        using var limit = new CancellationTokenSource(this.timeout, time);
        using var flight = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        using var watching = new CancellationTokenSource();
        var switchedOff = false;
        async Task WatchAsync()
        {
            try
            {
                using var tick = new PeriodicTimer(watchEvery, time);
                while (await tick.WaitForNextTickAsync(watching.Token).ConfigureAwait(false))
                {
                    if (!on()) { switchedOff = true; flight.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
        }
        var watcher = WatchAsync();
        // As on the lite path: once messaging is off, whatever the relay answered is reported as unconfirmed.
        LiteOutcome Unconfirmed(string code) => Out(LiteKind.Unconfirmed, switchedOff || !on() ? AgentLiteSender.ModeSwitchedOff : code);
        RelayMessageReceipt receipt;
        try { receipt = await relay.PutAsync(message, flight.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Unconfirmed(AgentLiteSender.TimedOut); }
        catch (Exception e) when (e is not OperationCanceledException) { return Unconfirmed(AgentLiteSender.ChannelLost); }
        finally { watching.Cancel(); await watcher.ConfigureAwait(false); }

        if (switchedOff || !on()) { return Unconfirmed(AgentLiteSender.ModeSwitchedOff); }
        if (receipt?.Correlation != new RelayMessageCorrelation(binding.Account, binding.TargetHost, binding.Request, binding.TargetSession))
        { return Unconfirmed(AgentLiteSender.BadAck); }
        // O3: a confirmed delivery wins; otherwise a possibly typed handoff, or a late outcome after expiry, is never safe to resend.
        if (receipt is not RelayMessageAtSession && (receipt.Uncertain || receipt.Late is not null)) { return Unconfirmed(HandoffUnconfirmed); }
        return receipt switch
        {
            RelayMessageQueued => Out(LiteKind.Queued, null),
            RelayMessageAtHost => Out(LiteKind.Queued, "delivered-to-host"),
            RelayMessageAtSession => Out(LiteKind.Delivered, null),
            RelayMessageFailed f => Out(LiteKind.Refused, f.Reason),
            RelayMessageRefused r => Out(LiteKind.Refused, r.Error),
            RelayMessageUnavailable => Unconfirmed("unavailable"),
            _ => Unconfirmed("unknown"),
        };
    }

    (byte[], long) Resolve(string host)
    {
        try { return resolveKey(host); }
        catch (Exception e) when (e is not OperationCanceledException) { throw new CapsuleException("key-unavailable"); }
    }

    // The outbox and the capsule both say "binding": only an id already held under another binding or text is a reuse.
    string Refusal(string code, Guid request) => code switch
    {
        "binding" => Held(request) ? LiteSenderOutbox.Reused : AgentLiteSender.Malformed,
        "size" => AgentLiteSender.Malformed,
        _ => KeyUnavailable,
    };

    bool Held(Guid request)
    {
        try { return outbox.Pending().Any(m => m.Binding.Request == request); }
        catch (Exception e) when (Unwritable(e)) { return false; }
    }

    static bool Unwritable(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or CryptographicException or JsonException or PlatformNotSupportedException or ObjectDisposedException;
}

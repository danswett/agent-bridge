using System.Security.Cryptography;
using System.Text;

namespace AgentBridge.Host.Delivery.Inbox;

internal enum InboxPriority { Normal, Urgent }
internal enum InboxVerb { Send, Steer, CancelTurn, Answer }
internal enum InboxAdapterState { ProviderAdmitted, Reconciling, Refused, Unsupported }
internal sealed record InboxAdapterResult(InboxAdapterState State, string? Reason = null, string? NativeId = null);

// A projection of an authenticated, validated envelope, not a second ingress contract.
// Fingerprint binds ALL immutable envelope fields; Text still participates in local identity checks.
internal sealed record InboxDispatch(Guid OperationId, string LogicalSessionId, Guid RuntimeEpoch, string Fingerprint,
    string Text, InboxPriority Priority, InboxVerb Verb, string? ExpectedTurnId = null, long? ExpectedOwnerRevision = null);

internal interface IInboxInputGate
{
    // The shared sessions gate grants a lease only to inputOwner=inbox (missing row = legacy),
    // after checking epoch/turn/revision. The lease excludes migration and legacy dispatch until disposed.
    IDisposable? TryAcquireInbox(InboxDispatch input);
}

internal sealed record CopilotSdkSend(Guid ClientTurnId, string Prompt, string Mode);
internal interface ICopilotSdkInput
{
    // SDK session.send only, never abort/answers/console input. Return is admission, not ingestion.
    Task<string?> SendAsync(CopilotSdkSend input, CancellationToken cancellationToken);
}

// Inert until the shared ownership gate and keeper transport are implemented and registered.
internal sealed class CopilotInboxAdapter(IInboxInputGate gate, ICopilotSdkInput sdk)
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    const int MaxPayloadBytes = 256 * 1024;
    readonly object sync = new();
    readonly Dictionary<Guid, (InboxDispatch Identity, Lazy<Task<InboxAdapterResult>> Result)> attempts = [];

    internal string Capability(string name) => name is "send" or "steer" or "enqueue" or "immediate"
        ? "qualified:fake-only:" + name : "unsupported:" + name;

    internal Task<InboxAdapterResult> SubmitAsync(InboxDispatch input, CancellationToken cancellationToken = default)
    {
        Lazy<Task<InboxAdapterResult>> submit;
        int bytes;
        string digest;
        try { bytes = Utf8.GetByteCount(input.Text); digest = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(input.Text))); }
        catch (EncoderFallbackException) { return Refused("invalid-utf8"); }
        var identity = input with { Text = digest };
        lock (sync)
        {
            if (attempts.TryGetValue(input.OperationId, out var existing))
            {
                return existing.Identity == identity ? existing.Result.Value : Refused("identity-conflict");
            }
            if (input.Verb is InboxVerb.CancelTurn or InboxVerb.Answer)
            {
                return Task.FromResult(new InboxAdapterResult(InboxAdapterState.Unsupported,
                    Capability(input.Verb == InboxVerb.CancelTurn ? "cancel-turn" : "answer")));
            }
            if (input.OperationId == Guid.Empty || input.RuntimeEpoch == Guid.Empty || string.IsNullOrWhiteSpace(input.LogicalSessionId) ||
                input.Fingerprint.Length != 64 || !input.Fingerprint.All(Uri.IsHexDigit) ||
                input.Verb is not (InboxVerb.Send or InboxVerb.Steer) ||
                input.Priority is not (InboxPriority.Normal or InboxPriority.Urgent) ||
                input.Verb == InboxVerb.Steer && (string.IsNullOrEmpty(input.ExpectedTurnId) || input.ExpectedOwnerRevision is null or < 0))
            { return Refused("invalid-input"); }
            if ((input.Verb == InboxVerb.Steer) != (input.Priority == InboxPriority.Urgent))
            { return Refused("invalid-schedule"); }
            if (bytes > MaxPayloadBytes) { return Refused("input-too-large"); }
            // Bounded lifetime-local replay protection, never a substitute for the durable keeper journal.
            if (attempts.Count >= 128)
            { return Task.FromResult(new InboxAdapterResult(InboxAdapterState.Unsupported, "unsupported:adapter-lifetime-exhausted")); }
            if (cancellationToken.IsCancellationRequested) { return Refused("cancelled-before-submit"); }
            var lease = gate.TryAcquireInbox(input);
            if (lease is null) { return Refused("input-not-admitted"); }
            submit = new(() => SendAsync(input, lease, cancellationToken));
            attempts.Add(input.OperationId, (identity, submit));
        }
        return submit.Value;
    }

    async Task<InboxAdapterResult> SendAsync(InboxDispatch input, IDisposable lease, CancellationToken cancellationToken)
    {
        var result = new InboxAdapterResult(InboxAdapterState.Reconciling, "sdk-admission-unknown");
        try
        {
            var native = await sdk.SendAsync(new(input.OperationId, input.Text,
                input.Priority == InboxPriority.Normal ? "enqueue" : "immediate"), cancellationToken).ConfigureAwait(false);
            result = string.IsNullOrEmpty(native)
                ? new(InboxAdapterState.Reconciling, "sdk-admission-unknown")
                : new(InboxAdapterState.ProviderAdmitted, NativeId: native);
        }
        // After SDK handoff even a provider-specific failure cannot prove absence of effect.
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            result = new(InboxAdapterState.Reconciling, "sdk-outcome-unknown:" + error.GetType().Name);
        }
        finally
        {
            try { lease.Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            {
                result = result with { Reason = (result.Reason is null ? "" : result.Reason + ";") +
                    "ownership-release-unknown:" + error.GetType().Name };
            }
        }
        return result;
    }

    static Task<InboxAdapterResult> Refused(string reason) => Task.FromResult(new InboxAdapterResult(InboxAdapterState.Refused, reason));
}

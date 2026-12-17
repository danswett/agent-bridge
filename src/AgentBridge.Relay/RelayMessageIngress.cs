using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Relay;

// Put-only custody. Delivery controls stay unsupported until durable host admission is wired.
public sealed class RelayMessageIngress(IRosterStore? store, DeviceRoster roster,
    ILogger<RelayMessageIngress> log, ILogger<RelayMessageQueue> queueLog, IRelayMessageAdmissionLog? admissions = null, RoleSeatBackend? seats = null,
    RelayMessageOptions? policy = null)
{
    // A role-addressed put (roleId and epoch) is admitted by the seat store's S1 transaction before it is queued (#6866). Only a
    // relay with seats and messages on advertises it; a sender must never send roleId to one that does not, since an older relay
    // ignores the member and would queue the put unadmitted.
    public const string RoleSendCapability = "roleSendV1";

    readonly RelayMessageQueue? queue = store is null ? null : (policy ?? new()).Queue(store, queueLog);
    readonly IRelayMessageAdmissionLog admissions = admissions ?? new LoggedRelayMessageAdmissions(log);

    public static IRosterStore? CreateStore(RelayMessageOptions options) => !options.Enabled ? null :
        options.Store ?? new AzureRosterStore(new RosterOptions
        {
            AccountUrl = options.AccountUrl, ManagedIdentityClientId = options.ManagedIdentityClientId
        }, options.Container);

    public async Task<object> HandleAsync(string account, string device, bool hostSocket,
        JsonElement message, CancellationToken ct)
    {
        var (request, host) = Correlation(message);
        RelayMessageQueue.Receipt? receipt = null;
        string? error = null;
        try
        {
            if (queue is null || Text(message, "t") != "message-put") { throw new RelayQueueException("unsupported"); }
            if (!hostSocket) { throw new RelayQueueException("not-approved"); }
            var principal = Text(message, "principal"); var session = Text(message, "session");
            var encoded = Text(message, "capsule");
            if (request == Guid.Empty || host is null || string.IsNullOrWhiteSpace(principal) ||
                string.IsNullOrWhiteSpace(session) || principal.Length > 256 || session.Length > 256 ||
                encoded is null || encoded.Length > 4 * ((DurableMessageCapsule.MaxBytes + 2) / 3))
            { throw new RelayQueueException("bad-request"); }
            var capsule = Convert.FromBase64String(encoded);
            // Framing only, not sender evidence or authority: the target must authenticate both.
            if (capsule.Length is < 131 or > DurableMessageCapsule.MaxBytes ||
                !capsule.AsSpan(0, 4).SequenceEqual("ABMC"u8) || capsule[4] != 1 || capsule[5] != 4)
            { throw new RelayQueueException("bad-request"); }
            if (!await roster.HostsApprovedAsync(account, device, host, ct)) { throw new RelayQueueException("not-approved"); }
            RelayMessageQueue.Offer offer = new(request, device, principal, session, capsule);
            if (message.TryGetProperty("roleId", out _) || message.TryGetProperty("epoch", out _) || message.TryGetProperty("holder", out _))
            {
                if (seats?.Store is not { } seatStore) { throw new RelayQueueException("unsupported"); }
                // The seat binding is admitted by the holder's full session id (holder), which must be the put's routed node.
                if (Text(message, "roleId") is not { } roleId || !message.TryGetProperty("epoch", out var e) || e.ValueKind != JsonValueKind.Number
                    || !e.TryGetInt32(out var epoch) || epoch < 1 || AgentBridge.Protocol.FleetSessionId.ForNode(Text(message, "holder"), session) is not { } holder)
                { throw new RelayQueueException("bad-request"); }
                // A retry of a put already committed gets its receipt (or request-conflict), whatever the seat holds now: that
                // send was admitted and started. Only a new request is admitted, and with no unadmitted fallback: any refusal
                // (stale, no-holder, closed, killed, busy, unknown, unavailable) is the answer. Hosts no longer approved when the
                // fenced attempt asks are refused not-approved, as by the check above.
                receipt = await queue.BoundAsync(account, host, offer, ct);
                if (receipt is null)
                {
                    var (refused, _) = await seatStore.AdmitAsync(account, roleId, ct, epoch, holder, host, t => roster.HostsApprovedAsync(account, device, host, t));
                    if (refused is not null) { throw new RelayQueueException(refused == "not-allowed" ? "not-approved" : refused); }
                }
            }
            receipt ??= await queue.AcceptAsync(account, host, offer, new RelayMessageEvidence(account, device, RelayMessageEvidence.HostSocketRoster), ct);
        }
        catch (RelayQueueException e) { error = e.Code; }
        catch (Exception e) when (e is ArgumentException or FormatException) { error = "bad-request"; }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or TimeoutException or
            HttpRequestException or Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException or OperationCanceledException)
        { error = "unavailable"; }
        // One record per answered put. A cancelled or unexpected failure propagates with no reply
        // and no record: its outcome is unknown, and the sender's retry with the same request records it.
        return Answer(account, device, host, request, receipt, error);
    }

    // A socket that refuses a parsed put before admission (messaging disabled, approval check failed)
    // answers through here, so that put still leaves its one record with the same correlation.
    public object Refuse(string account, string device, JsonElement message, string error)
    {
        ArgumentException.ThrowIfNullOrEmpty(error);
        var (request, host) = Correlation(message);
        return Answer(account, device, host, request, null, error);
    }

    static (Guid Request, string? Host) Correlation(JsonElement message)
    {
        Guid.TryParse(Text(message, "request"), out var request);
        var target = Text(message, "host");
        return (request, target is not null && Wire.IsDeviceId(target) ? target.ToLowerInvariant() : null);
    }

    Dictionary<string, object?> Answer(string account, string device, string? host, Guid request,
        RelayMessageQueue.Receipt? receipt, string? error)
    {
        admissions.Record(new(account, device, host, request, RelayMessageAdmission.Classify(receipt, error)));
        var result = new Dictionary<string, object?>
        {
            ["t"] = "message-result", ["host"] = host, ["request"] = request,
            ["state"] = receipt?.State, ["error"] = error
        };
        if (receipt?.Reason is { } reason) { result["reason"] = reason; }
        RelayMessageQueue.AddOutcome(result, receipt);
        return result;
    }

    static string? Text(JsonElement message, string name) =>
        message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

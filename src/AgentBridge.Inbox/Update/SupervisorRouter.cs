namespace AgentBridge.Inbox.Update;

public enum SupervisorOp { QueryAvailability, Send, Launch }

// A request as the existing authenticated transport delivered it: account and target device are what it proved, never what a body claims.
public sealed record SupervisorRequest(string CallerAccount, string TargetDevice, SupervisorOp Op, ReadOnlyMemory<byte> Body);

public enum SupervisorOutcome { Answered, NotAccepted, Unconfirmed }

// Host: the host's own reply, passed through. Availability: the supervisor's own answer while the host is stopped. NotAccepted: nothing
// was taken into custody (the sender keeps it and retries the same id). Unconfirmed: the host may have taken it; only the id's later
// evidence tells.
public sealed record SupervisorReply(SupervisorOutcome Outcome, ReadOnlyMemory<byte> Host = default, AvailabilityAnswer? Availability = null);

// The running host, as the supervisor reaches it over local IPC.
public interface ISupervisedHost
{
    bool Running { get; }
    // Throws HostUnreachableException when nothing reached the host; any other failure may follow the host's acceptance.
    Task<ReadOnlyMemory<byte>> ForwardAsync(SupervisorRequest request, CancellationToken ct);
}

public sealed class HostUnreachableException(string message) : Exception(message);

// f-u3 (§6 update-independent lifetime, §7.2): what the per-account supervisor does with each authenticated request on the status
// transport it owns. INERT: nothing constructs it yet; the supervisor process, its packaging outside the host's kill job, the single
// transport-owner lease and the local pipe to the host are later f-u cuts. Narrowest readings, open:
// - while the host runs, every request goes to it, availability included (the host answers that it is running);
// - while it is stopped, or when nothing reached it, QueryAvailability is answered from the update-generation record (UpdateAvailability:
//   updating, overdue, unknown, or the kill switch refusing), and a send or launch is NotAccepted with that answer attached, so the
//   sender keeps custody and retries the same id; the supervisor never takes message or launch custody;
// - a send or launch whose forward failed after it may have reached the host is Unconfirmed, never NotAccepted.
public sealed class SupervisorRouter(ISupervisedHost host, UpdateAvailability availability)
{
    public async Task<SupervisorReply> HandleAsync(SupervisorRequest request, CancellationToken ct)
    {
        if (host.Running)
        {
            try { return new(SupervisorOutcome.Answered, await host.ForwardAsync(request, ct)); }
            catch (HostUnreachableException) { } // it stopped meanwhile: answered below as stopped
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException && request.Op != SupervisorOp.QueryAvailability)
            { return new(SupervisorOutcome.Unconfirmed); }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException) { }
        }
        var answer = availability.Query(request.CallerAccount, request.TargetDevice);
        return request.Op == SupervisorOp.QueryAvailability
            ? new(SupervisorOutcome.Answered, Availability: answer)
            : new(SupervisorOutcome.NotAccepted, Availability: answer);
    }
}

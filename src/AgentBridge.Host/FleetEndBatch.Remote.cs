using System.Collections.Immutable;
using System.Text.Json;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Internal orchestration only: the future authenticated adapter must resolve targets and use
// the signed transport and receiving-host stop gate. These records are not an ingress contract.
internal static class FleetEndBatchRemote
{
    internal enum State { Ended, AlreadyEnded, Refused, Unproved }
    internal sealed record Target(string Session, string Machine);
    internal sealed record SessionResult(string Session, State Outcome, string? Reason = null);
    internal sealed record Request(Guid Id, string Machine, ImmutableArray<string> Sessions);
    internal sealed record Reply(Guid Id, string Machine, ImmutableArray<SessionResult> Sessions);
    internal sealed record MachineResult(string Machine, ImmutableArray<SessionResult> Sessions, string? Reason = null);
    internal sealed record Result(ImmutableArray<MachineResult> Machines, ImmutableArray<SessionResult> Sessions);

    internal static async Task<Result> RunAsync(Guid request, IReadOnlyList<Target> targets,
        Func<Request, CancellationToken, Task<Reply>> receive, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(receive);
        var snapshot = targets.ToImmutableArray();
        if (request == Guid.Empty || snapshot.Length is < 1 or > 200
            || snapshot.Any(t => t is null || !Wire.IsDeviceId(t.Machine) || t.Machine != t.Machine.ToLowerInvariant()
                || t.Session is not { Length: 16 }
                || !t.Session.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            || snapshot.Select(t => t.Session).Distinct(StringComparer.Ordinal).Count() != snapshot.Length)
        { throw new FleetLaunchDenied("bad-argument"); }
        ct.ThrowIfCancellationRequested();
        var requests = snapshot.GroupBy(t => t.Machine, StringComparer.Ordinal)
            .Select(g => new Request(request, g.Key, [.. g.Select(t => t.Session)])).ToArray();
        var machines = await Task.WhenAll(requests.Select(SendAsync));
        var bySession = machines.SelectMany(m => m.Sessions).ToDictionary(r => r.Session, StringComparer.Ordinal);
        return new([.. machines], [.. snapshot.Select(t => bySession[t.Session])]);

        async Task<MachineResult> SendAsync(Request input)
        {
            MachineResult Failed(State state, string reason) => new(input.Machine,
                [.. input.Sessions.Select(s => new SessionResult(s, state, state == State.Refused ? reason : null))], reason);
            Reply reply;
            try { reply = await receive(input, ct); }
            catch (LitePeerOfflineException) { return Failed(State.Refused, "target-offline"); }
            catch (LitePeerNotTrustedException) { return Failed(State.Refused, "peer-not-trusted"); }
            // These failures do not prove whether a receiver acted. Never resend or expose peer exception text.
            catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException
                or InvalidOperationException or UnauthorizedAccessException or InvalidDataException or HttpRequestException
                or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException
                or JsonException or HostErrorException or System.Security.Cryptography.CryptographicException)
            { return Failed(State.Unproved, "unavailable"); }
            if (reply is null || reply.Id != input.Id || reply.Machine != input.Machine || reply.Sessions.IsDefault
                || reply.Sessions.Length != input.Sessions.Length
                || reply.Sessions.Any(r => r is null || !input.Sessions.Contains(r.Session, StringComparer.Ordinal)
                    || !Enum.IsDefined(r.Outcome) || (r.Outcome == State.Refused) != (r.Reason is not null)
                    || r.Reason is { } reason && !FleetEndCommands.Reasons.Contains(reason, StringComparer.Ordinal))
                || reply.Sessions.Select(r => r.Session).Distinct(StringComparer.Ordinal).Count() != input.Sessions.Length)
            { return Failed(State.Unproved, "bad-argument"); }
            var rows = reply.Sessions.ToDictionary(r => r.Session, StringComparer.Ordinal);
            return new(input.Machine, [.. input.Sessions.Select(s => rows[s])]);
        }
    }
}

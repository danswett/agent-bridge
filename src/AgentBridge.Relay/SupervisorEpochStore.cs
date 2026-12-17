using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Roster;
using Azure;
using Azure.Identity;

namespace AgentBridge.Relay;

// Inert: the relay's durable transport lease epoch per host. Only a verified host epoch notice changes it, and
// only upward, so a replayed or older notice can never roll it back. It is kept across roster generations,
// because the lease epoch belongs to the host, not to the roster.
public sealed class SupervisorEpochStore(IRosterStore store, ILogger<SupervisorEpochStore> log,
    TimeProvider? clock = null)
{
    public Task<long> RaiseAsync(string account, RosterVerifier roster, SupervisorEpochNotice notice,
        CancellationToken ct = default) => RunAsync(async token =>
        {
            SupervisorDelegationVerifier.Verify(notice, account, roster);
            var name = Name(account, notice.Host);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var stored = await store.ReadAsync(name, token);
                token.ThrowIfCancellationRequested();
                var current = Lease(stored);
                if (notice.Lease <= current) { return current; }
                var body = JsonSerializer.SerializeToUtf8Bytes(new Stored(notice.Lease));
                if (await store.WriteAsync(name, body, stored?.ETag, token) is not null)
                {
                    token.ThrowIfCancellationRequested();
                    return notice.Lease;
                }
            }
            throw new SupervisorDelegationException("unavailable");
        }, ct);

    // Zero means the relay has never been told an epoch for this host.
    public Task<long> CurrentAsync(string account, string host, CancellationToken ct = default) => RunAsync(async token =>
        {
            if (!RelayTargetKeyStore.Account(account) || !RelayTargetKeyStore.Id(host))
            { throw new SupervisorDelegationException("record"); }
            var lease = Lease(await store.ReadAsync(Name(account, host), token));
            token.ThrowIfCancellationRequested();
            return lease;
        }, ct);

    sealed record Stored(long Lease);

    static long Lease(StoredRoster? stored)
    {
        if (stored is null) { return 0; }
        if (stored.Body.Length is 0 or > 64) { throw new InvalidDataException(); }
        var lease = JsonSerializer.Deserialize<Stored>(stored.Body)?.Lease ?? 0;
        return lease > 0 ? lease : throw new InvalidDataException();
    }

    static string Name(string account, string host) => "supervisor-epochs/v1/" +
        Convert.ToHexString(SHA256.HashData(Framing.F(Framing.Utf8(account), Framing.Utf8(host))));

    async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock ?? TimeProvider.System);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            timeout.Token.ThrowIfCancellationRequested();
            var result = await operation(timeout.Token).WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (SupervisorDelegationException e) { log.LogWarning("Supervisor epoch refused: {Code}", e.Code); throw; }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or InvalidDataException or JsonException or
            RequestFailedException or AuthenticationFailedException or HttpRequestException or OperationCanceledException or TimeoutException)
        {
            log.LogWarning("Supervisor epoch storage unavailable");
            throw new SupervisorDelegationException("unavailable");
        }
    }
}

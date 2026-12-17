using AgentBridge.Host.Lite;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// Routing metadata only. The actual send still checks the peer's channel key and signed envelope.
internal sealed record LiteFleetConnection(string Account, IReadOnlyList<PresenceEntry> Presence,
    Func<CancellationToken, Task<FleetRosterSnapshot>> ReadAsync, Func<bool> Current,
    Func<string, string?, CancellationToken, Task<FleetRosterSnapshot>>? ReadForIdAsync = null);

internal sealed class LiteFleetRoster(Func<LiteFleetConnection?> connection, ILiteMode mode, Func<string?> identityAccount, object accountGate) : IScopedFleetRoster
{
    public const string Trust = "own-account";

    public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await ReadScopedAsync(ct)).Machines;

    public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => ReadScopedAsync(null, null, ct);
    public Task<FleetRosterSnapshot> ReadForIdAsync(string id, string? machine, CancellationToken ct) => ReadScopedAsync(id, machine, ct);

    async Task<FleetRosterSnapshot> ReadScopedAsync(string? id, string? machine, CancellationToken ct)
    {
        CheckOn();
        var captured = connection() ?? throw new InvalidOperationException("refused: notSameAccount: no signed-in relay connection");
        CheckAccount(captured);
        FleetRosterSnapshot snapshot;
        try { snapshot = await (id is not null && captured.ReadForIdAsync is { } find ? find(id, machine, ct) : captured.ReadAsync(ct)); }
        finally { CheckOn(); CheckAccount(captured); }
        var hosts = captured.Presence.Where(p => p.Kind == "host").Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var machines = snapshot.Machines.Select(m => m with
        {
            Online = m.Online && hosts.Contains(m.Id), Verified = false,
            MessagingTrust = m.Online && hosts.Contains(m.Id) ? Trust : null,
        }).ToList();
        // Sign-in and reload share this gate. Never hold it across the relay read.
        lock (accountGate)
        {
            CheckOn();
            CheckAccount(captured, final: true);
            if (snapshot.FleetScope != captured.Account)
            {
                throw new InvalidOperationException("refused: notSameAccount: the fleet connection changed account during lookup");
            }
            return snapshot with
            {
                Completion = build => snapshot.CompleteRead(() => { lock (accountGate) { CheckOn(); CheckAccount(captured, final: true); var result = build(); CheckOn(); CheckAccount(captured, final: true); return result; } }),
                Machines = machines,
            };
        }
    }

    void CheckAccount(LiteFleetConnection captured, bool final = false)
    {
        if (string.IsNullOrWhiteSpace(captured.Account) || !captured.Current() || identityAccount() != captured.Account || final && !captured.Current())
        {
            throw new InvalidOperationException("refused: notSameAccount: the host account or fleet connection changed during lookup");
        }
    }

    void CheckOn()
    {
        if (!mode.On) { throw new InvalidOperationException("refused: off: own-account messaging is off or killed"); }
    }
}

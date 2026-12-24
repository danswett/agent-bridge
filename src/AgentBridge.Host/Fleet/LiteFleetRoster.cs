using AgentBridge.Host.Lite;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// Routing metadata only. The actual send still checks the peer's channel key and signed envelope.
internal sealed record LiteFleetConnection(string Account, IReadOnlyList<PresenceEntry> Presence,
    Func<CancellationToken, Task<FleetRosterSnapshot>> ReadAsync, Func<bool> Current,
    Func<string, string?, CancellationToken, Task<FleetRosterSnapshot>>? ReadForIdAsync = null);

internal sealed class LiteFleetRoster(Func<LiteFleetConnection?> connection, ILiteMode mode, Func<string?> identityAccount, object accountGate,
    RecentFleetActivity? activity = null, RelayFleetRoster? displayRoster = null) : IScopedFleetRoster
{
    public const string Trust = "own-account";
    // No usable relay connection (a reconnect, a host update or no sign-in): never evidence of another account (#5897).
    public const string NotConnected = "notConnected";

    public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await ReadScopedAsync(ct)).Machines;

    public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => ReadScopedAsync(null, null, ct);
    public Task<FleetRosterSnapshot> ReadForIdAsync(string id, string? machine, CancellationToken ct) => ReadScopedAsync(id, machine, ct);
    public bool HasRetainedDisplay => displayRoster?.HasRetainedDisplay == true;
    public IReadOnlyList<FleetMachine> Restored(string account) => displayRoster?.Restored(account) ?? [];

    // #7438 review: the same reads with no recent-activity rows, for an ownership check that only a published session may pass.
    internal LiteFleetRoster RegistryOnly() => new(connection, mode, identityAccount, accountGate, null, displayRoster);

    public async Task<FleetRosterSnapshot> ReadDisplayAsync(CancellationToken ct)
    {
        CheckOn();
        if (displayRoster?.HasRetainedDisplay != true) { return await ReadScopedAsync(ct); }
        var snapshot = await displayRoster.ReadDisplayAsync(ct);
        CheckOn();
        return snapshot with { Completion = build => { lock (accountGate) { CheckOn(); return snapshot.CompleteRead(() => { var result = build(); CheckOn(); return result; }); } } };
    }

    // #5897: host updates and relay redeploys reconnect hosts, and a lookup caught across the reconnect was refused as notSameAccount,
    // blocking same-person launches. A replacement connection of the same account is read once more, wholly from that connection;
    // a second replacement, or any account difference (including from the first attempt's account), still refuses, and nothing read
    // from the old connection is used.
    async Task<FleetRosterSnapshot> ReadScopedAsync(string? id, string? machine, CancellationToken ct)
    {
        try { return await ReadOnceAsync(id, machine, null, ct); }
        catch (ConnectionReplaced replaced) { return await ReadOnceAsync(id, machine, replaced.Account, ct); }
    }

    async Task<FleetRosterSnapshot> ReadOnceAsync(string? id, string? machine, string? pinned, CancellationToken ct)
    {
        CheckOn();
        var mayRetry = pinned is null;
        var identity = identityAccount();
        CheckLookupAccount(identity);
        var captured = connection();
        if (captured is null)
        {
            var message = $"refused: {NotConnected}: this host has no relay connection right now"
                + $" (signed in as {Redact(identity)}); nothing was sent. Retry after it reconnects; if `agent-bridge whoami` shows it"
                + " is not signed in, the person runs `agent-bridge sign-in` at this machine";
            throw id is not null && !string.IsNullOrWhiteSpace(identity) ? new ReconnectPending(message) : new InvalidOperationException(message);
        }
        if (!mayRetry && captured.Account != pinned) { throw Mismatch(pinned, captured.Account, "its relay reconnected for"); }
        CheckAccount(captured, mayRetry);
        CheckLookupAccount(captured.Account);
        FleetRosterSnapshot snapshot;
        try { snapshot = await (id is not null && captured.ReadForIdAsync is { } find ? find(id, machine, ct) : captured.ReadAsync(ct)); }
        catch (Exception e) when (id is not null && activity is not null && FleetList.TransientLookup(e))
        {
            var remembered = activity.Read(captured.Account, id, machine)
                .Where(m => captured.Presence.Any(p => p.Kind == "host" && p.Id == m.Id)).ToList();
            if (remembered.Count == 0) { throw; }
            snapshot = new(captured.Account, remembered);
        }
        finally { CheckOn(); CheckAccount(captured, mayRetry); }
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
            CheckAccount(captured, mayRetry, final: true);
            if (snapshot.FleetScope != captured.Account) { throw Mismatch(captured.Account, snapshot.FleetScope, "its fleet registry answered for"); }
            // A current registry match keeps its exact execution metadata. Activity fills only a routing miss.
            if (id is not null && !machines.Any(m => m.Online && FleetSessionIndex.Find(m.Sessions, id).Any())
                && activity?.Read(captured.Account, id, machine).Where(m => hosts.Contains(m.Id)
                    && !machines.Any(current => HasNewerEnd(current, m, id))).ToList() is { Count: > 0 } recent)
            {
                machines = machines.Where(m => !recent.Any(r => r.Id == m.Id)).Concat(recent).ToList();
            }
            return snapshot with
            {
                // The registry snapshot's own completion guard refuses a sign-in change without naming accounts, so this host's account check
                // runs first, under the same gate held through that guard, and the person gets notSameAccount with both accounts and the fix.
                Completion = build =>
                {
                    lock (accountGate)
                    {
                        CheckOn();
                        CheckAccount(captured, final: true);
                        return snapshot.CompleteRead(() => { lock (accountGate) { CheckOn(); CheckAccount(captured, final: true); var result = build(); CheckOn(); CheckAccount(captured, final: true); return result; } });
                    }
                },
                Machines = machines,
            };
        }
    }

    static bool HasNewerEnd(FleetMachine current, FleetMachine recent, string id) =>
        current.Id == recent.Id && FleetLookupOutcome.Covers(current) && current.Sessions.Any(s =>
            s.State is "ended" or "dead" && !FleetSessionMatch.IsStale(s) && FleetSessionMatch.MatchesId(s.Node, s.SessionId, id)
            && recent.Sessions.All(a => s.Since.ToUnixTimeSeconds() > a.Since.ToUnixTimeSeconds()));

    // Current() is sampled before the identity read and, on the final check, again after it, so a switch between them cannot pass.
    // A missing or differing account claim always fails closed; only a same-account replacement may be read again, once.
    void CheckAccount(LiteFleetConnection captured, bool mayRetry = false, bool final = false)
    {
        var current = captured.Current();
        var identity = identityAccount();
        if (string.IsNullOrWhiteSpace(captured.Account) || string.IsNullOrWhiteSpace(identity) || identity != captured.Account)
        { throw Mismatch(identity, captured.Account, "its relay connection is for"); }
        if (!current || final && !captured.Current())
        {
            if (mayRetry) { throw new ConnectionReplaced(captured.Account); }
            // A retry's connection replaced again by another account is an account difference, not a reconnect: name it.
            var replacement = connection();
            if (replacement is not null && replacement.Account != captured.Account)
            { throw Mismatch(identity, replacement.Account, "its relay reconnected for"); }
            var message = $"refused: {NotConnected}: this host's relay connection (same account, {Redact(identity)})"
                + " changed again during lookup; nothing was sent. Retry once the host stays connected";
            throw replacement is null && RegistryReads.LookupAccount is not null ? new ReconnectPending(message) : new InvalidOperationException(message);
        }
    }

    static void CheckLookupAccount(string? account)
    {
        if (!string.IsNullOrWhiteSpace(account) && RegistryReads.LookupAccount is { } first && (first.Value ??= account) != account)
        { throw Mismatch(first.Value, account, "its relay reconnected for"); }
    }

    internal sealed class ReconnectPending(string message) : InvalidOperationException(message);

    static InvalidOperationException Mismatch(string? host, string? other, string relation) => new(
        $"refused: notSameAccount: this host is signed in as {Redact(host)} but {relation} {Redact(other)}; nothing was sent."
        + " To fix, the person runs `agent-bridge whoami` on each host and `agent-bridge sign-in` at the one that differs, so every host uses one account");

    // Account ids are shown only by their last four characters.
    static string Redact(string? account) => string.IsNullOrWhiteSpace(account) ? "(not signed in)"
        : "account ..." + (account.Length > 4 ? account[^4..] : "");

    sealed class ConnectionReplaced(string account) : Exception { public string Account { get; } = account; }

    void CheckOn()
    {
        if (!mode.On) { throw new InvalidOperationException("refused: off: own-account messaging is off or killed"); }
    }
}

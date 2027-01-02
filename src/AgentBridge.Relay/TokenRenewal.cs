using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Roster;

namespace AgentBridge.Relay;

// Relay token renewal (owner decision Dec 15, 2026: "Tokens should auto renew"; Eng m196/m197 conditions, with the owner's override
// that there is no absolute cap: renewal goes on while the device keeps proving its key and neither it nor the account is removed).
// A token lasts TokenLifetime and was checked only as a connection opened, so a host connected past its end was refused at its next
// reconnect and stayed off its fleet until a person signed it in again (one VM at the 14021 update). Here a host that has just passed
// BOTH the token and its device-key proof, whose token is still valid with less than Window left, and whose device the account's
// roster has not removed, is given a fresh token for the same account with a new TokenLifetime, at most once per MinInterval per
// device. An expired token is never renewed (it was refused before this), nor is one presented without the key proof (the
// connection ends before this). The token travels only in the admitted connection's ready frame; it is never logged.
public sealed class TokenRenewal(RelayOptions options, Tokens tokens, TimeProvider time, ILogger log)
{
    readonly ConcurrentDictionary<string, DateTimeOffset> renewed = new(StringComparer.Ordinal);
    // Audit names account and device by a keyed digest, as relay logs carry no identities (design §5.10).
    readonly byte[] auditKey = HMACSHA256.HashData(string.IsNullOrEmpty(options.TokenKey) ? RandomNumberGenerator.GetBytes(32)
        : Convert.FromBase64String(options.TokenKey), "token-renewal-audit"u8);

    // knownBefore: the account's machine roster knew this device before this connection. A key proof proves only the key sent with
    // it, and tokens are not bound to a device (a machine's app connects with its host's token and its own key), so a device new to
    // the account is never renewed on its first connection: a token used from a new machine shows that machine in the account's
    // machine list before it can be renewed. Eng to rule on binding tokens to the host and its app together (#7608).
    internal int Tracked => renewed.Count;

    // admission: the shared device roster, read when called, with the signed roster's kind for an approved device.
    public async Task<(string Token, DateTimeOffset ExpiresAt)?> OfferAsync(Account account, string deviceId, string kind, DateTimeOffset tokenExpires,
        bool knownBefore, Func<Task<(DeviceRoster.Admission Admission, string? Kind)>> admission)
    {
        var o = options.TokenRenewal;
        var now = time.GetUtcNow();
        // Hosts save a renewal like a sign-in; other kinds do not yet, so they are not sent one.
        if (!o.Enabled || kind != "host" || tokenExpires <= now || tokenExpires - now >= o.Window || !knownBefore) { return null; }
        // Read again after every await before it, so a removal or switch committed meanwhile on any replica is seen (#7627
        // r5057586776); in enforce the signed roster's kind must be a host, not only the kind the hello named (#7627 review).
        var (admitted, rosterKind) = await admission();
        if (admitted is not DeviceRoster.Admission.Open && (admitted, rosterKind) is not (DeviceRoster.Admission.Approved, RosterKinds.Host)) { return null; }
        now = time.GetUtcNow();
        var device = account.Id + "/" + deviceId;
        var due = true;
        renewed.AddOrUpdate(device, now, (_, last) => (due = now - last >= o.MinInterval) ? now : last);
        if (!due) { return null; }
        // An entry past the interval limits nothing: dropped, so this holds only the devices renewed within it (#7627 review).
        foreach (var (key, at) in renewed) { if (now - at >= o.MinInterval) { renewed.TryRemove(new(key, at)); } }
        var (token, expires) = tokens.Issue(account);
        log.LogInformation("token renewed: account {Account} device {Device} until {Expires:yyyy-MM-dd}", Digest(account.Id), Digest(deviceId), expires);
        return (token, expires);
    }

    string Digest(string value) => Convert.ToHexString(HMACSHA256.HashData(auditKey, Encoding.UTF8.GetBytes(value)), 0, 4).ToLowerInvariant();
}

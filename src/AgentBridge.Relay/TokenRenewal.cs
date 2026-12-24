using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Transport;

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
    // bind: the fresh token is bound to deviceId (A3, Eng m200 (2)): for a host whose token already is, or that said in hello it
    // understands bound tokens (so it gives its app a token of the app's own; AppToken). An older host's stays unbound.
    public (string Token, DateTimeOffset ExpiresAt)? Offer(Account account, string deviceId, string kind, DateTimeOffset tokenExpires,
        bool knownBefore, DeviceRoster.Admission admission, bool bind = false)
    {
        var o = options.TokenRenewal;
        var now = time.GetUtcNow();
        // Hosts save a renewal like a sign-in; other kinds do not yet, so they are not sent one.
        if (!o.Enabled || kind != "host" || admission is not (DeviceRoster.Admission.Open or DeviceRoster.Admission.Approved)
            || tokenExpires <= now || tokenExpires - now >= o.Window || !knownBefore) { return null; }
        var device = account.Id + "/" + deviceId;
        var due = true;
        renewed.AddOrUpdate(device, now, (_, last) => (due = now - last >= o.MinInterval) ? now : last);
        if (!due) { return null; }
        var (token, expires) = tokens.Issue(account, renewed: true, device: bind ? deviceId : null);
        log.LogInformation("token renewed: account {Account} device {Device} until {Expires:yyyy-MM-dd}", Digest(account.Id), Digest(deviceId), expires);
        return (token, expires);
    }

    // A token for the app beside a host (A3, Eng m201): bound to the app's device id, for kind app only, ending when the host's does,
    // so it is never renewed under the host's token and outlives nothing. Only a host whose own token is bound to it, admitted, gets one.
    // Eng m210 (4): at most MaxAppDevices distinct app devices per host within a token lifetime (a changed app key gets a fresh
    // token; the old one lasts only to its own end), and at most MaxAppTokensPerHour issued per host. The kill switch stops them all.
    public const int MaxAppDevices = 4, MaxAppTokensPerHour = 10;
    readonly ConcurrentDictionary<string, AppIssues> appIssues = new(StringComparer.Ordinal);
    sealed class AppIssues
    {
        public readonly Dictionary<string, DateTimeOffset> Devices = new(StringComparer.Ordinal);
        public readonly Queue<DateTimeOffset> Recent = new();
        // Set under its lock when the sweep takes it out; a request holding it then takes a fresh one, so no limit is reset early.
        public bool Gone;
        public void Prune(DateTimeOffset now, TimeSpan lifetime)
        {
            foreach (var old in Devices.Where(p => now - p.Value >= lifetime).Select(p => p.Key).ToList()) { Devices.Remove(old); }
            while (Recent.TryPeek(out var at) && now - at >= TimeSpan.FromHours(1)) { Recent.Dequeue(); }
        }
    }
    long appRequests;

    // Every 64 requests: hosts with nothing left inside either window go, so the table holds only hosts with live limits.
    void SweepAppIssues(DateTimeOffset now)
    {
        if (Interlocked.Increment(ref appRequests) % 64 != 0) { return; }
        foreach (var (key, entry) in appIssues)
        {
            lock (entry)
            {
                entry.Prune(now, options.TokenLifetime);
                if (entry.Devices.Count == 0 && entry.Recent.Count == 0) { entry.Gone = true; appIssues.TryRemove(new(key, entry)); }
            }
        }
    }

    public (string Token, DateTimeOffset ExpiresAt)? AppToken(Account account, string hostDevice, string? hostBound, DateTimeOffset hostExpires,
        string appDevice, DeviceRoster.Admission admission, out string refused)
    {
        var now = time.GetUtcNow();
        refused = "not-issued";
        if (!options.TokenRenewal.Enabled || hostBound != hostDevice || !Wire.IsDeviceId(appDevice) || appDevice == hostDevice || hostExpires <= now
            || admission is not (DeviceRoster.Admission.Open or DeviceRoster.Admission.Approved)) { return null; }
        SweepAppIssues(now);
        while (true)
        {
            var issues = appIssues.GetOrAdd(account.Id + "/" + hostDevice, _ => new());
            lock (issues)
            {
                if (issues.Gone) { continue; }
                issues.Prune(now, options.TokenLifetime);
                if (!issues.Devices.ContainsKey(appDevice) && issues.Devices.Count >= MaxAppDevices) { refused = "too-many-apps"; return null; }
                if (issues.Recent.Count >= MaxAppTokensPerHour) { refused = "rate-limited"; return null; }
                issues.Devices[appDevice] = now;
                issues.Recent.Enqueue(now);
                break;
            }
        }
        var (token, expires) = tokens.Issue(account, device: appDevice, app: true, until: hostExpires, host: hostDevice);
        log.LogInformation("app token issued: account {Account} host {Host} app {App} until {Expires:yyyy-MM-dd}", Digest(account.Id), Digest(hostDevice), Digest(appDevice), expires);
        return (token, expires);
    }

    // How the account's machine list marks a host new to the account (Eng m201, residual (i)): one whose first connection came with a
    // renewed token, or one with under Window left, is what a token taken from another machine looks like. Null for any other.
    public string? FirstTokenMark(bool renewedToken, DateTimeOffset tokenExpires) =>
        renewedToken ? FirstTokens.Renewed : tokenExpires - time.GetUtcNow() < options.TokenRenewal.Window ? FirstTokens.NearExpiry : null;

    string Digest(string value) => Convert.ToHexString(HMACSHA256.HashData(auditKey, Encoding.UTF8.GetBytes(value)), 0, 4).ToLowerInvariant();
}

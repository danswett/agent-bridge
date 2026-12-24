using System.Collections.Concurrent;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// The app beside this host connects to the relay with a token of its own once the host's is bound to the host's device (A3; Eng
// m200, m201): a bound token is for the host's key alone, and the app has its own key. The relay mints the app's over this host's
// key-proven connection (RelayClient.AppTokenAsync), bound to the device id of the app's key and ending with the host's token; one is kept per app
// device until the host's token changes (a renewal or sign-in) or it ends. A host whose token is not bound gives the app its own, as
// before.
internal sealed class HostAppTokens(Func<RelayClient?> relay, TimeProvider time)
{
    readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Ends, string HostToken)> issued = new(StringComparer.Ordinal);

    // appPub: the app's public key, checked on the curve by the caller; the token is bound to the device id derived from it, so a changed
    // key gets a fresh token (Eng m210 (1), (4)).
    public async Task<RelayAccount> ForAsync(RelayAccount host, byte[]? appPub, CancellationToken ct)
    {
        if (RelayToken.Device(host.Token) is null) { return host; }
        if (appPub is null) { throw new InvalidOperationException("this host's sign-in is its own: the app must give its public key to get one of its own"); }
        var app = Wire.DeviceId(appPub);
        if (issued.TryGetValue(app, out var kept) && kept.HostToken == host.Token && kept.Ends > time.GetUtcNow()) { return host with { Token = kept.Token }; }
        if (relay() is not { } r || r.AccountId != host.AccountId || !Uri.TryCreate(host.Relay, UriKind.Absolute, out var at) || r.Relay != at)
        { throw new InvalidOperationException("this host is not connected to the relay yet; the app asks again shortly"); }
        var token = await r.AppTokenAsync(appPub, ct) ?? throw new InvalidOperationException("the relay did not give the app a sign-in of its own; it asks again shortly");
        issued[app] = (token.Token, token.ExpiresAt, host.Token);
        return host with { Token = token.Token };
    }
}

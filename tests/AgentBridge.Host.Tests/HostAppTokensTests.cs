using AgentBridge.Local;
using AgentBridge.Relay;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentBridge.Host.Tests;

// The app's own token (A3): a host whose token is bound to its key gets its app one bound to the app's, over its own connection, and
// keeps it until its own token changes; a host whose token is not bound gives the app its own, as before.
public sealed class HostAppTokensTests
{
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_bound_hosts_app_gets_a_token_of_its_own_kept_until_the_hosts_changes()
    {
        await using var relay = await TestRelay.StartAsync(o => o.Roster.Backend = "memory");
        var tokens = relay.App.Services.GetRequiredService<Tokens>();
        using var hostKey = P256KeyPair.Generate();
        using var appKey = P256KeyPair.Generate();
        var account = new Account("91", "jo");
        var credential = new RelayAccount(relay.Url.ToString(), tokens.Issue(account, device: Wire.DeviceId(hostKey.Public)).Token, "91", "jo");
        RelayClient? live = null;
        var appTokens = new HostAppTokens(() => live, TimeProvider.System);
        var appDevice = Wire.DeviceId(appKey.Public);

        // Not connected yet: the app asks again.
        await Assert.ThrowsAsync<InvalidOperationException>(() => appTokens.ForAsync(credential, appKey.Public, default));
        await using var host = await RelayClient.ConnectAsync(relay.Url, credential.Token, hostKey, "vm", "host", boundTokens: true);
        live = host;
        var forApp = await appTokens.ForAsync(credential, appKey.Public, default);
        Assert.Equal(appDevice, RelayToken.Device(forApp.Token));
        Assert.Equal((credential.Relay, credential.AccountId), (forApp.Relay, forApp.AccountId));
        await using (var app = await RelayClient.ConnectAsync(relay.Url, forApp.Token, appKey, "app", "app")) { Assert.Equal("91", app.AccountId); }

        // Kept without asking the relay, until the host's own token changes.
        live = null;
        Assert.Equal(forApp.Token, (await appTokens.ForAsync(credential, appKey.Public, default)).Token);
        var renewed = credential with { Token = tokens.Issue(account, renewed: true, device: Wire.DeviceId(hostKey.Public)).Token };
        await Assert.ThrowsAsync<InvalidOperationException>(() => appTokens.ForAsync(renewed, appKey.Public, default));
        // A changed app key is a different device: it gets a fresh token of its own, never the old key's (Eng m210 (4)).
        live = host;
        using var newKey = P256KeyPair.Generate();
        var fresh = await appTokens.ForAsync(credential, newKey.Public, default);
        Assert.Equal(Wire.DeviceId(newKey.Public), RelayToken.Device(fresh.Token));
        live = null;
        // An app that gives no key gets nothing it could not use.
        await Assert.ThrowsAsync<InvalidOperationException>(() => appTokens.ForAsync(credential, null, default));

        var unbound = credential with { Token = tokens.Issue(account).Token };
        Assert.Same(unbound, await appTokens.ForAsync(unbound, null, default));
    }
}

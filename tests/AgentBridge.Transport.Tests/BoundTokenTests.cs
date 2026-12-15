using AgentBridge.Relay;
using AgentBridge.Transport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentBridge.Transport.Tests;

// Device-bound tokens and the host/app token pair (A3; Eng m200, m201): a token bound to a device is for that device's key alone, a
// host's renewals bind its token once it says it can give its app one of the app's own, and an app's token is the app's alone, ends with
// its host's and is never renewed.
public sealed class BoundTokenTests
{
    static async Task<RelayRefusedException> RefusedAsync(TestRelay relay, string token, P256KeyPair key, string kind) =>
        await Assert.ThrowsAsync<RelayRefusedException>(() => RelayClient.ConnectAsync(relay.Url, token, key, "x", kind));

    static TokenClaims Claims(TestRelay relay, string token)
    {
        Assert.NotNull(relay.App.Services.GetRequiredService<Tokens>().Validate(token, out TokenClaims? claims));
        return claims!;
    }

    // Eng m200 (1), (3): only the key the device id derives from can use a bound token; anyone else is refused as a bad token is.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_sign_in_that_names_its_device_gets_a_token_only_that_devices_key_can_use()
    {
        await using var relay = await TestRelay.StartAsync();
        using var host = P256KeyPair.Generate();
        using var thief = P256KeyPair.Generate();
        var signedIn = await SignIn.DeviceFlowAsync(relay.Http, relay.Url, (code, _) => relay.GitHub.Approve(code, new GitHubUser(81, "gale")), device: Wire.DeviceId(host.Public));
        Assert.Equal(Wire.DeviceId(host.Public), Claims(relay, signedIn.Token).Device);

        await (await RelayClient.ConnectAsync(relay.Url, signedIn.Token, host, "vm", "host")).DisposeAsync();
        Assert.Equal(CloseCodes.AuthFailed, (await RefusedAsync(relay, signedIn.Token, thief, "host")).Code);
        Assert.Equal(CloseCodes.AuthFailed, (await RefusedAsync(relay, signedIn.Token, thief, "app")).Code);
        // The same refusal as a token that is not one at all: nothing says which device it is bound to.
        Assert.Equal(CloseCodes.AuthFailed, (await RefusedAsync(relay, signedIn.Token + "x", thief, "host")).Code);
        // Without a device, as from an older host: unbound, as before.
        Assert.Null(Claims(relay, (await relay.SignInAsync(new GitHubUser(81, "gale"))).Token).Device);
    }

    // Eng m200 (2): an unbound token renews only on a device the account knew; the renewal binds it to the host that says it can give
    // its app a token, and stays unbound for an older host.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_renewal_binds_the_token_of_a_host_that_gives_its_app_its_own(bool boundTokens)
    {
        await using var relay = await TestRelay.StartAsync(o => { o.TokenLifetime = TimeSpan.FromDays(5); o.Roster.Backend = "memory"; });
        var token = relay.TokenFor(82, "hale");
        using var key = P256KeyPair.Generate();
        await (await RelayClient.ConnectAsync(relay.Url, token, key, "vm", "host", boundTokens: boundTokens)).DisposeAsync();
        await using var again = await RelayClient.ConnectAsync(relay.Url, token, key, "vm", "host", boundTokens: boundTokens);
        Assert.NotNull(again.Renewal);
        Assert.Equal(boundTokens ? Wire.DeviceId(key.Public) : null, Claims(relay, again.Renewal!.Value.Token).Device);
        // Bound by that renewal, it gets its app a token on the same connection, without reconnecting.
        using var appKey = P256KeyPair.Generate();
        Assert.Equal(boundTokens, await again.AppTokenAsync(Wire.DeviceId(appKey.Public)) is not null);
    }

    // Eng m201: the app gets its own token from its host, bound to the app's key, for kind app only, ending with the host's, and a host
    // whose token is not bound gets none.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_bound_host_gets_its_app_a_token_of_the_apps_own_that_ends_with_its_own_and_is_never_renewed()
    {
        await using var relay = await TestRelay.StartAsync(o => o.Roster.Backend = "memory");
        var tokens = relay.App.Services.GetRequiredService<Tokens>();
        using var hostKey = P256KeyPair.Generate();
        using var appKey = P256KeyPair.Generate();
        using var other = P256KeyPair.Generate();
        var account = new Account("83", "ida");
        var (hostToken, hostEnds) = tokens.Issue(account, device: Wire.DeviceId(hostKey.Public), until: DateTimeOffset.UtcNow.AddDays(3));
        await using var host = await RelayClient.ConnectAsync(relay.Url, hostToken, hostKey, "vm", "host", boundTokens: true);

        var appToken = await host.AppTokenAsync(Wire.DeviceId(appKey.Public));
        Assert.NotNull(appToken);
        Assert.Equal(hostEnds.ToUnixTimeSeconds(), appToken!.Value.ExpiresAt.ToUnixTimeSeconds());
        var claims = Claims(relay, appToken.Value.Token);
        Assert.True(claims.App);
        Assert.Equal(Wire.DeviceId(appKey.Public), claims.Device);
        await using var app = await RelayClient.ConnectAsync(relay.Url, appToken.Value.Token, appKey, "app", "app");
        Assert.Equal("83", app.AccountId);
        // Not as a host (which could renew it), and not with any other key.
        Assert.Equal(CloseCodes.AuthFailed, (await RefusedAsync(relay, appToken.Value.Token, appKey, "host")).Code);
        Assert.Equal(CloseCodes.AuthFailed, (await RefusedAsync(relay, appToken.Value.Token, other, "app")).Code);
        Assert.Null(await app.RenewTokenAsync(appKey));
        // An app cannot get one, nor a host for itself.
        Assert.Null(await app.AppTokenAsync(Wire.DeviceId(other.Public)));
        Assert.Null(await host.AppTokenAsync(Wire.DeviceId(hostKey.Public)));

        await using var legacy = await RelayClient.ConnectAsync(relay.Url, tokens.Issue(account).Token, other, "old", "host", boundTokens: true);
        Assert.Null(await legacy.AppTokenAsync(Wire.DeviceId(appKey.Public)));
    }
}

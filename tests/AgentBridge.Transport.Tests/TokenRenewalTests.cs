using AgentBridge.Relay;
using AgentBridge.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

// Relay token renewal (owner decision Dec 15, Eng m196/m197; #7608, one VM's lapsed sign-in): a host past its token and key proof whose
// still-valid token ends within the window gets a fresh one, only on a device its account already knew, once per day per device, never
// logged, and saved by the host so that a failed save keeps the token before it.
public sealed class TokenRenewalTests
{
    sealed class Capture : ILogger
    {
        public readonly List<string> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    static readonly Account Dana = new("4242", "dana");
    const string Device = "0123456789abcdef0123456789abcdef";
    readonly FakeTimeProvider time = new(DateTimeOffset.UtcNow);
    readonly RelayOptions options = new() { TokenKey = Convert.ToBase64String(new byte[32]) };
    readonly Capture log = new();

    (TokenRenewal Renewal, Tokens Tokens) Make() { var tokens = new Tokens(options, NullLogger<Tokens>.Instance); return (new TokenRenewal(options, tokens, time, log), tokens); }

    [Fact]
    public void A_known_hosts_token_within_its_last_ten_days_is_renewed_once_a_day_and_never_logged()
    {
        var (renewal, tokens) = Make();
        var ends = time.GetUtcNow().AddDays(9);
        var renewed = renewal.Offer(Dana, Device, "host", ends, knownBefore: true, DeviceRoster.Admission.Approved);
        Assert.NotNull(renewed);
        Assert.Equal(Dana, tokens.Validate(renewed!.Value.Token, out var expires, out var wasRenewed));
        Assert.True(wasRenewed);
        tokens.Validate(tokens.Issue(Dana).Token, out _, out var signedIn);
        Assert.False(signedIn);
        Assert.True(expires > ends.AddDays(20));
        Assert.Null(renewal.Offer(Dana, Device, "host", ends, knownBefore: true, DeviceRoster.Admission.Open));
        time.Advance(TimeSpan.FromHours(24));
        Assert.NotNull(renewal.Offer(Dana, Device, "host", ends, knownBefore: true, DeviceRoster.Admission.Open));

        Assert.Equal(2, log.Lines.Count(l => l.StartsWith("token renewed", StringComparison.Ordinal)));
        Assert.DoesNotContain(log.Lines, l => l.Contains(renewed.Value.Token, StringComparison.Ordinal) || l.Contains("4242", StringComparison.Ordinal)
            || l.Contains(Device, StringComparison.Ordinal) || l.Contains("dana", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(11, true, "host", DeviceRoster.Admission.Approved, true)]   // more than ten days left
    [InlineData(-1, true, "host", DeviceRoster.Admission.Approved, true)]   // expired: a person signs in again
    [InlineData(9, false, "host", DeviceRoster.Admission.Approved, true)]   // a device new to the account
    [InlineData(9, true, "host", DeviceRoster.Admission.Pending, true)]
    [InlineData(9, true, "host", DeviceRoster.Admission.Removed, true)]
    [InlineData(9, true, "host", DeviceRoster.Admission.Unavailable, true)]
    [InlineData(9, true, "app", DeviceRoster.Admission.Approved, true)]     // only hosts save one
    [InlineData(9, true, "host", DeviceRoster.Admission.Approved, false)]   // the kill switch
    public void Anything_else_is_not_renewed(int daysLeft, bool knownBefore, string kind, DeviceRoster.Admission admission, bool enabled)
    {
        options.TokenRenewal.Enabled = enabled;
        var (renewal, _) = Make();
        Assert.Null(renewal.Offer(Dana, Device, kind, time.GetUtcNow().AddDays(daysLeft), knownBefore, admission));
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task A_host_reconnecting_near_its_tokens_end_is_given_a_fresh_one_it_can_use()
    {
        await using var relay = await TestRelay.StartAsync(o => { o.TokenLifetime = TimeSpan.FromDays(5); o.Roster.Backend = "memory"; });
        var account = await relay.SignInAsync(new GitHubUser(77, "dana"));
        using var key = P256KeyPair.Generate();
        async Task<(string Token, DateTimeOffset ExpiresAt)?> Connect(string token, string kind = "host")
        {
            await using var c = await RelayClient.ConnectAsync(relay.Url, token, key, "vm", kind, CancellationToken.None);
            return c.Renewal;
        }
        // New to the account: not on its first connection.
        Assert.Null(await Connect(account.Token));
        Assert.Null(await Connect(account.Token, "app"));
        var renewed = await Connect(account.Token);
        Assert.NotNull(renewed);
        // Issued in the same second as the sign-in here, so equal; days later in use, a new expiry.
        Assert.True(renewed!.Value.ExpiresAt >= RelayToken.ExpiresAt(account.Token));
        // The fresh token is the account's, and the relay takes it; a day passes before another.
        Assert.Null(await Connect(renewed.Value.Token));
    }

    // Eng m197: a connection open past the window renews only after a FRESH challenge to the key it proved at admission, under a label
    // of its own, with the same rules: a known host, once a day.
    [Fact]
    public async Task A_host_connected_for_weeks_renews_after_a_fresh_proof_of_its_own_key()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var relay = await TestRelay.StartAsync(o => { o.LogTime = clock; o.Roster.Backend = "memory"; });
        var account = await relay.SignInAsync(new GitHubUser(78, "erin"));
        using var key = P256KeyPair.Generate();
        using var thief = P256KeyPair.Generate();
        // Its first connection lists it; the next is a known host's, with thirty days left, so nothing is renewed at admission.
        await (await RelayClient.ConnectAsync(relay.Url, account.Token, key, "vm", "host")).DisposeAsync();
        await using var host = await RelayClient.ConnectAsync(relay.Url, account.Token, key, "vm", "host");
        Assert.Null(host.Renewal);
        // Twenty days left: not yet.
        clock.Advance(TimeSpan.FromDays(10));
        Assert.Null(await host.RenewTokenAsync(key));
        clock.Advance(TimeSpan.FromDays(15));
        // Another key cannot answer this connection's challenge.
        Assert.Null(await host.RenewTokenAsync(thief));
        var renewed = await host.RenewTokenAsync(key);
        Assert.NotNull(renewed);
        Assert.Null(await host.RenewTokenAsync(key));
        await using var again = await RelayClient.ConnectAsync(relay.Url, renewed!.Value.Token, key, "vm", "host");
        Assert.Equal(host.AccountId, again.AccountId);
        await using var app = await RelayClient.ConnectAsync(relay.Url, account.Token, P256KeyPair.Generate(), "app", "app");
        Assert.Null(await app.RenewTokenAsync(key));
    }

    [Fact]
    public async Task A_device_new_to_the_account_is_not_renewed_on_that_connection_however_long_it_stays()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var relay = await TestRelay.StartAsync(o => { o.LogTime = clock; o.Roster.Backend = "memory"; });
        var account = await relay.SignInAsync(new GitHubUser(79, "finn"));
        using var key = P256KeyPair.Generate();
        await using var first = await RelayClient.ConnectAsync(relay.Url, account.Token, key, "vm", "host");
        clock.Advance(TimeSpan.FromDays(25));
        Assert.Null(await first.RenewTokenAsync(key));
    }

    [Fact]
    public void A_renewal_proof_is_never_an_admission_proof()
    {
        var secret = new byte[32];
        var nonce = new byte[32];
        Assert.NotEqual(Wire.ProofMac(secret, nonce, "4242"), Wire.RenewProofMac(secret, nonce, "4242"));
    }

    [Fact]
    public void A_renewal_is_saved_whole_or_not_at_all()
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-renew-" + Guid.NewGuid().ToString("N"));
        try
        {
            var identity = Identity.Load("p", KeyStorage.File, root);
            var signedIn = new SignInResult("old.token", "4242", "dana");
            identity.Save(signedIn);
            // Only for the sign-in the connection was made with.
            Assert.False(identity.SaveRenewal("other.token", "new.token"));
            Assert.True(identity.SaveRenewal("old.token", "new.token"));
            Assert.Equal("new.token", identity.Account!.Token);
            Assert.Equal("new.token", Identity.Load("p", KeyStorage.File, root).Account!.Token);
            Assert.False(identity.SaveRenewal("new.token", ""));
            // Another process signed in since: its sign-in stays.
            var other = Identity.Load("p", KeyStorage.File, root);
            other.Save(new SignInResult("cli.token", "4242", "dana"));
            Assert.False(identity.SaveRenewal("new.token", "renewed.token"));
            Assert.Equal("cli.token", Identity.Load("p", KeyStorage.File, root).Account!.Token);
            // A save that cannot finish leaves the token before it, in memory and on disk.
            Assert.True(identity.ReloadAccount());
            Directory.CreateDirectory(Path.Combine(identity.Folder, "account.json.renew"));
            Assert.False(identity.SaveRenewal("cli.token", "newer.token"));
            Assert.Equal("cli.token", identity.Account!.Token);
            Assert.Equal("cli.token", Identity.Load("p", KeyStorage.File, root).Account!.Token);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}

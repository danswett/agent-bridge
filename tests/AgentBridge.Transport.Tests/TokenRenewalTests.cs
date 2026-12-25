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
        Assert.Equal(Dana, tokens.Validate(renewed!.Value.Token, out var expires));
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

    // #7627 review: a fresh relay (restarted, or the account evicted) has not read the account's stored roster when the host's first
    // reconnect is admitted; a host that roster knows is still renewed then.
    [Fact]
    public async Task A_host_its_stored_roster_knows_is_renewed_on_its_first_reconnect_to_a_fresh_relay()
    {
        var store = new MemoryRosterStore();
        var tokenKey = Convert.ToBase64String(new byte[32]);
        void Configure(RelayOptions o) { o.TokenKey = tokenKey; o.TokenLifetime = TimeSpan.FromDays(5); o.Roster.Store = store; }
        using var key = P256KeyPair.Generate();
        string token;
        await using (var relay = await TestRelay.StartAsync(Configure))
        {
            token = (await relay.SignInAsync(new GitHubUser(77, "dana"))).Token;
            await using (var first = await RelayClient.ConnectAsync(relay.Url, token, key, "vm", "host", CancellationToken.None)) { Assert.Null(first.Renewal); }
            await relay.App.StopAsync();
        }
        await using var again = await TestRelay.StartAsync(Configure);
        await using var c = await RelayClient.ConnectAsync(again.Url, token, key, "vm", "host", CancellationToken.None);
        Assert.NotNull(c.Renewal);
    }

    // #7627 review: a sign-in by another process (the CLI's) that lands after the renewal compared the file waits for the renewal's
    // write, then replaces it: the newer sign-in is never overwritten by the renewed token of the one before.
    [Fact]
    public async Task A_sign_in_during_a_renewal_is_written_after_it_and_kept()
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-renew-" + Guid.NewGuid().ToString("N"));
        try
        {
            var identity = Identity.Load("p", KeyStorage.File, root);
            identity.Save(new SignInResult("old.token", "4242", "dana"));
            var other = Identity.Load("p", KeyStorage.File, root);
            Task? signIn = null;
            var signedInMeanwhile = true;
            identity.AfterRenewalCheck = () =>
            {
                signIn = Task.Run(() => other.Save(new SignInResult("cli.token", "4242", "dana")));
                signedInMeanwhile = signIn.Wait(TimeSpan.FromMilliseconds(500));
            };
            Assert.True(identity.SaveRenewal("old.token", "new.token"));
            await signIn!;
            Assert.False(signedInMeanwhile);
            Assert.Equal("cli.token", Identity.Load("p", KeyStorage.File, root).Account!.Token);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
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

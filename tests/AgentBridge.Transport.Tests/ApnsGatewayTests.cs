using System.Text;
using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// #2440 A3: the relay's APNs boundary. It validates a host's native frame and builds the exact
// request for one of Apple's two fixed origins; transport is A4.
public class ApnsGatewayTests
{
    const string Token = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    static readonly string KeyId = new('k', 43);

    static RelayOptions Options(int perAccount = 30, int perHost = 30) => new()
    {
        ApnsTargets = new()
        {
            ["ios-sandbox"] = new ApnsTarget { Topic = "com.example.bridge" },
            ["ios"] = new ApnsTarget { Topic = "com.example.bridge", Production = true },
        },
        MaxApnsPerMinute = perAccount,
        MaxApnsPerHostPerMinute = perHost,
    };

    static JsonElement Frame(string target = "ios-sandbox", string token = Token, string? keyId = null, string record = "cmVjb3Jk", string? extra = null) =>
        JsonDocument.Parse($"{{\"target\":\"{target}\",\"token\":\"{token}\",\"keyId\":\"{keyId ?? KeyId}\",\"record\":\"{record}\"{extra}}}").RootElement;

    [Fact]
    public void A_valid_frame_becomes_a_generic_encrypted_notice_for_the_targets_fixed_origin()
    {
        var gateway = new ApnsGateway(Options());
        var sandbox = gateway.Prepare("acct", "host", Frame());
        Assert.Equal(ApnsOutcome.Ready, sandbox.Status);
        Assert.Equal("https://api.sandbox.push.apple.com/", sandbox.Request!.Origin.ToString());
        Assert.Equal("com.example.bridge", sandbox.Request.Topic);
        Assert.Equal(Token, sandbox.Request.Token);
        using var body = JsonDocument.Parse(sandbox.Request.Body);
        var aps = body.RootElement.GetProperty("aps");
        Assert.Equal(1, aps.GetProperty("mutable-content").GetInt32());
        Assert.Equal("Agent Bridge", aps.GetProperty("alert").GetProperty("title").GetString());
        Assert.Equal(KeyId, body.RootElement.GetProperty("keyId").GetString());
        Assert.Equal("cmVjb3Jk", body.RootElement.GetProperty("record").GetString());
        Assert.Equal(["aps", "keyId", "record"], body.RootElement.EnumerateObject().Select(p => p.Name));

        Assert.Equal("https://api.push.apple.com/", gateway.Prepare("acct", "host", Frame("ios")).Request!.Origin.ToString());
    }

    [Fact]
    public void Without_configured_targets_native_pushes_refuse_as_configuration()
    {
        var outcome = new ApnsGateway(new RelayOptions()).Prepare("acct", "host", Frame());
        Assert.Equal(ApnsOutcome.Configuration, outcome.Status);
        Assert.Null(outcome.Request);
    }

    [Theory]
    [InlineData("target", "macos")]
    [InlineData("target", "IOS")]
    [InlineData("token", "abc")]
    [InlineData("token", "zz")]
    [InlineData("keyId", "short")]
    [InlineData("record", "")]
    [InlineData("record", "not+base64url")]
    [InlineData("extra", ",\"endpoint\":\"https://evil.example\"")]
    public void A_frame_outside_the_contract_is_invalid(string field, string value)
    {
        var frame = field switch
        {
            "target" => Frame(target: value),
            "token" => Frame(token: value),
            "keyId" => Frame(keyId: value),
            "record" => Frame(record: value),
            _ => Frame(extra: value),
        };
        var outcome = new ApnsGateway(Options()).Prepare("acct", "host", frame);
        Assert.Equal(ApnsOutcome.Invalid, outcome.Status);
        Assert.Null(outcome.Request);
    }

    [Fact]
    public void The_whole_serialized_body_must_fit_4096_bytes_and_is_never_truncated()
    {
        var gateway = new ApnsGateway(Options());
        var fits = gateway.Prepare("acct", "host", Frame(record: new string('A', 3900)));
        Assert.Equal(ApnsOutcome.Ready, fits.Status);
        Assert.True(fits.Request!.Body.Length <= 4096);
        Assert.Contains(new string('A', 3900), Encoding.UTF8.GetString(fits.Request.Body));

        var over = gateway.Prepare("acct", "host", Frame(record: new string('A', 4000)));
        Assert.Equal(ApnsOutcome.TooLarge, over.Status);
        Assert.Null(over.Request);
    }

    [Fact]
    public void Each_host_and_each_account_has_its_own_minute_budget()
    {
        var gateway = new ApnsGateway(Options(perAccount: 3, perHost: 2));
        Assert.Equal(ApnsOutcome.Ready, gateway.Prepare("acct", "h1", Frame()).Status);
        Assert.Equal(ApnsOutcome.Ready, gateway.Prepare("acct", "h1", Frame()).Status);
        Assert.Equal(ApnsOutcome.RateLimited, gateway.Prepare("acct", "h1", Frame()).Status);
        Assert.Equal(ApnsOutcome.Ready, gateway.Prepare("acct", "h2", Frame()).Status);
        Assert.Equal(ApnsOutcome.RateLimited, gateway.Prepare("acct", "h3", Frame()).Status);
        Assert.Equal(ApnsOutcome.Ready, gateway.Prepare("other", "h1", Frame()).Status);
    }

    [Fact]
    public void A_refused_frame_spends_no_budget()
    {
        var gateway = new ApnsGateway(Options(perAccount: 1, perHost: 1));
        Assert.Equal(ApnsOutcome.Invalid, gateway.Prepare("acct", "h1", Frame(token: "zz")).Status);
        Assert.Equal(ApnsOutcome.Ready, gateway.Prepare("acct", "h1", Frame()).Status);
    }

    [Fact]
    public void Wall_clock_adjustments_neither_reset_nor_extend_the_minute_budget()
    {
        var clock = new SteppedClock();
        var gateway = new ApnsGateway(Options(perAccount: 1, perHost: 1), clock);
        Assert.Equal(ApnsOutcome.Ready, gateway.Prepare("acct", "h1", Frame()).Status);

        // A forward correction after one real second must not refill the budget.
        clock.Wall += TimeSpan.FromMinutes(2);
        clock.Ticks += TimeSpan.FromSeconds(1);
        Assert.Equal(ApnsOutcome.RateLimited, gateway.Prepare("acct", "h1", Frame()).Status);

        // A backward correction must not hold the budget past a real minute.
        clock.Wall -= TimeSpan.FromMinutes(10);
        clock.Ticks += TimeSpan.FromSeconds(60);
        Assert.Equal(ApnsOutcome.Ready, gateway.Prepare("acct", "h1", Frame()).Status);
    }

    // Wall time and monotonic time move independently, as they do when the system clock is corrected.
    sealed class SteppedClock : TimeProvider
    {
        public DateTimeOffset Wall { get; set; } = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public TimeSpan Ticks { get; set; } = TimeSpan.FromHours(1);
        public override DateTimeOffset GetUtcNow() => Wall;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks.Ticks;
    }
}

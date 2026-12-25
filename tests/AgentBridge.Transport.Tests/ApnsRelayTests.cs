using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// #2442 A5a: a host's native push frame crosses the relay through the A3 gateway and the A4 transport,
// and the typed outcome comes back to the host. A fake APNs stands in for Apple; no real credentials.
public class ApnsRelayTests
{
    const string Token = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    static readonly string KeyId = new('k', 43);
    const string Record = "c2VhbGVkLXJlY29yZA";

    sealed class FakeApns(HttpStatusCode code, string body = "") : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            lock (Seen) { Seen.Add((request, "")); }
            var sent = await request.Content!.ReadAsStringAsync(cancel);
            lock (Seen) { Seen[^1] = (request, sent); }
            return new HttpResponseMessage(code) { Content = new StringContent(body) };
        }
    }

    static Task<TestRelay> Start(FakeApns apns, bool signed = true) => TestRelay.StartAsync(o =>
    {
        o.ApnsTargets["ios-beta"] = new ApnsTarget { Topic = "com.example.bridge" };
        if (signed)
        {
            o.ApnsTeamId = "TEAM123456";
            o.ApnsKeyId = "KEY1234567";
            o.ApnsSigningKey = Convert.ToBase64String(ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKey());
        }
    }, apns: apns);

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_native_push_reaches_APNs_as_the_gateways_body_with_its_collapse_id_and_priority_and_reports_accepted()
    {
        var apns = new FakeApns(HttpStatusCode.OK);
        await using var relay = await Start(apns);
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "native-host", "host");

        var r = await host.Relay.ApnsPushAsync("1", "ios-beta", Token, KeyId, Record, collapseId: "q7fe69a91e0b", priority: 5, ttl: 600);

        Assert.Equal(("accepted", (DateTimeOffset?)null), (r.Status, r.Unregistered));
        var (sent, body) = Assert.Single(apns.Seen);
        Assert.Equal($"https://api.sandbox.push.apple.com/3/device/{Token}", sent.RequestUri!.ToString());
        Assert.Equal(("com.example.bridge", "q7fe69a91e0b", "5"), (sent.Headers.GetValues("apns-topic").Single(), sent.Headers.GetValues("apns-collapse-id").Single(), sent.Headers.GetValues("apns-priority").Single()));
        Assert.True(sent.Headers.Contains("apns-expiration"));
        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal((KeyId, Record), (json.GetProperty("keyId").GetString(), json.GetProperty("record").GetString()));
        // A device token is a capability to notify that phone.
        Assert.DoesNotContain(relay.Logs, l => l.Contains(Token));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_unregistered_token_comes_back_as_invalid_registration_with_Apples_timestamp()
    {
        var apns = new FakeApns(HttpStatusCode.Gone, "{\"reason\":\"Unregistered\",\"timestamp\":1766232000000}");
        await using var relay = await Start(apns);
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "native-host", "host");

        var r = await host.Relay.ApnsPushAsync("1", "ios-beta", Token, KeyId, Record);

        Assert.Equal(("invalid-registration", "Unregistered"), (r.Status, r.Reason));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1766232000000), r.Unregistered);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Refused_frames_and_an_unsigned_relay_answer_without_asking_APNs()
    {
        var apns = new FakeApns(HttpStatusCode.OK);
        await using var relay = await Start(apns);
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "native-host", "host");
        var apns2 = new FakeApns(HttpStatusCode.OK);
        await using var unsigned = await Start(apns2, signed: false);
        await using var host2 = await unsigned.ConnectAsync(unsigned.TokenFor(1, "octo"), "native-host", "host");

        var unknown = await host.Relay.ApnsPushAsync("1", "ios-other", Token, KeyId, Record);
        var badToken = await host.Relay.ApnsPushAsync("1", "ios-beta", "not-hex", KeyId, Record);
        var badPriority = await host.Relay.ApnsPushAsync("1", "ios-beta", Token, KeyId, Record, priority: 7);
        var badCollapse = await host.Relay.ApnsPushAsync("1", "ios-beta", Token, KeyId, Record, collapseId: new string('c', 65));
        var badTtl = await host.Relay.ApnsPushAsync("1", "ios-beta", Token, KeyId, Record, ttl: 0);
        var noKey = await host2.Relay.ApnsPushAsync("1", "ios-beta", Token, KeyId, Record);

        Assert.All([unknown, badToken, badPriority, badCollapse, badTtl], r => Assert.Equal("invalid", r.Status));
        Assert.Equal("configuration", noKey.Status);
        Assert.Empty(apns.Seen);
        Assert.Empty(apns2.Seen);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_push_for_another_accounts_registration_is_refused_cross_account_without_asking_APNs()
    {
        var apns = new FakeApns(HttpStatusCode.OK);
        await using var relay = await Start(apns);
        await using var octo = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "native-host", "host");
        await using var mona = await relay.ConnectAsync(relay.TokenFor(2, "mona"), "mona-host", "host");

        // Account 1's host names account 2's registration: a host bug must not reach account 2's phone.
        var cross = await octo.Relay.ApnsPushAsync("2", "ios-beta", Token, KeyId, Record);
        var blank = await octo.Relay.ApnsPushAsync("", "ios-beta", Token, KeyId, Record);

        Assert.Equal("cross-account", cross.Status);
        Assert.Equal("cross-account", blank.Status);
        Assert.Empty(apns.Seen);
        // The owning account's own host still reaches the same token.
        var own = await mona.Relay.ApnsPushAsync("2", "ios-beta", Token, KeyId, Record);
        Assert.Equal("accepted", own.Status);
        Assert.Single(apns.Seen);
    }
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_relay_without_apnsPushV1_is_never_sent_the_frame_and_the_host_gets_unsupported_on_a_live_connection()
    {
        var apns = new FakeApns(HttpStatusCode.OK);
        await using var relay = await TestRelay.StartAsync(apns: apns);
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "native-host", "host");
        Assert.DoesNotContain(ApnsRelay.Capability, host.Relay.Capabilities);

        var r = await host.Relay.ApnsPushAsync("1", "ios-beta", Token, KeyId, Record);

        Assert.Equal(("unsupported", (string?)null), (r.Status, r.Reason));
        Assert.Empty(apns.Seen);
        // The connection is untouched: an ordinary request still gets its answer.
        var push = await host.Relay.PushAsync("https://push.example/sub", [1, 2, 3]);
        Assert.Equal(0, push.Status);
    }
}

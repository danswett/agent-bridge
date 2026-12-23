using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

// #2441 A4: APNs provider transport, with a generated key and a fake APNs; no real credentials.
public class ApnsTransportTests
{
    const string Token = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    static readonly ApnsPrepared Prepared = new(new Uri("https://api.sandbox.push.apple.com/"), "com.example.bridge", Token, "{\"aps\":{}}"u8.ToArray());

    sealed class FakeApns(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Seen.Add(request);
            Bodies.Add(request.Content!.ReadAsStringAsync(cancel).GetAwaiter().GetResult());
            return Task.FromResult(answer(request));
        }
    }

    static HttpResponseMessage Answer(HttpStatusCode code, string? body = null) =>
        new(code) { Content = new StringContent(body ?? "") };

    static (ApnsTransport, FakeApns, ECDsa, FakeTimeProvider) Make(Func<HttpRequestMessage, HttpResponseMessage>? answer = null)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-20T12:00:00Z"));
        var apns = new FakeApns(answer ?? (_ => Answer(HttpStatusCode.OK)));
        return (new ApnsTransport(new HttpClient(apns), new EcdsaApnsSigner("TEAM123456", "KEY1234567", key), clock), apns, key, clock);
    }

    static string Jwt(HttpRequestMessage request)
    {
        Assert.Equal("bearer", request.Headers.Authorization!.Scheme);
        return request.Headers.Authorization.Parameter!;
    }

    static byte[] Unbase64Url(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));

    [Fact]
    public async Task A_notice_goes_over_http2_to_the_device_path_with_a_signed_provider_token()
    {
        var (transport, apns, key, clock) = Make();
        var result = await transport.SendAsync(Prepared, new ApnsNotice("q-7", 5, clock.GetUtcNow().AddMinutes(30)));
        Assert.Equal(ApnsDelivery.Accepted, result.Status);

        var sent = Assert.Single(apns.Seen);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal(HttpVersion.Version20, sent.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, sent.VersionPolicy);
        Assert.Equal($"https://api.sandbox.push.apple.com/3/device/{Token}", sent.RequestUri!.ToString());
        Assert.Equal("com.example.bridge", sent.Headers.GetValues("apns-topic").Single());
        Assert.Equal("alert", sent.Headers.GetValues("apns-push-type").Single());
        Assert.Equal("5", sent.Headers.GetValues("apns-priority").Single());
        Assert.Equal("q-7", sent.Headers.GetValues("apns-collapse-id").Single());
        Assert.Equal(clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds().ToString(), sent.Headers.GetValues("apns-expiration").Single());
        Assert.Equal("{\"aps\":{}}", Assert.Single(apns.Bodies));

        var parts = Jwt(sent).Split('.');
        Assert.Equal(3, parts.Length);
        using var header = JsonDocument.Parse(Unbase64Url(parts[0]));
        Assert.Equal("ES256", header.RootElement.GetProperty("alg").GetString());
        Assert.Equal("KEY1234567", header.RootElement.GetProperty("kid").GetString());
        using var claims = JsonDocument.Parse(Unbase64Url(parts[1]));
        Assert.Equal("TEAM123456", claims.RootElement.GetProperty("iss").GetString());
        Assert.Equal(clock.GetUtcNow().ToUnixTimeSeconds(), claims.RootElement.GetProperty("iat").GetInt64());
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Unbase64Url(parts[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public async Task The_provider_token_is_reused_within_its_window_and_reminted_after()
    {
        var (transport, apns, _, clock) = Make();
        await transport.SendAsync(Prepared);
        clock.Advance(TimeSpan.FromMinutes(39));
        await transport.SendAsync(Prepared);
        clock.Advance(TimeSpan.FromMinutes(2));
        await transport.SendAsync(Prepared);
        Assert.Equal(Jwt(apns.Seen[0]), Jwt(apns.Seen[1]));
        Assert.NotEqual(Jwt(apns.Seen[1]), Jwt(apns.Seen[2]));
    }

    [Fact]
    public async Task An_expired_provider_token_is_dropped_so_the_next_send_remints()
    {
        var calls = 0;
        var (transport, apns, _, clock) = Make(_ => ++calls == 1 ? Answer(HttpStatusCode.Forbidden, "{\"reason\":\"ExpiredProviderToken\"}") : Answer(HttpStatusCode.OK));
        Assert.Equal(new ApnsDelivery(ApnsDelivery.Configuration, "ExpiredProviderToken"), await transport.SendAsync(Prepared));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ApnsDelivery.Accepted, (await transport.SendAsync(Prepared)).Status);
        Assert.NotEqual(Jwt(apns.Seen[0]), Jwt(apns.Seen[1]));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"reason\":\"TooManyRequests\"}", ApnsDelivery.Transient, "TooManyRequests")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"reason\":\"ServiceUnavailable\"}", ApnsDelivery.Transient, "ServiceUnavailable")]
    [InlineData(HttpStatusCode.InternalServerError, "", ApnsDelivery.Transient, "unknown")]
    [InlineData(HttpStatusCode.Forbidden, "{\"reason\":\"InvalidProviderToken\"}", ApnsDelivery.Configuration, "InvalidProviderToken")]
    [InlineData(HttpStatusCode.BadRequest, "{\"reason\":\"DeviceTokenNotForTopic\"}", ApnsDelivery.Configuration, "DeviceTokenNotForTopic")]
    [InlineData(HttpStatusCode.BadRequest, "{\"reason\":\"BadDeviceToken\"}", ApnsDelivery.Rejected, "BadDeviceToken")]
    [InlineData(HttpStatusCode.BadRequest, "{\"reason\":\"a1b2 c3 token-shaped junk\"}", ApnsDelivery.Rejected, "unknown")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "{\"reason\":\"PayloadTooLarge\"}", ApnsDelivery.Rejected, "PayloadTooLarge")]
    public async Task Provider_errors_map_to_typed_outcomes_with_a_safe_reason(HttpStatusCode code, string body, string status, string reason)
    {
        var (transport, _, _, _) = Make(_ => Answer(code, body));
        Assert.Equal(new ApnsDelivery(status, reason), await transport.SendAsync(Prepared));
    }

    [Fact]
    public async Task Only_410_invalidates_and_it_carries_apples_timestamp()
    {
        var (transport, _, _, _) = Make(_ => Answer(HttpStatusCode.Gone, "{\"reason\":\"Unregistered\",\"timestamp\":1797768000000}"));
        Assert.Equal(new ApnsDelivery(ApnsDelivery.InvalidRegistration, "Unregistered", DateTimeOffset.FromUnixTimeMilliseconds(1797768000000)),
            await transport.SendAsync(Prepared));
    }

    [Fact]
    public async Task A_network_failure_is_transient_and_never_echoes_the_token_or_uri()
    {
        var (transport, _, _, _) = Make(r => throw new HttpRequestException($"connect failed for {r.RequestUri}"));
        Assert.Equal(new ApnsDelivery(ApnsDelivery.Transient, "network"), await transport.SendAsync(Prepared));
    }

    [Fact]
    public async Task Without_a_signing_key_nothing_is_sent()
    {
        var apns = new FakeApns(_ => Answer(HttpStatusCode.OK));
        var transport = new ApnsTransport(new HttpClient(apns), signer: null);
        Assert.Equal(new ApnsDelivery(ApnsDelivery.Configuration, "no APNs signing key is configured"), await transport.SendAsync(Prepared));
        Assert.Empty(apns.Seen);
    }

    [Fact]
    public async Task A_collapse_id_over_64_bytes_is_refused_before_anything_is_sent()
    {
        var (transport, apns, _, _) = Make();
        Assert.Equal(ApnsDelivery.Accepted, (await transport.SendAsync(Prepared, new ApnsNotice(new string('c', 64)))).Status);
        Assert.Equal(new ApnsDelivery(ApnsDelivery.Rejected, "collapse id over 64 bytes"), await transport.SendAsync(Prepared, new ApnsNotice(new string('é', 33))));
        Assert.Single(apns.Seen);
    }
}

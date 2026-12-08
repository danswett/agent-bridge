using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Relay;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class PublicFleetEndpointTests
{
    const string Origin = "https://roadmap.example", Route = PublicFleetEndpoint.Route;
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T00:00:40Z");
    static void CheckCache(HttpResponseMessage response)
    {
        var cache = response.Headers.CacheControl!;
        Assert.True(cache.Public && cache.MustRevalidate);
        Assert.Equal(TimeSpan.FromSeconds(30), cache.MaxAge);
        Assert.Equal(TimeSpan.FromSeconds(30), cache.SharedMaxAge);
    }
    static Task<TestRelay> Start(FakeTimeProvider clock, bool enabled = true, string account = "1") =>
        TestRelay.StartAsync(o => { o.Roster.Time = clock; o.PublicFleet = new() { Enabled = enabled, Account = account, AllowedOrigin = Origin }; });

    static async Task Put(Device host, int count = 1, long seq = 1)
    {
        var sessions = Enumerable.Range(1, count).Select(n => new
        {
            id = $"00000000{n:x4}0000", node = $"agent_bridge_00000000{n:x4}0000", name = "private-session-name",
            sessionId = $"00000000-{n:x4}-0000-0000-000000000000", displayRole = "builder", state = "working", since = Now,
        });
        await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(new
        { v = 1, machine = host.Id, epoch = "0123456789abcdef", seq, at = Now, truncated = false, sessions }));
    }

    [Theory]
    [InlineData(false, "1")]
    [InlineData(true, "")]
    public async Task Disabled_or_unconfigured_account_is_not_published(bool enabled, string account)
    {
        await using var relay = await Start(new(Now), enabled, account);
        using var r = await relay.Http.GetAsync(new Uri(relay.Url, Route));
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Equal("no-store", r.Headers.CacheControl!.ToString());
        Assert.DoesNotContain(r.Headers, h => h.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Schema_bytes_headers_conditionals_and_thirty_second_current_snapshots_are_public_and_identity_free()
    {
        var clock = new FakeTimeProvider(Now);
        await using var relay = await Start(clock);
        var host = await relay.ConnectAsync(relay.TokenFor(1, "private-login"), "private-machine-name", "host");
        await Put(host);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(relay.Url, Route));
        request.Headers.Add("Origin", Origin); request.Headers.Add("Cookie", "private-cookie");
        request.Headers.Add("Authorization", "Bearer invalid-ignored");
        using var first = await relay.Http.SendAsync(request);
        var bytes = await first.Content.ReadAsByteArrayAsync();
        var body = Encoding.UTF8.GetString(bytes);
        var tag = "\"" + Convert.ToHexStringLower(SHA256.HashData(bytes)) + "\"";
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("application/json", first.Content.Headers.ContentType!.MediaType);
        CheckCache(first);
        Assert.Equal("nosniff", first.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(tag, first.Headers.ETag!.ToString()); Assert.True(bytes.Length <= 2048);
        Assert.Equal(Origin, first.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.False(first.Headers.Contains("Access-Control-Allow-Credentials") || first.Headers.Contains("Set-Cookie") || first.Headers.Contains("Vary"));
        foreach (var secret in new[] { host.Id, "private-", "00000000-", "agent_bridge_", "sessionId" }) { Assert.DoesNotContain(secret, body); }
        using (var json = JsonDocument.Parse(body))
        {
            Assert.Equal(1, json.RootElement.GetProperty("schema").GetInt32());
            Assert.Equal(1, json.RootElement.GetProperty("working").GetProperty("byRole").GetProperty("builders").GetInt32());
            Assert.Equal("unavailable", json.RootElement.GetProperty("costPerMergeToday").GetProperty("state").GetString());
        }
        using var head = await relay.Http.SendAsync(new(HttpMethod.Head, new Uri(relay.Url, Route)));
        Assert.Empty(await head.Content.ReadAsByteArrayAsync()); Assert.Equal(bytes.Length, head.Content.Headers.ContentLength);
        Assert.Equal(tag, head.Headers.ETag!.ToString());
        using var conditional = new HttpRequestMessage(HttpMethod.Get, new Uri(relay.Url, Route));
        conditional.Headers.TryAddWithoutValidation("If-None-Match", "\"other\", W/" + tag);
        using var notModified = await relay.Http.SendAsync(conditional);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        CheckCache(notModified);
        using var foreign = new HttpRequestMessage(HttpMethod.Get, new Uri(relay.Url, Route));
        foreign.Headers.Add("Origin", "https://foreign.example");
        using var cors = await relay.Http.SendAsync(foreign);
        Assert.Equal(Origin, cors.Headers.GetValues("Access-Control-Allow-Origin").Single());
        await Put(host, 2, 2);
        Assert.Equal(body, await relay.Http.GetStringAsync(new Uri(relay.Url, Route)));
        clock.Advance(TimeSpan.FromSeconds(30));
        using var refreshed = JsonDocument.Parse(await relay.Http.GetStringAsync(new Uri(relay.Url, Route)));
        Assert.Equal(2, refreshed.RootElement.GetProperty("working").GetProperty("byRole").GetProperty("builders").GetInt32());
        Assert.Equal("2026-12-03T00:00:40Z", refreshed.RootElement.GetProperty("working").GetProperty("asOf").GetString());
        clock.Advance(TimeSpan.FromMinutes(6));
        using var expired = await relay.Http.SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(relay.Url, Route))
        { Headers = { { "If-None-Match", tag } } });
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        using var missing = JsonDocument.Parse(await expired.Content.ReadAsStringAsync());
        Assert.Equal("unavailable", missing.RootElement.GetProperty("working").GetProperty("state").GetString());
        Assert.All(missing.RootElement.GetProperty("working").GetProperty("byRole").EnumerateObject(), p => Assert.Equal(JsonValueKind.Null, p.Value.ValueKind));
    }

    [Fact]
    public async Task Forwarded_addresses_cannot_bypass_the_peer_budget_even_for_queries_and_head()
    {
        await using var relay = await Start(new(Now));
        foreach (var n in Enumerable.Range(1, 11))
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, new Uri(relay.Url, Route + "?ignored=1"));
            request.Headers.Add("X-Forwarded-For", $"192.0.2.{n}");
            using var r = await relay.Http.SendAsync(request);
            Assert.Equal(n <= 10 ? HttpStatusCode.BadRequest : HttpStatusCode.TooManyRequests, r.StatusCode);
            Assert.Equal("no-store", r.Headers.CacheControl!.ToString());
            if (n == 11)
            {
                Assert.Equal(TimeSpan.FromSeconds(60), r.Headers.RetryAfter!.Delta);
                Assert.Equal(Origin, r.Headers.GetValues("Access-Control-Allow-Origin").Single());
                Assert.Contains("Retry-After", r.Headers.GetValues("Access-Control-Expose-Headers").Single().Split(',').Select(h => h.Trim()));
            }
        }
    }
}

public sealed class PublicFleetEndpointUnitTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T00:00:40Z");
    static PublicFleetOptions Options() => new() { Enabled = true, Account = "private-account", AllowedOrigin = "https://roadmap.example" };
    static DefaultHttpContext Context(string method = "GET", int peer = 1)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method; ctx.Request.Path = PublicFleetEndpoint.Route;
        ctx.Connection.RemoteIpAddress = IPAddress.Parse($"192.0.2.{peer}");
        ctx.Response.Body = new MemoryStream(); return ctx;
    }
    static PublicWorkingMetric Working(DateTimeOffset now) =>
        new(30, now.ToString("o"), now.AddMinutes(5).ToString("o"), "available", new(1, 0, 0));

    [Fact]
    public async Task Source_expiry_bounds_cache_ttl_and_conditionals_even_after_recapture()
    {
        var clock = new FakeTimeProvider(Now); var calls = 0;
        var working = Working(Now.AddSeconds(-275));
        var endpoint = new PublicFleetEndpoint(Options(), clock, _ =>
        { calls++; return (working, clock.GetUtcNow()); }, NullLogger.Instance);
        var ctx = Context(); await endpoint.ReadAsync(ctx);
        Assert.Equal("public, max-age=25, s-maxage=25, must-revalidate", ctx.Response.Headers.CacheControl.ToString());
        var tag = ctx.Response.Headers.ETag.ToString();
        clock.Advance(TimeSpan.FromSeconds(24));
        ctx = Context(); ctx.Request.Headers.IfNoneMatch = tag; await endpoint.ReadAsync(ctx);
        Assert.Equal(304, ctx.Response.StatusCode);
        Assert.Equal("public, max-age=1, s-maxage=1, must-revalidate", ctx.Response.Headers.CacheControl.ToString());
        clock.Advance(TimeSpan.FromSeconds(1));
        await CheckExpired();
        Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromSeconds(5));
        await CheckExpired();
        Assert.Equal(2, calls);

        async Task CheckExpired()
        {
            var expired = Context(); expired.Request.Headers.IfNoneMatch = tag; await endpoint.ReadAsync(expired);
            Assert.Equal(200, expired.Response.StatusCode);
            Assert.Equal("public, max-age=0, s-maxage=0, must-revalidate", expired.Response.Headers.CacheControl.ToString());
            Assert.Contains("\"state\":\"unavailable\"", Encoding.UTF8.GetString(((MemoryStream)expired.Response.Body).ToArray()));
        }
    }

    [Fact]
    public async Task Off_missing_account_bad_origin_queries_and_methods_never_capture_and_errors_are_fixed_and_cached()
    {
        var options = Options(); options.Enabled = false;
        var clock = new FakeTimeProvider(Now); var calls = 0;
        var logs = new ConcurrentQueue<string>();
        var endpoint = new PublicFleetEndpoint(options, clock, _ =>
        { calls++; throw new InvalidOperationException("private-error"); }, new CaptureLogger(logs));
        var ctx = Context(); await endpoint.ReadAsync(ctx); Assert.Equal(404, ctx.Response.StatusCode);
        Assert.DoesNotContain(ctx.Response.Headers.Keys, h => h.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
        options.Enabled = true; options.Account = "";
        ctx = Context(); await endpoint.ReadAsync(ctx); Assert.Equal(404, ctx.Response.StatusCode);
        Assert.DoesNotContain(ctx.Response.Headers.Keys, h => h.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
        options.Account = "private-account"; options.AllowedOrigin = "https://roadmap.example/path";
        ctx = Context(); await endpoint.ReadAsync(ctx); Assert.Equal(404, ctx.Response.StatusCode);
        Assert.DoesNotContain(ctx.Response.Headers.Keys, h => h.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
        options.AllowedOrigin = "https://roadmap.example";
        ctx = Context(); ctx.Request.QueryString = new("?account=other");
        await endpoint.ReadAsync(ctx); Assert.Equal(400, ctx.Response.StatusCode);
        ctx = Context(); ctx.Features.Get<IHttpRequestFeature>()!.RawTarget = PublicFleetEndpoint.Route + "?";
        await endpoint.ReadAsync(ctx); Assert.Equal(400, ctx.Response.StatusCode);
        ctx = Context("POST"); await endpoint.ReadAsync(ctx); Assert.Equal(405, ctx.Response.StatusCode);
        ctx = Context("OPTIONS"); await endpoint.ReadAsync(ctx); Assert.Equal(204, ctx.Response.StatusCode);
        Assert.Equal(0, calls);
        ctx = Context(); await endpoint.ReadAsync(ctx); Assert.Equal(503, ctx.Response.StatusCode);
        Assert.Equal("30", ctx.Response.Headers.RetryAfter.ToString());
        Assert.Equal(options.AllowedOrigin, ctx.Response.Headers.AccessControlAllowOrigin.ToString());
        Assert.Contains("Retry-After", ctx.Response.Headers.AccessControlExposeHeaders.ToString().Split(',').Select(h => h.Trim()));
        Assert.Equal("no-store", ctx.Response.Headers.CacheControl.ToString()); Assert.Equal(0, ctx.Response.Body.Length);
        await endpoint.ReadAsync(Context("HEAD")); Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromSeconds(30)); await endpoint.ReadAsync(Context()); Assert.Equal(2, calls);
        Assert.All(logs, line => Assert.Equal("public-fleet-snapshot-failed", line));
    }

    [Fact]
    public async Task Global_budget_is_shared_across_peers_and_cache_attempts_are_bounded_and_recover()
    {
        var clock = new FakeTimeProvider(Now); var calls = 0;
        var endpoint = new PublicFleetEndpoint(Options(), clock, _ => { calls++; return (Working(clock.GetUtcNow()), clock.GetUtcNow()); }, NullLogger.Instance);
        foreach (var n in Enumerable.Range(1, 101))
        {
            var ctx = Context(peer: n); await endpoint.ReadAsync(ctx);
            Assert.Equal(n <= 100 ? 200 : 429, ctx.Response.StatusCode);
            if (n == 101)
            {
                Assert.Equal("60", ctx.Response.Headers.RetryAfter.ToString());
                Assert.Equal(Options().AllowedOrigin, ctx.Response.Headers.AccessControlAllowOrigin.ToString());
                Assert.Contains("Retry-After", ctx.Response.Headers.AccessControlExposeHeaders.ToString().Split(',').Select(h => h.Trim()));
            }
        }
        Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromSeconds(29)); await endpoint.ReadAsync(Context()); Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromSeconds(1)); await endpoint.ReadAsync(Context()); Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Generation_after_arrival_is_valid_and_rejected_peer_requests_do_not_drain_global_budget()
    {
        var clock = new FakeTimeProvider(Now);
        var endpoint = new PublicFleetEndpoint(Options(), clock, _ =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            return (Working(clock.GetUtcNow()), clock.GetUtcNow());
        }, NullLogger.Instance);
        var first = Context(); await endpoint.ReadAsync(first);
        Assert.Contains("\"state\":\"available\"", Encoding.UTF8.GetString(((MemoryStream)first.Response.Body).ToArray()));
        foreach (var n in Enumerable.Range(1, 100)) { await endpoint.ReadAsync(Context()); }
        var other = Context(peer: 2); await endpoint.ReadAsync(other);
        Assert.Equal(200, other.Response.StatusCode);
    }

    [Fact]
    public async Task Failed_refresh_discards_last_good_and_unavailable_never_returns_304()
    {
        var clock = new FakeTimeProvider(Now); var fail = false; var missing = false;
        var endpoint = new PublicFleetEndpoint(Options(), clock, _ =>
        {
            if (fail) { throw new InvalidOperationException("private-error"); }
            return (missing ? PublicFleetStats.Missing() : Working(clock.GetUtcNow()), clock.GetUtcNow());
        }, NullLogger.Instance);
        var ctx = Context(); await endpoint.ReadAsync(ctx); Assert.Equal(200, ctx.Response.StatusCode);
        fail = true; clock.Advance(TimeSpan.FromSeconds(30));
        ctx = Context(); await endpoint.ReadAsync(ctx); Assert.Equal(503, ctx.Response.StatusCode);
        fail = false; missing = true; clock.Advance(TimeSpan.FromSeconds(30));
        ctx = Context(); ctx.Request.Headers.IfNoneMatch = "*"; await endpoint.ReadAsync(ctx);
        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Contains("\"state\":\"unavailable\"", Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray()));
    }
}

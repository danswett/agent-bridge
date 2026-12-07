using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace AgentBridge.Relay;

public sealed class PublicFleetOptions
{
    public bool Enabled { get; set; }
    public string Account { get; set; } = "";
    public string AllowedOrigin { get; set; } = "";
}

public sealed class PublicFleetEndpoint(PublicFleetOptions options, TimeProvider time,
    Func<string, (PublicWorkingMetric Working, DateTimeOffset Generated)> capture, ILogger log)
{
    public const string Route = "/v1/stats/public/fleet";
    public const string CacheControl = "public, max-age=30, s-maxage=30, must-revalidate";
    public const int ClientBurst = 10, MaxClients = 512, GlobalBurst = 100;
    public const double ClientPerSecond = 0.5;
    readonly object gate = new();
    readonly TokenBucket global = new(GlobalBurst, GlobalBurst, time);
    readonly Dictionary<string, (TokenBucket Budget, DateTimeOffset Last)> clients = [];
    sealed record Snapshot(byte[] Bytes, string ETag, DateTimeOffset Generated, DateTimeOffset ExpiresAt, bool Available);
    Snapshot? cached;
    long? attemptedAt;

    public static void Map(WebApplication app, RelayOptions options)
    {
        var endpoint = new PublicFleetEndpoint(options.PublicFleet, options.Roster.Time,
            account => app.Services.GetRequiredService<RelayHub>().ReadPublicWorking(account), app.Logger);
        // Before forwarded headers: public budgets use the actual peer, never caller-supplied XFF.
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path == Route) { await endpoint.ReadAsync(ctx); }
            else { await next(); }
        });
    }

    public async Task ReadAsync(HttpContext ctx)
    {
        ctx.Response.ContentType = "application/json";
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        ctx.Response.Headers.CacheControl = "no-store";
        if (!options.Enabled || string.IsNullOrWhiteSpace(options.Account) ||
            !Uri.TryCreate(options.AllowedOrigin, UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || origin.UserInfo.Length != 0 ||
            origin.GetLeftPart(UriPartial.Authority) != options.AllowedOrigin)
        { ctx.Response.StatusCode = 404; return; }
        // Constant across origins: no reflection or request-dependent Vary/cache representation.
        ctx.Response.Headers.AccessControlAllowOrigin = options.AllowedOrigin;
        ctx.Response.Headers.AccessControlAllowMethods = "GET, HEAD";
        ctx.Response.Headers.AccessControlAllowHeaders = "If-None-Match";
        ctx.Response.Headers.AccessControlExposeHeaders = "ETag, Age, Retry-After";
        if (!Admit(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"))
        { ctx.Response.StatusCode = 429; ctx.Response.Headers.RetryAfter = "60"; return; }
        if (ctx.Request.QueryString.HasValue || ctx.Features.Get<IHttpRequestFeature>()?.RawTarget?.Contains('?') == true)
        { ctx.Response.StatusCode = 400; return; }
        if (HttpMethods.IsOptions(ctx.Request.Method)) { ctx.Response.StatusCode = 204; return; }
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
        { ctx.Response.StatusCode = 405; ctx.Response.Headers.Allow = "GET, HEAD"; return; }
        var snapshot = Read();
        if (snapshot is null)
        { ctx.Response.StatusCode = 503; ctx.Response.Headers.RetryAfter = "30"; return; }
        var now = time.GetUtcNow();
        var valid = now >= snapshot.Generated && now < snapshot.ExpiresAt;
        var bytes = valid ? snapshot.Bytes : PublicFleetStats.Serialize(PublicFleetStats.Missing());
        var etag = valid ? snapshot.ETag : Tag(bytes);
        var ttl = valid ? Math.Min(PublicFleetStats.WorkingBucketSeconds, (int)(snapshot.ExpiresAt - now).TotalSeconds) : 0;
        ctx.Response.Headers.CacheControl = ttl == PublicFleetStats.WorkingBucketSeconds ? CacheControl :
            $"public, max-age={ttl}, s-maxage={ttl}, must-revalidate";
        ctx.Response.Headers.ETag = etag;
        if (valid && snapshot.Available && ctx.Request.Headers.IfNoneMatch.ToString().Split(',')
            .Any(v => v.Trim() == etag || v.Trim() == "W/" + etag || v.Trim() == "*"))
        { ctx.Response.StatusCode = 304; return; }
        ctx.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(ctx.Request.Method)) { await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted); }
    }

    Snapshot? Read()
    {
        lock (gate)
        {
            var stamp = time.GetTimestamp();
            if (attemptedAt is null || time.GetElapsedTime(attemptedAt.Value, stamp).TotalSeconds >= PublicFleetStats.WorkingBucketSeconds)
            {
                attemptedAt = stamp;
                cached = null;
                try
                {
                    var (working, generated) = capture(options.Account);
                    var bytes = PublicFleetStats.Serialize(working);
                    var available = working.State == PublicFleetStats.Available;
                    var expiresAt = available ? DateTimeOffset.Parse(
                        working.ExpiresAt ?? throw new InvalidOperationException("public-fleet-expiry"), CultureInfo.InvariantCulture) : generated;
                    cached = new(bytes, Tag(bytes), generated, expiresAt, available);
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
                { log.LogWarning("public-fleet-snapshot-failed"); }
            }
            return cached;
        }
    }

    bool Admit(string peer)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            if (!clients.TryGetValue(peer, out var client))
            {
                if (clients.Count >= MaxClients)
                {
                    foreach (var key in clients.Where(p => now - p.Value.Last >= TimeSpan.FromMinutes(2)).Select(p => p.Key).ToArray())
                    { clients.Remove(key); }
                    if (clients.Count >= MaxClients) { return false; }
                }
                client = (new TokenBucket(ClientBurst, ClientPerSecond, time), now);
            }
            clients[peer] = (client.Budget, now);
            return client.Budget.TryTake() && global.TryTake();
        }
    }

    static string Tag(byte[] bytes) => "\"" + Convert.ToHexStringLower(SHA256.HashData(bytes)) + "\"";
}

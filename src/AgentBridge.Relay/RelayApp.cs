using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Console;

namespace AgentBridge.Relay;

public static class RelayApp
{
    public static WebApplication Build(string[] args, Action<RelayOptions>? configure = null, Action<WebApplicationBuilder>? builderHook = null)
    {
        // A dev stack's PWA (ServePwa) sits next to the binaries, so this works from bin/ and from a
        // container. Only when it is there: ASP.NET creates a web root it is given, and the product
        // image has none and runs as a user that cannot write /app, so naming it crashed at start.
        var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            WebRootPath = Directory.Exists(webRoot) ? webRoot : null,
        });
        var options = builder.Configuration.GetSection("Relay").Get<RelayOptions>() ?? new RelayOptions();
        configure?.Invoke(options);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<Tokens>();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ReleaseHintWatcher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReleaseHintWatcher>());
        // The connections gauge reads this app's hub, never the service provider: a collection
        // can run while the provider is being disposed (an exporter at shutdown, or a listener
        // on another app's meter in the same process), and resolving then threw
        // ObjectDisposedException out of MeterListener.RecordObservableInstruments. Until the hub
        // exists, no socket has been admitted.
        RelayHub? theHub = null;
        builder.Services.AddSingleton(sp =>
        {
            var hub = ActivatorUtilities.CreateInstance<RelayHub>(sp);
            sp.GetRequiredService<MachineRoster>().Changed = hub.RosterChangedAsync;
            return theHub = hub;
        });
        builder.Services.AddSingleton<PushGateway>();
        // The backend is made once, here, so a misconfigured store fails at start, not at the
        // first upload.
        var blobBackend = BlobService.CreateBackend(options.Blobs);
        builder.Services.AddSingleton(sp => new BlobService(options, sp.GetRequiredService<RelayMetrics>(), sp.GetRequiredService<ILogger<BlobService>>(), blobBackend));
        var feedbackSink = FeedbackService.CreateBackend(options.Feedback);
        builder.Services.AddSingleton(sp => new FeedbackService(options.Feedback, sp.GetRequiredService<RelayMetrics>(), sp.GetRequiredService<ILogger<FeedbackService>>(), feedbackSink, options.TokenKey));
        var rosterStore = MachineRoster.CreateStore(options.Roster);
        builder.Services.AddSingleton(sp => new MachineRoster(options, sp.GetRequiredService<RelayMetrics>(), sp.GetRequiredService<ILogger<MachineRoster>>(), rosterStore));
        builder.Services.TryAddSingleton<IRecordAdmission>(sp => new OwnerRecordAdmission(sp.GetRequiredService<DeviceRoster>()));
        builder.Services.AddSingleton(sp => new AccountRecordService(rosterStore, sp.GetRequiredService<IRecordAdmission>(),
            sp.GetRequiredService<ILogger<AccountRecordService>>(), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddHostedService<RosterWriter>();
        var registryStore = RegistrySnapshot.CreateStore(options.Roster);
        builder.Services.AddSingleton(sp => new RegistrySnapshot(sp.GetRequiredService<RelayHub>(), options, sp.GetRequiredService<RelayMetrics>(), sp.GetRequiredService<ILogger<RegistrySnapshot>>(), registryStore));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RegistrySnapshot>());
        builder.Services.AddSingleton<HourlyStats>();
        builder.Services.AddHostedService<StatsWriter>();
        var insights = options.ApplicationInsightsConnectionString ?? builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
        if (!string.IsNullOrWhiteSpace(insights)) { builder.Services.AddSingleton<IHostedService>(sp => new RelayTelemetry(insights, sp.GetRequiredService<ILogger<RelayTelemetry>>())); }
        builder.Services.AddSingleton(sp => new RelayMetrics(sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(), () => Volatile.Read(ref theHub)?.Online ?? 0, () => Volatile.Read(ref theHub)?.OnlineByKind() ?? [], () => Volatile.Read(ref theHub)?.Draining ?? false));
        var devicesStore = DeviceRoster.CreateStore(options.Roster);
        builder.Services.AddSingleton(sp => new DeviceRoster(options, sp.GetRequiredService<RelayMetrics>(), sp.GetRequiredService<ILogger<DeviceRoster>>(), devicesStore));
        builder.Services.AddSingleton(sp => new LaunchClaimService(devicesStore,
            (account, device, ct) => sp.GetRequiredService<DeviceRoster>().HostsApprovedAsync(account, device, device, ct),
            sp.GetRequiredService<ILogger<LaunchClaimService>>(), sp.GetRequiredService<TimeProvider>()));
        // Role seats (roleSeatsV1): made here so a misconfigured seat store fails at start.
        builder.Services.AddSingleton(new RoleSeatBackend(options));
        // Messages on without a store-and-forward policy fails at start, never fills mailboxes for good (#7847).
        options.Messages.Validate();
        var messageStore = RelayMessageIngress.CreateStore(options.Messages);
        builder.Services.AddSingleton(sp => new RelayMessageIngress(messageStore, sp.GetRequiredService<DeviceRoster>(),
            sp.GetRequiredService<ILogger<RelayMessageIngress>>(), sp.GetRequiredService<ILogger<RelayMessageQueue>>(), seats: sp.GetRequiredService<RoleSeatBackend>(),
            policy: options.Messages));
        builder.Services.AddSingleton(sp => new RelayMessageSockets(sp.GetRequiredService<RelayMessageIngress>(), messageStore,
            sp.GetRequiredService<ILoggerFactory>(), sp.GetRequiredService<TimeProvider>(), options.Messages));
        // The slim builder's console logger stays on the simple formatter whatever the configuration
        // says, so a deployment that asks for JSON lines (infra/ does) got plain text, silently.
        if (string.Equals(builder.Configuration["Logging:Console:FormatterName"], ConsoleFormatterNames.Json, StringComparison.OrdinalIgnoreCase))
        {
            builder.Logging.AddJsonConsole();
        }
        // Request logs say nothing an operator needs and cost ingestion; warnings still show.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k =>
        {
            // The only request bodies are sign-in JSON of a few hundred bytes (and, on a dev
            // stack's local blob store only, uploads, which raise it per request). WebSocket
            // frames are bounded separately, by Wire.MaxFrame.
            k.Limits.MaxRequestBodySize = 16 * 1024;
            // Memory per replica is the binding limit (design §5.9). Past this a replica
            // refuses upgrades instead of falling over, and the devices retry elsewhere.
            k.Limits.MaxConcurrentUpgradedConnections = options.MaxConnections;
        });
        // Long enough to send every device its 1012 and let the sockets close, and inside
        // the platform's termination grace period (30 s in infra/).
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));
        builder.Services.AddHttpClient("push", c => c.Timeout = TimeSpan.FromSeconds(15))
            // Never follow a redirect: it would take the request off the push-service allowlist.
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            // HttpClientFactory logs every request URL at Information, and a push endpoint is a
            // bearer capability: anyone holding it can send that phone notifications.
            .RemoveAllLoggers();
        builder.Services.AddHttpClient("release-hints", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(10);
            c.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }).RemoveAllLoggers();
        builder.Services.AddHttpClient("github", c =>
        {
            c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("agent-bridge-relay", "0.1"));
            c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            c.Timeout = TimeSpan.FromSeconds(15);
        }).RemoveAllLoggers();
        builder.Services.Configure<ForwardedHeadersOptions>(o =>
        {
            // Behind the hosting platform's ingress, the client address arrives in X-Forwarded-For.
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
        });
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (ctx, _) =>
            {
                // The policy name is one of our two fixed names, never request text.
                var policy = ctx.HttpContext.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>()?.PolicyName;
                ctx.HttpContext.RequestServices.GetRequiredService<RelayMetrics>().RateLimited(policy == "connect" ? "connect" : "auth");
                return ValueTask.CompletedTask;
            };
            o.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
            // Reconnect storms and socket abuse: a device reconnects with backoff, so even a
            // NAT shared by many devices stays well under this.
            o.AddPolicy("connect", ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = options.MaxConnectsPerMinutePerIp, Window = TimeSpan.FromMinutes(1) }));
        });
        builder.Services.AddCors(o =>
        {
            o.AddPolicy("pwa", p => p.WithOrigins(options.AllowedOrigins).WithMethods("GET", "POST").WithHeaders("content-type"));
            o.AddPolicy("app-timings", p => p.WithOrigins(options.AllowedOrigins).WithMethods("POST").WithHeaders("authorization", "content-type"));
            // Only a dev stack serves blobs itself; Azure Storage has its own CORS rules (infra/).
            o.AddPolicy("dev-blobs", p => p.WithOrigins(options.AllowedOrigins).WithMethods("GET", "PUT").WithHeaders("content-type", "x-ms-blob-type"));
        });
        builderHook?.Invoke(builder);

        var app = builder.Build();
        PublicFleetEndpoint.Map(app, options);
        app.UseForwardedHeaders();
        // Before the rate limiter, so a 429 counts. Only a fixed group name and status are kept.
        app.Use(async (ctx, next) =>
        {
            var stats = ctx.RequestServices.GetRequiredService<HourlyStats>();
            var group = HourlyStats.GroupOf(ctx.Request.Path, ctx.Request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase));
            if (group is null || !stats.Enabled) { await next(); return; }
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var status = StatusCodes.Status500InternalServerError;
            try { await next(); status = ctx.Response.StatusCode; }
            finally { stats.Record(group, System.Diagnostics.Stopwatch.GetElapsedTime(start), status); }
        });
        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            // 'self' alone does not cover WebSockets in every Safari, so name the socket origin.
            var wsScheme = ctx.Request.IsHttps ? "wss" : "ws";
            h["Content-Security-Policy"] = $"default-src 'self'; connect-src 'self' {wsScheme}://{ctx.Request.Host}; img-src 'self' data:; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'";
            await next();
        });
        app.UseRateLimiter();
        app.UseCors();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20),
            // Ping and require a pong, so a connection that died without a close frame is dropped.
            KeepAliveTimeout = TimeSpan.FromSeconds(30),
        });
        app.Lifetime.ApplicationStopping.Register(() => app.Services.GetRequiredService<RelayHub>().DrainAsync().Wait(TimeSpan.FromSeconds(5)));
        if (options.ServePwa)
        {
            app.UseDefaultFiles();
            app.UseStaticFiles(new StaticFileOptions
            {
                OnPrepareResponse = c =>
                {
                    if (c.File.Name.EndsWith(".webmanifest")) { c.Context.Response.ContentType = "application/manifest+json"; }
                    c.Context.Response.Headers.CacheControl = "no-cache";
                },
            });
        }
        else { app.MapGet("/", () => Results.Text("Slipgates relay. It serves no app code; the PWA is published separately.")); }

        // S3 (review-records.md): the GitHub App webhook, only with a secret and review records configured. A hint only.
        if (!string.IsNullOrEmpty(options.GitHubWebhook.Secret) && app.Services.GetRequiredService<RoleSeatBackend>().Reviews is { } reviews)
        {
            var hubForHints = app.Services.GetRequiredService<RelayHub>();
            var receiver = new GitHubWebhookReceiver(options.GitHubWebhook.Secret, options.GitHubWebhook.Installations, reviews, hubForHints.PushReviewHeadAsync);
            app.MapPost("/v1/github/webhook", async (HttpContext ctx) =>
            {
                // The server's general body limit is far smaller than a pull-request delivery; this endpoint keeps its own cap.
                if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                { limit.MaxRequestBodySize = GitHubWebhook.MaxBody + 1; }
                if (ctx.Request.ContentLength > GitHubWebhook.MaxBody) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
                using var body = new MemoryStream();
                var buffer = new byte[16384];
                for (int read; (read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0;)
                {
                    if (body.Length + read > GitHubWebhook.MaxBody) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
                    body.Write(buffer, 0, read);
                }
                var h = ctx.Request.Headers;
                return Results.StatusCode(await receiver.ReceiveAsync(h["X-GitHub-Event"], h["X-GitHub-Delivery"], h["X-Hub-Signature-256"], body.ToArray(), ctx.RequestAborted));
            });
        }

        // Liveness: the process answers. Version lets a deploy check which build is serving.
        app.MapGet("/healthz", (RelayHub hub) => Results.Ok(new { ok = true, online = hub.Online, version = options.Version, sockets = hub.OnlineByKind().Select(s => new { site = s.Site, kind = s.Kind, count = s.Count }) }));
        // Readiness: false once draining, so the platform stops sending new sockets here.
        app.MapGet("/readyz", (RelayHub hub) => hub.Draining
            ? Results.Json(new { ready = false }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Ok(new { ready = true }));

        // SRE's hourly rows: off (404) until a read key is set; a wrong key gets 401.
        app.MapGet("/v1/stats/hourly", async (HttpContext ctx, HourlyStats stats, int? hours) =>
        {
            if (!stats.Readable) { return Results.NotFound(); }
            if (!stats.KeyMatches(ctx.Request.Headers.Authorization.ToString())) { return Results.Unauthorized(); }
            var read = await stats.ReadAsync(Math.Clamp(hours ?? 24, 1, 72), ctx.RequestAborted);
            return Results.Ok(new { hours = read.Select(h => new { hour = h.Hour.UtcDateTime.ToString("yyyy-MM-ddTHH:00:00Z"), groups = h.Rows.Select(r => new { group = r.Group, count = r.Count, p50Ms = r.P50Ms, p90Ms = r.P90Ms, c4xx = r.C4xx, c5xx = r.C5xx }) }) });
        });

        // App send-to-settled timings (#1603): the account token, a small body, no use of the relay write budget.
        app.MapPost("/v1/stats/app-timings", async (HttpContext ctx, HourlyStats stats, Tokens tokens) =>
        {
            if (!stats.Enabled) { return Results.NotFound(); }
            var auth = ctx.Request.Headers.Authorization.ToString();
            var account = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? tokens.Validate(auth[7..].Trim()) : null;
            if (account is null) { return Results.Unauthorized(); }
            if (!stats.AdmitPost(account.Id)) { return Results.StatusCode(StatusCodes.Status429TooManyRequests); }
            if (ctx.Request.ContentLength > HourlyStats.MaxPostBytes) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
            using var ms = new MemoryStream();
            var buf = new byte[1024]; int n;
            while ((n = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > HourlyStats.MaxPostBytes) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
            }
            return stats.AddTimings(ms.ToArray()) is { } r ? Results.Json(new { accepted = r.Accepted, dropped = r.Dropped }, statusCode: StatusCodes.Status202Accepted) : Results.BadRequest();
        }).RequireCors("app-timings");

        // The key a browser subscribes with (applicationServerKey). Public by design.
        app.MapGet("/v1/push/key", (PushGateway push) =>
            push.PublicKey is { } k ? Results.Ok(new { key = k }) : Results.NotFound()).RequireCors("pwa");

        app.MapPost("/v1/auth/device", async (IHttpClientFactory f) =>
        {
            var gh = f.CreateClient("github");
            using var r = await gh.PostAsync($"{options.GitHubBaseUrl}/login/device/code",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = options.GitHubClientId }));
            if (!r.IsSuccessStatusCode) { return Results.StatusCode(StatusCodes.Status502BadGateway); }
            var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
            if (!j.TryGetProperty("device_code", out var code)) { return Results.StatusCode(StatusCodes.Status502BadGateway); }
            return Results.Ok(new
            {
                deviceCode = code.GetString(),
                userCode = j.GetProperty("user_code").GetString(),
                verificationUri = j.GetProperty("verification_uri").GetString(),
                interval = j.GetProperty("interval").GetInt32(),
                expiresIn = j.GetProperty("expires_in").GetInt32(),
            });
        }).RequireRateLimiting("auth").RequireCors("pwa");

        app.MapPost("/v1/auth/token", async (TokenRequest req, IHttpClientFactory f, Tokens tokens, RelayMetrics metrics, ILoggerFactory lf) =>
        {
            var log = lf.CreateLogger("auth");
            if (string.IsNullOrEmpty(req.DeviceCode) || req.DeviceCode.Length > 200) { return Results.BadRequest(new { error = "bad_request" }); }
            var gh = f.CreateClient("github");
            using var r = await gh.PostAsync($"{options.GitHubBaseUrl}/login/oauth/access_token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = options.GitHubClientId,
                ["device_code"] = req.DeviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            }));
            var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
            if (!j.TryGetProperty("access_token", out var at))
            {
                var error = j.TryGetProperty("error", out var e) ? e.GetString() : "github_error";
                return error switch
                {
                    "authorization_pending" => Results.Json(new { pending = true }, statusCode: 202),
                    "slow_down" => Results.Json(new { pending = true, interval = j.TryGetProperty("interval", out var i) ? i.GetInt32() : 10 }, statusCode: 202),
                    _ => SignInFailed(metrics, error),
                };
            }
            var githubToken = at.GetString()!;
            using var userReq = new HttpRequestMessage(HttpMethod.Get, $"{options.GitHubApiUrl}/user");
            userReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", githubToken);
            using var ur = await gh.SendAsync(userReq);
            if (!ur.IsSuccessStatusCode) { return Results.StatusCode(StatusCodes.Status502BadGateway); }
            var user = JsonDocument.Parse(await ur.Content.ReadAsStringAsync()).RootElement;
            var account = new Account(user.GetProperty("id").GetInt64().ToString(), user.GetProperty("login").GetString()!);
            await RevokeAsync(gh, githubToken, log);
            var (token, expires) = tokens.Issue(account);
            // No login or id: logs carry no identities (design §5.10).
            metrics.SignedIn("ok");
            log.LogInformation("sign-in completed");
            return Results.Ok(new { token, accountId = account.Id, login = account.Login, expiresAt = expires });
        }).RequireRateLimiting("auth").RequireCors("pwa");

        app.Map("/v1/ws", async (HttpContext ctx, RelayHub hub, RelayMetrics metrics) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            if (hub.Draining) { ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }
            // Browsers always send Origin; only the relay's own page and the allowed origins
            // may open a socket. Native clients send none.
            var origin = ctx.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !options.AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase)
                && !(Uri.TryCreate(origin, UriKind.Absolute, out var o) && o.Authority.Equals(ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
            {
                metrics.Refused(StatusCodes.Status403Forbidden);
                ctx.Response.StatusCode = 403;
                return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await hub.RunAsync(ws, ctx.RequestAborted, early: ctx.Request.Query["admit"] == "1", host: ctx.Request.Host.Host);
        }).RequireRateLimiting("connect");

        if (blobBackend is LocalBlobBackend local) { MapLocalBlobs(app, local, options.Blobs); }

        // The feedback upload: the ticket in the path is the credential. Write only, no GET.
        app.MapPut(FeedbackService.PathPrefix + "{ticket}", async (string ticket, HttpContext ctx) =>
        {
            var feedback = ctx.RequestServices.GetRequiredService<FeedbackService>();
            ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = options.Feedback.MaxBytes + 1;
            try { return Results.StatusCode(await feedback.UploadAsync(ticket, ctx.Request.Body, ctx.RequestAborted)); }
            catch (BadHttpRequestException) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
        }).RequireCors("dev-blobs");

        return app;

        async Task RevokeAsync(HttpClient gh, string githubToken, ILogger log)
        {
            if (string.IsNullOrEmpty(options.GitHubClientSecret)) { return; }
            using var del = new HttpRequestMessage(HttpMethod.Delete, $"{options.GitHubApiUrl}/applications/{options.GitHubClientId}/token")
            {
                Content = JsonContent.Create(new { access_token = githubToken }),
            };
            del.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{options.GitHubClientId}:{options.GitHubClientSecret}")));
            try
            {
                using var d = await gh.SendAsync(del);
                if (!d.IsSuccessStatusCode) { log.LogWarning("revoking the GitHub token returned {Status}", (int)d.StatusCode); }
            }
            catch (HttpRequestException e) { log.LogWarning("revoking the GitHub token failed: {Message}", e.Message); }
        }
    }

    static IResult SignInFailed(RelayMetrics metrics, string? error)
    {
        metrics.SignedIn("refused");
        return Results.BadRequest(new { error });
    }

    // The local backend's half of the Blob REST API: Put Blob (create only) and Get Blob on
    // URLs the relay signed, with Azure's status codes for what clients look at.
    static void MapLocalBlobs(WebApplication app, LocalBlobBackend local, BlobOptions o)
    {
        app.MapPut(LocalBlobBackend.PathPrefix + "{name}", async (string name, HttpContext ctx) =>
        {
            var q = ctx.Request.Query;
            if (!local.Allows(name, "c", q["sp"], q["se"], q["sig"], o.Time.GetUtcNow())) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
            if (ctx.Request.Headers["x-ms-blob-type"] != "BlockBlob") { return Results.BadRequest(); }
            ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = o.MaxBytes;
            using var ms = new MemoryStream();
            try { await ctx.Request.Body.CopyToAsync(ms); }
            catch (BadHttpRequestException) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
            return local.TryCreate(name, ms.ToArray()) ? Results.StatusCode(StatusCodes.Status201Created) : Results.Conflict();
        }).RequireCors("dev-blobs");
        app.MapGet(LocalBlobBackend.PathPrefix + "{name}", (string name, HttpContext ctx) =>
        {
            var q = ctx.Request.Query;
            if (!local.Allows(name, "r", q["sp"], q["se"], q["sig"], o.Time.GetUtcNow())) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
            return local.Read(name) is { } bytes ? Results.Bytes(bytes, "application/octet-stream") : Results.NotFound();
        }).RequireCors("dev-blobs");
    }

    public sealed record TokenRequest(string? DeviceCode);
}

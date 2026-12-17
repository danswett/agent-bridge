using System.Globalization;
using System.Net;
using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class RelayProbeTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 2, 6, 0, 0, TimeSpan.Zero);
    sealed class Fake : IRelayProbeTransport
    {
        internal readonly List<(Uri Uri, int Timeout, string Method, IReadOnlyDictionary<string, string>? Headers)> Requests = [];
        internal Func<Uri, RelayProbeHttp> Http = uri => uri.AbsolutePath switch
        {
            "/healthz" => Response(200, """{"ok":true,"online":3,"version":"abcdef123456789"}"""),
            "/v1/push/key" => Response(200, "{\"key\":\"" + new string('x', 87) + "\"}"),
            "/v1/auth/device" => Response(204),
            _ => Response(200)
        };
        public RelayProbeHttp Request(Uri uri, int timeout, string method = "GET", IReadOnlyDictionary<string, string>? headers = null)
        {
            Requests.Add((uri, timeout, method, headers));
            var response = Http(uri);
            return method == "OPTIONS" && response.Status == 204 && response.Headers.Count == 0
                ? response with { Headers = new Dictionary<string, string> { ["access-control-allow-origin"] = headers!["Origin"] } } : response;
        }
    }
    static RelayProbeHttp Response(int status, string body = "", long ms = 10, string? error = null) =>
        new(status, body, new Dictionary<string, string>(), ms, error);
    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    static (int Code, RelayProbeCommand.Result[] Rows, string Text) Run(Fake fake, params string[] args)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var code = RelayProbeCommand.Execute(RelayProbeCommand.Parse([.. args, "--json"]), output, fake, () => Now);
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal("2026-12-01 22:00 PT", json.RootElement.GetProperty("at").GetString());
        return (code, JsonSerializer.Deserialize<RelayProbeCommand.Result[]>(json.RootElement.GetProperty("results"))!, output.ToString());
    }

    [Theory]
    [InlineData("192.0.2.1", false)]
    [InlineData("192.0.2.1", true)]
    [InlineData("[2001:db8::1]", false)]
    [InlineData("[2001:db8::1]", true)]
    public void Custom_address_hosts_are_redacted_in_json_and_table(string host, bool json)
    {
        using var output = new StringWriter();
        Assert.Equal(0, RelayProbeCommand.Execute(RelayProbeCommand.Parse(json ? ["--url", $"https://{host}", "--json"] : ["--url", $"https://{host}"]), output, new Fake(), () => Now));
        Assert.DoesNotContain(host, output.ToString(), StringComparison.Ordinal);
        Assert.Contains("<address>", output.ToString(), StringComparison.Ordinal);
        if (json)
        {
            using var document = JsonDocument.Parse(output.ToString());
            Assert.All(document.RootElement.GetProperty("results").EnumerateArray(), row => Assert.Equal("<address>", row.GetProperty("Host").GetString()));
        }
    }

    [Fact]
    public void Unsupported_response_charset_fails_the_check_without_stopping_the_probe()
    {
        var requests = 0;
        using var transport = new RelayProbeTransport(new Handler((_, _) =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            response.Content.Headers.ContentType!.CharSet = "unknown-encoding";
            return Task.FromResult(response);
        }));
        using var output = new StringWriter();
        Assert.Equal(1, RelayProbeCommand.Execute(RelayProbeCommand.Parse(["--target", "all", "--json"]), output, transport, () => Now));
        using var document = JsonDocument.Parse(output.ToString());
        Assert.Equal(20, requests);
        Assert.All(document.RootElement.GetProperty("results").EnumerateArray(), row => Assert.Equal("FAIL", row.GetProperty("Status").GetString()));
    }

    [Fact]
    public void Native_http_disables_redirects_and_cookies_and_sends_anonymous_requests_with_response_decoding()
    {
        using var handler = RelayProbeTransport.Handler(false);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseDefaultCredentials);
        Assert.Null(handler.Credentials);
        using var transport = new RelayProbeTransport(new Handler((request, cancel) =>
        {
            Assert.True(cancel.CanBeCanceled);
            Assert.Equal("agent-bridge-ops-probe", request.Headers.UserAgent.ToString());
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\u00e9", System.Text.Encoding.Latin1) });
        }));
        var response = transport.Request(new("https://example.test/healthz"), 1);
        Assert.Equal(200, response.Status);
        Assert.Equal("\u00e9", response.Body);
        Assert.Equal("text/plain; charset=iso-8859-1", response.Header("Content-Type"));
    }

    [Fact]
    public void Named_targets_preserve_order_timeouts_all_checks_and_anonymous_preflights()
    {
        var fake = new Fake();
        var (code, rows, _) = Run(fake, "--target", "all", "--expect-version", "ABCDEF1");
        Assert.Equal(0, code);
        Assert.Equal(new[] { "production", "production-slipgates", "staging", "old" }, rows.Select(r => r.Target).Distinct());
        Assert.Equal(24, rows.Length);
        Assert.All(rows, r => Assert.Equal("PASS", r.Status));
        Assert.DoesNotContain(rows, r => r.Check.StartsWith("tls", StringComparison.Ordinal) || r.Check.StartsWith("dns", StringComparison.Ordinal));
        Assert.Equal(new[] { 15, 15, 90, 30 }, fake.Requests.Chunk(5).Select(c => c[0].Timeout));
        foreach (var group in fake.Requests.Chunk(5))
        {
            Assert.Equal(new[] { "/healthz", "/readyz", "/v1/push/key", "/v1/auth/device", "/v1/auth/device" }, group.Select(r => r.Uri.AbsolutePath));
            Assert.All(group.Take(3), r => { Assert.Equal("GET", r.Method); Assert.Null(r.Headers); });
            Assert.All(group.Skip(3), r =>
            {
                Assert.Equal("OPTIONS", r.Method);
                Assert.Equal(3, r.Headers!.Count);
                Assert.Equal("POST", r.Headers["Access-Control-Request-Method"]);
                Assert.Equal("content-type", r.Headers["Access-Control-Request-Headers"]);
            });
        }
        Assert.Equal(new[] { "https://danswett.github.io", "https://app.slipgates.com" },
            fake.Requests.Skip(3).Take(2).Select(r => r.Headers!["Origin"]));
        var names = Run(new Fake(), "--target", "production-names").Rows;
        Assert.Equal(new[] { "production", "production-slipgates" }, names.Select(r => r.Target).Distinct());
        Assert.Equal("production", Run(new Fake()).Rows[0].Target);
        Assert.Equal(1, Run(new Fake(), "--expect-version", "1234567").Code);
    }

    [Theory]
    [InlineData(503, "FAIL", "draining (503): a revision is stopping; if it persists, no replica is serving", 1)]
    [InlineData(404, "WARN", "no /readyz (spike build)", 2)]
    [InlineData(302, "FAIL", "HTTP 302", 1)]
    [InlineData(0, "FAIL", "offline <address>", 1)]
    public void Readiness_and_network_failures_retain_exit_precedence(int status, string state, string detail, int exit)
    {
        var fake = new Fake();
        var normal = fake.Http;
        fake.Http = u => u.AbsolutePath == "/readyz" ? Response(status, error: status == 0 ? "offline 192.0.2.1:443" : null) : normal(u);
        var (code, rows, _) = Run(fake);
        Assert.Equal(exit, code);
        Assert.Equal(state, rows.Single(r => r.Check == "readyz").Status);
        Assert.Equal(detail, rows.Single(r => r.Check == "readyz").Detail);
        Assert.Equal(1, Run(fake, "--expect-version", "1234567").Code);
    }

    [Theory]
    [InlineData(200, "{}", 0)]
    [InlineData(200, "not json", 0)]
    [InlineData(200, "{\"key\":\"short\"}", 5)]
    [InlineData(503, "{\"key\":\"ignored\"}", 0)]
    public void Push_key_requires_a_successful_87_character_key(int status, string body, int length)
    {
        var fake = new Fake();
        var normal = fake.Http;
        fake.Http = u => u.AbsolutePath == "/v1/push/key" ? Response(status, body) : normal(u);
        var (code, rows, _) = Run(fake);
        Assert.Equal(1, code);
        Assert.Equal($"HTTP {status}, key length {length}; push subscriptions can't be made", rows.Single(r => r.Check == "push key").Detail);
    }

    [Theory]
    [InlineData(200, "https://danswett.github.io", "PASS")]
    [InlineData(204, "*", "FAIL")]
    [InlineData(302, "https://danswett.github.io", "FAIL")]
    public void Cors_requires_both_success_status_and_the_requested_origin(int status, string origin, string expected)
    {
        var fake = new Fake();
        var normal = fake.Http;
        fake.Http = u => u.AbsolutePath == "/v1/auth/device" ? new(status, "", new Dictionary<string, string> { ["Access-Control-Allow-Origin"] = origin }, 1) : normal(u);
        var (_, rows, _) = Run(fake);
        Assert.Equal(expected, rows.Single(r => r.Check == "cors (pwa origin)").Status);
        Assert.Equal("FAIL", rows.Single(r => r.Check == "cors (app origin)").Status);
    }

    [Fact]
    public void Native_json_and_table_keep_property_names_headers_wrapping_and_blank_lines()
    {
        RelayProbeCommand.Result[] rows = [new("custom", "example.test", "healthz", "PASS", "ok in 10 ms; 1 online"),
            new("custom", "example.test", "readyz", "WARN", "no /readyz (spike build)")];
        using var table = new StringWriter();
        RelayProbeCommand.WriteTable(rows, table);
        Assert.Equal(string.Join(Environment.NewLine, "", "Target Host         Check   Status Detail",
            "------ ----         -----   ------ ------",
            "custom example.test healthz PASS   ok in 10 ms; 1 online",
            "custom example.test readyz  WARN   no /readyz (spike build)", "", "", ""), table.ToString());
        using var wrapped = new StringWriter();
        RelayProbeCommand.WriteTable([rows[0] with { Detail = string.Concat(Enumerable.Repeat("word ", 45)) }], wrapped);
        Assert.All(wrapped.ToString().Split(Environment.NewLine), line => Assert.True(line.Length <= 200));
        Assert.Contains(Environment.NewLine + new string(' ', 35) + "word", wrapped.ToString());
        using var rendered = new StringWriter();
        Assert.Equal(0, RelayProbeCommand.Execute(RelayProbeCommand.Parse([]), rendered, new Fake(), () => Now));
        Assert.StartsWith("Relay probe at 2026-12-01 22:00 PT" + Environment.NewLine + Environment.NewLine, rendered.ToString());
        using var json = JsonDocument.Parse(Run(new Fake()).Text);
        Assert.Equal(new[] { "at", "results" }, json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(new[] { "Target", "Host", "Check", "Status", "Detail" }, json.RootElement.GetProperty("results")[0].EnumerateObject().Select(p => p.Name));
        using var help = new StringWriter();
        Assert.Equal(0, Program.Run(["relay-probe", "--help"], help));
        Assert.Contains("TLS/DNS not run", help.ToString());
    }
}

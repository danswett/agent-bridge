using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class RelayProbeTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 2, 6, 0, 0, TimeSpan.Zero);
    sealed class Fake : IRelayProbeTransport
    {
        internal readonly List<(Uri Uri, int Timeout, string Method, IReadOnlyDictionary<string, string>? Headers)> Requests = [];
        internal readonly List<Uri> Certificates = [];
        internal readonly List<(string Name, string Type)> Queries = [];
        internal string? AllowHeaders = "content-type";
        internal Func<Uri, RelayProbeHttp> Http = uri => uri.AbsolutePath switch
        {
            "/healthz" => Response(200, """{"ok":true,"online":3,"version":"abcdef123456789"}"""),
            "/v1/push/key" => Response(200, "{\"key\":\"" + new string('x', 87) + "\"}"),
            "/v1/auth/device" => Response(204),
            _ => Response(200)
        };
        internal RelayProbeCertificate Cert = new(Now.AddDays(40), "CN=Offline CA, O=Test", "Tls13", SslPolicyErrors.None);
        internal Exception? CertError;
        internal Func<string, string, IReadOnlyList<RelayProbeAnswer>> Dns = (_, type) =>
            type == "CNAME" ? [new(1, "192.0.2.1"), new(5, RelayProbeCommand.Cname.ToUpperInvariant() + ".")]
            : [new(16, " \"" + RelayProbeCommand.Asuid.ToLowerInvariant() + "\" ")];
        public RelayProbeHttp Request(Uri uri, int timeout, string method = "GET", IReadOnlyDictionary<string, string>? headers = null)
        {
            Requests.Add((uri, timeout, method, headers));
            var response = Http(uri);
            if (method == "OPTIONS" && response.Status == 204 && response.Headers.Count == 0)
            {
                var fields = new Dictionary<string, string> { ["access-control-allow-origin"] = headers!["Origin"] };
                if (AllowHeaders is not null) fields["access-control-allow-headers"] = AllowHeaders;
                return response with { Headers = fields };
            }
            return response;
        }
        public RelayProbeCertificate Certificate(Uri uri)
        {
            Certificates.Add(uri);
            if (CertError is not null) throw CertError;
            return Cert;
        }
        public IReadOnlyList<RelayProbeAnswer> Resolve(string name, string type) { Queries.Add((name, type)); return Dns(name, type); }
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
        var (code, rows, _) = Run(new Fake { Http = uri => transport.Request(uri, 1) }, "--target", "all");
        Assert.Equal(1, code);
        Assert.Equal(20, requests);
        Assert.All(rows.Where(row => row.Check is "healthz" or "readyz" or "push key" || row.Check.StartsWith("cors", StringComparison.Ordinal)),
            row => Assert.Equal("FAIL", row.Status));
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
        Assert.Equal(32, rows.Length);
        Assert.All(rows, r => Assert.Equal("PASS", r.Status));
        Assert.Equal(new[] { 15, 15, 90, 30 }, fake.Requests.Chunk(5).Select(c => c[0].Timeout));
        Assert.Equal(4, fake.Certificates.Count);
        Assert.Equal(new[] { ("relay.bad-duck.com", "CNAME"), ("asuid.relay.bad-duck.com", "TXT"),
            ("relay.slipgates.com", "CNAME"), ("asuid.relay.slipgates.com", "TXT") }, fake.Queries);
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
    }

    [Theory]
    [InlineData("not-json-secret", "HTTP 200 but not the expected JSON (no content type, 15 chars)", false)]
    [InlineData("null", "HTTP 200 but not the expected JSON (no content type, 4 chars)", false)]
    [InlineData("[]", "HTTP 200 but not the expected JSON (no content type, 2 chars)", false)]
    [InlineData("{}", "answered, but ok is not true", true)]
    [InlineData("{\"ok\":false}", "answered, but ok is not true", true)]
    public void Bad_health_does_not_echo_bodies_or_stop_other_checks(string body, string detail, bool version)
    {
        var fake = new Fake();
        var normal = fake.Http;
        fake.Http = u => u.AbsolutePath == "/healthz" ? Response(200, body) : normal(u);
        var (code, rows, text) = Run(fake);
        Assert.Equal(1, code);
        Assert.Equal(detail, rows[0].Detail);
        Assert.Equal(version, rows.Any(r => r.Check == "version"));
        Assert.DoesNotContain("not-json-secret", text);
        Assert.Equal(5, fake.Requests.Count);
        Assert.Equal(2, fake.Queries.Count);
    }

    [Theory]
    [InlineData(502, null, "HTTP 502 in 10 ms")]
    [InlineData(0, "peer 192.0.2.1:443 unreachable", "peer <address> unreachable")]
    public void Health_http_errors_preserve_details_and_continue(int status, string? error, string detail)
    {
        var fake = new Fake();
        var normal = fake.Http;
        fake.Http = u => u.AbsolutePath == "/healthz" ? Response(status, error: error) : normal(u);
        var (code, rows, _) = Run(fake);
        Assert.Equal(1, code);
        Assert.Equal(detail, rows[0].Detail);
        Assert.DoesNotContain(rows, r => r.Check == "version");
        Assert.Equal("dns asuid txt", rows[^1].Check);
    }

    [Fact]
    public void Legacy_single_item_json_arrays_and_numeric_values_keep_their_output()
    {
        var fake = new Fake();
        var normal = fake.Http;
        fake.Http = u => u.AbsolutePath == "/healthz" ? Response(200, """[{"ok":true,"online":1e3,"version":1.50}]""") : normal(u);
        var (code, rows, _) = Run(fake, "--target", "PRODUCTION");
        Assert.Equal(0, code);
        Assert.Equal("PRODUCTION", rows[0].Target);
        Assert.Equal("ok in 10 ms; 1000 online", rows[0].Detail);
        Assert.Equal("serving 1.5", rows[1].Detail);
    }

    [Theory]
    [InlineData(1500, "production", "PASS")]
    [InlineData(1501, "production", "WARN")]
    [InlineData(90000, "staging", "PASS")]
    public void Latency_boundary_exempts_cold_starting_staging(long ms, string target, string status)
    {
        var fake = new Fake();
        var normal = fake.Http;
        fake.Http = u => u.AbsolutePath == "/healthz" ? Response(200, """{"ok":true}""", ms) : normal(u);
        var (_, rows, _) = Run(fake, "--target", target);
        Assert.Equal(status, rows[0].Status);
        Assert.Equal($"ok in {ms} ms; ? online", rows[0].Detail);
        Assert.Equal("no version reported (spike build?)", rows[1].Detail);
        Assert.Equal(1, Run(fake, "--target", target, "--expect-version", "abcdef1").Code);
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
        fake.Http = u => u.AbsolutePath == "/v1/auth/device" ? new(status, "", new Dictionary<string, string>
        { ["Access-Control-Allow-Origin"] = origin, ["Access-Control-Allow-Headers"] = "content-type" }, 1) : normal(u);
        var (_, rows, _) = Run(fake);
        Assert.Equal(expected, rows.Single(r => r.Check == "cors (pwa origin)").Status);
        Assert.Equal("FAIL", rows.Single(r => r.Check == "cors (app origin)").Status);
    }

    [Theory]
    [InlineData(null, "FAIL", 1)]
    [InlineData("", "FAIL", 1)]
    [InlineData("x-content-type, authorization", "FAIL", 1)]
    [InlineData("content-*", "FAIL", 1)]
    [InlineData("CONTENT-TYPE", "PASS", 0)]
    [InlineData("authorization,\tContent-Type ", "PASS", 0)]
    [InlineData("*", "PASS", 0)]
    public void Cors_requires_content_type_permission_for_anonymous_preflights(string? allowHeaders, string expected, int exit)
    {
        var (code, rows, _) = Run(new Fake { AllowHeaders = allowHeaders });
        Assert.All(rows.Where(r => r.Check.StartsWith("cors", StringComparison.Ordinal)), r => Assert.Equal(expected, r.Status));
        Assert.Equal(exit, code);
    }

    [Theory]
    [InlineData(21, SslPolicyErrors.None, "PASS", 0)]
    [InlineData(20.99, SslPolicyErrors.None, "WARN", 2)]
    [InlineData(-1, SslPolicyErrors.RemoteCertificateChainErrors, "FAIL", 1)]
    [InlineData(40, SslPolicyErrors.RemoteCertificateNameMismatch, "FAIL", 1)]
    public void Certificate_expiry_policy_errors_and_pacific_details_are_preserved(double days, SslPolicyErrors errors, string state, int exit)
    {
        var fake = new Fake { Cert = new(Now.AddDays(days), "CN=Offline CA, O=Test", "Tls12", errors) };
        var (code, rows, _) = Run(fake);
        var cert = rows.Single(r => r.Check == "tls certificate");
        Assert.Equal(exit, code);
        Assert.Equal(state, cert.Status);
        Assert.Contains($"({Math.Floor(days)} days), issuer Offline CA, Tls12", cert.Detail);
        Assert.Equal(days < 21 && errors == SslPolicyErrors.None, cert.Detail.StartsWith("renewal overdue?", StringComparison.Ordinal));
        Assert.Equal("2026-07-01 05:00 PT", RelayProbeCommand.Pacific(new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void Custom_urls_keep_ports_and_paths_skip_dns_and_warn_for_plain_http()
    {
        var fake = new Fake();
        var (code, rows, _) = Run(fake, "--url", "http://example.test:8123/base///");
        Assert.Equal(1, code);
        Assert.Equal("not checked: http, not https", rows.Single(r => r.Check == "tls certificate").Detail);
        Assert.Equal("http://example.test:8123/base/healthz", fake.Requests[0].Uri.AbsoluteUri);
        Assert.All(fake.Requests, r => Assert.Equal(30, r.Timeout));
        Assert.Empty(fake.Certificates);
        Assert.Empty(fake.Queries);
        fake = new Fake { CertError = new IOException("peer [2001:db8::1]:443 failed") };
        var result = Run(fake, "--url", "https://example.test:8443/");
        Assert.Equal(8443, Assert.Single(fake.Certificates).Port);
        Assert.Equal("peer <address> failed", result.Rows.Single(r => r.Check == "tls certificate").Detail);
    }

    [Theory]
    [InlineData("missing", "dns cname", "no CNAME for relay.bad-duck.com (proxied, or record removed); certificate renewal will fail")]
    [InlineData("wrong", "dns cname", "CNAME to wrong.test, expected " + RelayProbeCommand.Cname)]
    [InlineData("txt-missing", "dns asuid txt", "asuid.relay.bad-duck.com TXT missing; certificate renewal will fail")]
    [InlineData("txt-wrong", "dns asuid txt", "asuid.relay.bad-duck.com TXT doesn't match the environment's verification id (stale or another environment's); renewal will fail")]
    public void Dns_checks_the_first_cname_and_exact_environment_verification_id(string scenario, string check, string detail)
    {
        var fake = new Fake();
        var normal = fake.Dns;
        fake.Dns = (name, type) => scenario switch
        {
            "missing" when type == "CNAME" => [new(1, "192.0.2.1")],
            "wrong" when type == "CNAME" => [new(5, "wrong.test."), new(5, RelayProbeCommand.Cname)],
            "txt-missing" when type == "TXT" => [],
            "txt-wrong" when type == "TXT" => [new(16, "stale")],
            _ => normal(name, type)
        };
        var (code, rows, _) = Run(fake);
        Assert.Equal(1, code);
        Assert.Equal(detail, rows.Single(r => r.Check == check).Detail);
    }

    [Fact]
    public void Dns_errors_are_warnings_and_all_details_are_redacted_before_truncation()
    {
        var fake = new Fake { Dns = (_, _) => throw new HttpRequestException("resolver 192.0.2.1:443 and [2001:db8::1] failed") };
        var (code, rows, _) = Run(fake);
        Assert.Equal(2, code);
        Assert.Equal("DNS-over-HTTPS lookup failed: resolver <address> and <address> failed", rows.Single(r => r.Check == "dns").Detail);
        Assert.Equal(new string('x', 200) + "\u2026", RelayProbeCommand.Redact(new string('x', 210)));
        Assert.Equal("<address> " + new string('x', 190) + "\u2026", RelayProbeCommand.Redact("192.0.2.1 " + new string('x', 210)));
    }

    [Fact]
    public void Native_json_and_table_keep_property_names_headers_wrapping_and_blank_lines()
    {
        RelayProbeCommand.Result[] rows = [new("custom", "example.test", "healthz", "PASS", "ok in 10 ms; 1 online"),
            new("custom", "example.test", "tls certificate", "WARN", "not checked: http, not https")];
        using var table = new StringWriter();
        RelayProbeCommand.WriteTable(rows, table);
        Assert.Equal(string.Join(Environment.NewLine, "", "Target Host         Check           Status Detail",
            "------ ----         -----           ------ ------",
            "custom example.test healthz         PASS   ok in 10 ms; 1 online",
            "custom example.test tls certificate WARN   not checked: http, not https", "", "", ""), table.ToString());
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
        Assert.Contains("TLS and public DNS", help.ToString());
    }

    [Theory]
    [InlineData("--target", "unknown")]
    [InlineData("--url", "relative")]
    [InlineData("--expect-version", "abcdef")]
    [InlineData("--target")]
    [InlineData("--url", "https://example.test", "--target", "all")]
    [InlineData("--json", "--json")]
    [InlineData("--unknown")]
    public void Invalid_arguments_are_rejected_before_network_access(params string[] args) =>
        Assert.Throws<ArgumentException>(() => RelayProbeCommand.Parse(args));

    [Theory]
    [InlineData(302, false)]
    [InlineData(300, true)]
    [InlineData(301, true)]
    [InlineData(302, true)]
    [InlineData(303, true)]
    [InlineData(307, true)]
    [InlineData(308, true)]
    public void Native_http_keeps_redirects_status_utf8_headers_user_agent_and_cancellation_offline(int status, bool redirect)
    {
        using var settings = RelayProbeTransport.Handler(false);
        Assert.False(settings.AllowAutoRedirect);
        Assert.False(settings.UseCookies);
        var requests = 0;
        using var transport = new RelayProbeTransport(new Handler((request, cancel) =>
        {
            requests++;
            Assert.True(cancel.CanBeCanceled);
            Assert.Equal("agent-bridge-ops-probe", request.Headers.UserAgent.ToString());
            Assert.Equal(HttpMethod.Options, request.Method);
            Assert.Equal("https://app.slipgates.com", Assert.Single(request.Headers.GetValues("Origin")));
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("caf\u00e9")) };
            response.Headers.TryAddWithoutValidation("X-Multiple", new[] { "first", "second" });
            response.Headers.TryAddWithoutValidation("Access-Control-Allow-Headers", new[] { "x-other", "CONTENT-TYPE" });
            if (redirect) response.Headers.Location = new("https://example.invalid/private?secret=hidden");
            return Task.FromResult(response);
        }));
        var result = transport.Request(new("https://example.test:8443/path"), 15, "OPTIONS", new Dictionary<string, string> { ["Origin"] = "https://app.slipgates.com" });
        Assert.Equal(status, result.Status);
        Assert.Equal(redirect ? "" : "caf\u00e9", result.Body);
        Assert.Equal(redirect ? null : "first", result.Header("x-multiple"));
        Assert.Equal(redirect ? null : "x-other, CONTENT-TYPE", result.Header("Access-Control-Allow-Headers"));
        Assert.Equal(redirect ? $"HTTP {status}: redirect refused." : null, result.Error);
        Assert.Equal(1, requests);
        Assert.Null(result.Header("Location"));
        using var failed = new RelayProbeTransport(new Handler((_, _) => throw new HttpRequestException("offline")));
        Assert.Equal("offline", failed.Request(new("https://example.test"), 15).Error);
        using var timeout = new RelayProbeTransport(new Handler((_, _) => throw new TaskCanceledException("timed out")));
        Assert.Equal(0, timeout.Request(new("https://example.test"), 15).Status);
    }

    [Fact]
    public void Native_doh_uses_public_endpoint_json_accept_header_and_filters_answers_without_addresses()
    {
        using var transport = new RelayProbeTransport(dnsHandler: new Handler((request, cancel) =>
        {
            Assert.Equal("https://cloudflare-dns.com/dns-query?name=asuid.example.test&type=TXT", request.RequestUri!.AbsoluteUri);
            Assert.Equal("application/dns-json", request.Headers.Accept.ToString());
            Assert.True(cancel.CanBeCanceled);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"Answer":[{"data":"ignored"},{"type":"16","data":"\"id\""}]}""") });
        }));
        Assert.Equal(new RelayProbeAnswer(16, "\"id\""), Assert.Single(transport.Resolve("asuid.example.test", "TXT"), a => a.Type == 16));
        using var empty = new RelayProbeTransport(dnsHandler: new Handler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })));
        Assert.Empty(empty.Resolve("example.test", "CNAME"));
        using var failed = new RelayProbeTransport(dnsHandler: new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
        Assert.Throws<HttpRequestException>(() => failed.Resolve("example.test", "CNAME"));
    }

    [Fact]
    public void Native_tls_describes_untrusted_certificates_without_installing_keys_or_changing_trust()
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(Now.AddDays(-1), Now.AddDays(2));
        var result = RelayProbeTransport.Describe(cert, SslProtocols.Tls12, SslPolicyErrors.RemoteCertificateChainErrors);
        Assert.Equal(SslPolicyErrors.RemoteCertificateChainErrors, result.Errors);
        Assert.Equal("Tls12", result.Protocol);
        Assert.Equal("CN=localhost", result.Issuer);
        Assert.Equal(cert.NotAfter.ToUniversalTime(), result.Expires.UtcDateTime);
    }

    [Fact]
    public async Task Native_tls_handshakes_on_the_custom_port_and_surfaces_peer_failure()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cancel.Token);
            var buffer = new byte[1];
            Assert.Equal(1, await client.GetStream().ReadAsync(buffer, cancel.Token));
            Assert.Equal(22, buffer[0]);
        }, cancel.Token);
        using var transport = new RelayProbeTransport();
        var error = Assert.ThrowsAny<IOException>(() => transport.Certificate(new($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}")));
        await server;
        Assert.True(RelayProbeTransport.IsNetworkError(error));
    }
}

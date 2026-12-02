using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static AgentBridge.Quality.RelayProbeCommand;

namespace AgentBridge.Quality.Tests;

public sealed class RelayProbeCommandTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-02T06:00:00Z");
    const string ProductionCname = "agent-bridge-relay.icyflower-4f71155d.westus2.azurecontainerapps.io";
    const string ProductionAsuid = "9E5A7D37AE5B378B92399BA82D0EEEF5F4674EE876FF3BF49EB6BB4B53A20E60";

    [Theory]
    [InlineData("production", 1, 15, 2)]
    [InlineData("production-slipgates", 1, 15, 2)]
    [InlineData("production-names", 2, 15, 4)]
    [InlineData("staging", 1, 90, 0)]
    [InlineData("old", 1, 30, 0)]
    [InlineData("all", 4, 0, 4)]
    public void Named_targets_keep_order_timeouts_requests_and_success_output(string target, int count, int timeout, int dns)
    {
        using var io = new FakeTransport();
        var (code, results, _) = Probe(io, ["--target", target, "--expect-version", "abcdef0"]);
        Assert.Equal(0, code);
        Assert.Equal(count * 5, io.Requests.Count);
        Assert.Equal(dns, io.Lookups.Count);
        if (timeout != 0) Assert.All(io.Requests, r => Assert.Equal(timeout, r.Timeout));
        else Assert.Equal(new[] { 15, 15, 90, 30 }, io.Requests.Chunk(5).Select(c => c[0].Timeout));
        Assert.Equal(target == "all" ? new[] { "production", "production-slipgates", "staging", "old" } :
            target == "production-names" ? new[] { "production", "production-slipgates" } : [target],
            results.Select(r => r.GetProperty("Target").GetString()).Distinct());
        Assert.All(results, r => Assert.Equal("PASS", r.GetProperty("Status").GetString()));
        Assert.Contains(results, r => Detail(r) == "serving abcdef0");
        Assert.Contains(results, r => Detail(r) == "VAPID public key served (87 chars)");
        Assert.Contains(results, r => Detail(r) == "ready in 7 ms");
        Assert.All(io.Requests.Where(r => r.Method == "OPTIONS"), r =>
        {
            Assert.Equal("POST", r.Headers!["Access-Control-Request-Method"]);
            Assert.Equal("content-type", r.Headers["Access-Control-Request-Headers"]);
            Assert.Contains(r.Headers["Origin"], new[] { "https://danswett.github.io", "https://app.slipgates.com" });
        });
        Assert.All(io.Lookups.Chunk(2), pair =>
        {
            Assert.Equal("CNAME", pair[0].Type);
            Assert.Equal(("asuid." + pair[0].Name, "TXT"), pair[1]);
        });
    }

    [Fact]
    public void Custom_urls_trim_trailing_slashes_keep_ports_skip_dns_and_warn_for_plain_http()
    {
        using var io = new FakeTransport();
        var (code, results, _) = Probe(io, ["--url", "http://probe.example:8080/base///"]);
        Assert.Equal(2, code);
        Assert.Equal("http://probe.example:8080/base/healthz", io.Requests[0].Url);
        Assert.All(io.Requests, r => Assert.Equal(30, r.Timeout));
        Assert.All(results, r => Assert.Equal("probe.example", r.GetProperty("Host").GetString()));
        Assert.Empty(io.Lookups);
        Assert.Empty(io.CertificateUris);
        Assert.Equal("not checked: http, not https", Detail(results[^1]));
        Probe(io, ["--url", "https://probe.example:9443"]);
        Assert.Equal(9443, Assert.Single(io.CertificateUris).Port);
    }

    [Theory]
    [InlineData("not json", "text/html", "HTTP 200 but not the expected JSON (text/html, 8 chars)", null)]
    [InlineData("null", "", "HTTP 200 but not the expected JSON (no content type, 4 chars)", null)]
    [InlineData("{}", "", "answered, but ok is not true", "no version reported (spike build?)")]
    [InlineData("{\"ok\":false,\"version\":\"123\"}", "", "answered, but ok is not true", "serving 123")]
    [InlineData("{\"OK\":true}", "", "ok in 7 ms; ? online", "no version reported (spike build?)")]
    public void Health_json_failures_never_echo_bodies_or_stop_later_checks(string body, string type, string health, string? version)
    {
        using var io = new FakeTransport();
        io.Health = new(200, body, new Dictionary<string, string> { ["content-type"] = type }, 7);
        var (_, results, _) = Probe(io);
        Assert.Equal(health, Detail(results[0]));
        Assert.Equal(version is null ? 8 : 9, results.Length);
        if (version is not null) Assert.Equal(version, Detail(results[1]));
        Assert.Equal(5, io.Requests.Count);
        Assert.Equal(2, io.Lookups.Count);
    }

    [Theory]
    [InlineData("production", 1500, "PASS")]
    [InlineData("production", 1501, "WARN")]
    [InlineData("staging", 1501, "PASS")]
    public void Health_latency_threshold_does_not_warn_for_cold_staging(string target, long ms, string status)
    {
        using var io = new FakeTransport();
        io.Health = Good("{\"ok\":true,\"version\":\"ABCDEF012345\",\"online\":0}") with { Ms = ms };
        var (code, results, _) = Probe(io, ["--target", target, "--expect-version", "abcdef0"]);
        Assert.Equal(status == "WARN" ? 2 : 0, code);
        Assert.Equal(status, results[0].GetProperty("Status").GetString());
        Assert.Equal($"ok in {ms} ms; 0 online", Detail(results[0]));
        Assert.Equal("serving ABCDEF0", Detail(results[1]));
        var (badCode, mismatch, _) = Probe(io, ["--expect-version", "7654321"]);
        Assert.Equal(1, badCode);
        Assert.Equal("serving ABCDEF0, expected 7654321", Detail(mismatch[1]));
    }

    [Theory]
    [InlineData(503, "FAIL", "draining (503): a revision is stopping; if it persists, no replica is serving", 1)]
    [InlineData(404, "WARN", "no /readyz (spike build)", 2)]
    [InlineData(302, "FAIL", "HTTP 302", 1)]
    [InlineData(0, "FAIL", "connection failed", 1)]
    public void Readiness_preserves_special_statuses_errors_and_exit_precedence(int status, string state, string detail, int exit)
    {
        using var io = new FakeTransport { Ready = new(status, "", new Dictionary<string, string>(), 7, status == 0 ? detail : null) };
        var (code, results, _) = Probe(io);
        Assert.Equal(exit, code);
        Assert.Equal(state, Check(results, "readyz").GetProperty("Status").GetString());
        Assert.Equal(detail, Detail(Check(results, "readyz")));
        io.Health = new(301, "", new Dictionary<string, string>(), 9);
        var (failed, errors, _) = Probe(io);
        Assert.Equal(1, failed);
        Assert.Equal("HTTP 301 in 9 ms", Detail(errors[0]));
    }

    [Theory]
    [InlineData("{\"key\":\"short\"}", 200, 5)]
    [InlineData("not json", 200, 0)]
    [InlineData("{}", 200, 0)]
    [InlineData("{\"key\":12345}", 200, 5)]
    [InlineData("{\"key\":\"ignored\"}", 503, 0)]
    public void Push_key_failures_report_only_status_and_length(string body, int status, int length)
    {
        using var io = new FakeTransport { Key = Good(body) with { Status = status } };
        var (code, results, _) = Probe(io);
        Assert.Equal(1, code);
        Assert.Equal($"HTTP {status}, key length {length}; push subscriptions can't be made", Detail(Check(results, "push key")));
    }

    [Theory]
    [InlineData(200, true, 0)]
    [InlineData(204, true, 0)]
    [InlineData(302, true, 1)]
    [InlineData(204, false, 1)]
    public void Both_cors_preflights_require_success_and_the_matching_first_origin(int status, bool matching, int exit)
    {
        using var io = new FakeTransport { CorsStatus = status, CorsMatches = matching };
        var (code, results, _) = Probe(io);
        Assert.Equal(exit, code);
        foreach (var (check, origin) in new[] { ("cors (pwa origin)", "https://danswett.github.io"), ("cors (app origin)", "https://app.slipgates.com") })
            Assert.Equal(exit == 0 ? $"preflight allows {origin}" : $"preflight HTTP {status}, allow-origin '{(matching ? origin : "")}': {origin} can't sign in",
                Detail(Check(results, check)));
    }

    [Theory]
    [InlineData(21, SslPolicyErrors.None, 0, "")]
    [InlineData(20, SslPolicyErrors.None, 2, "renewal overdue? ")]
    [InlineData(-1, SslPolicyErrors.RemoteCertificateChainErrors, 1, "RemoteCertificateChainErrors; ")]
    [InlineData(50, SslPolicyErrors.RemoteCertificateNameMismatch, 1, "RemoteCertificateNameMismatch; ")]
    public void Tls_policy_expiry_floor_and_pacific_output_match_the_probe(double days, SslPolicyErrors errors, int exit, string prefix)
    {
        using var io = new FakeTransport { Cert = new(Now.AddDays(days + 0.5), "CN=Example Issuer, O=Example", SslProtocols.Tls13, errors) };
        var (code, results, _) = Probe(io);
        Assert.Equal(exit, code);
        var expires = TimeZoneInfo.ConvertTime(io.Cert.Expires, TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"));
        Assert.Equal($"{prefix}expires {expires:yyyy-MM-dd HH:mm} PT ({days} days), issuer Example Issuer, Tls13", Detail(Check(results, "tls certificate")));
        io.CertificateError = new IOException("handshake stalled at 192.0.2.1:443");
        var (failed, failedResults, _) = Probe(io);
        Assert.Equal(1, failed);
        Assert.Equal("handshake stalled at <address>", Detail(Check(failedResults, "tls certificate")));
    }

    [Theory]
    [InlineData("", "", "no CNAME", "TXT missing")]
    [InlineData("wrong.example.", "stale", "CNAME to wrong.example, expected", "TXT doesn't match")]
    [InlineData(ProductionCname, ProductionAsuid, "CNAME to the production app (DNS only)", "matches the environment's verification id")]
    public void Dns_filters_record_types_trims_values_and_compares_environment_ids(string cname, string txt, string cnameDetail, string txtDetail)
    {
        using var io = new FakeTransport { CnameValue = cname, TxtValue = txt };
        var (code, results, _) = Probe(io);
        Assert.Equal(cname == ProductionCname ? 0 : 1, code);
        Assert.StartsWith(cnameDetail, Detail(Check(results, "dns cname")), StringComparison.Ordinal);
        Assert.Contains(txtDetail, Detail(Check(results, "dns asuid txt")), StringComparison.Ordinal);
        io.DnsError = new HttpRequestException("resolver [2001:db8::1]:443 unavailable");
        var (warn, unavailable, _) = Probe(io);
        Assert.Equal(2, warn);
        Assert.Equal("DNS-over-HTTPS lookup failed: resolver <address> unavailable", Detail(Check(unavailable, "dns")));
        Assert.DoesNotContain(unavailable, r => r.GetProperty("Check").GetString() == "dns asuid txt");
    }

    [Fact]
    public void Json_and_table_keep_schema_redaction_truncation_and_pacific_date_without_raw_bodies()
    {
        using var io = new FakeTransport { Health = new(0, "never echoed", new Dictionary<string, string>(), 0, "192.0.2.4:443 " + new string('x', 220)) };
        var (code, results, text) = Probe(io);
        Assert.Equal(1, code);
        Assert.StartsWith("{\n  \"at\": \"2026-12-01 22:00 PT\",\n  \"results\": [", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Equal(new[] { "Target", "Host", "Check", "Status", "Detail" }, results[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal("<address> " + new string('x', 190) + "\u2026", Detail(results[0]));
        Assert.DoesNotContain("never echoed", text, StringComparison.Ordinal);
        using var output = new StringWriter();
        Assert.Equal(2, Run(["--url", "http://probe.example"], output, new FakeTransport(), () => Now));
        var table = output.ToString().ReplaceLineEndings("\n");
        Assert.Equal(("""
            Relay probe at 2026-12-01 22:00 PT

            Target Host          Check             Status Detail
            ------ ----          -----             ------ ------
            custom probe.example healthz           PASS   ok in 7 ms; 3 online
            custom probe.example version           PASS   serving abcdef0
            custom probe.example readyz            PASS   ready in 7 ms
            custom probe.example push key          PASS   VAPID public key served (87 chars)
            custom probe.example cors (pwa origin) PASS   preflight allows https://danswett.github.io
            custom probe.example cors (app origin) PASS   preflight allows https://app.slipgates.com
            custom probe.example tls certificate   WARN   not checked: http, not https
            """ + "\n\n\n").ReplaceLineEndings("\n"), table);
    }

    [Fact]
    public void Native_http_and_doh_use_anonymous_bounded_requests_without_a_shell()
    {
        var requests = new List<string>();
        using var io = new NativeTransport(new Handler((request, cancel) =>
        {
            Assert.True(cancel.CanBeCanceled);
            Assert.Null(request.Headers.Authorization);
            requests.Add(request.RequestUri!.AbsoluteUri);
            if (request.RequestUri.Host == "cloudflare-dns.com")
            {
                Assert.Equal("application/dns-json", Assert.Single(request.Headers.Accept).MediaType);
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"Answer\":[{\"type\":5,\"data\":\"target.example.\"}]}") };
            }
            Assert.Equal("agent-bridge-ops-probe", request.Headers.UserAgent.ToString());
            Assert.Equal(HttpMethod.Options, request.Method);
            Assert.Equal("https://app.slipgates.com", Assert.Single(request.Headers.GetValues("Origin")));
            var response = new HttpResponseMessage(HttpStatusCode.Found) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("redirect body")) };
            response.Headers.TryAddWithoutValidation("Location", "https://not-followed.example");
            response.Headers.TryAddWithoutValidation("Access-Control-Allow-Origin", new[] { "first", "second" });
            return response;
        }));
        var response = io.Request("https://probe.example/path", 15, new Dictionary<string, string> { ["Origin"] = "https://app.slipgates.com" }, "OPTIONS");
        Assert.Equal(302, response.Status);
        Assert.Equal("redirect body", response.Body);
        Assert.Equal("first", response.Header("access-control-allow-origin"));
        Assert.Equal("target.example.", io.Resolve("probe.example", "CNAME")[0].GetProperty("data").GetString());
        Assert.Equal(new[] { "https://probe.example/path", "https://cloudflare-dns.com/dns-query?name=probe.example&type=CNAME" }, requests);
        using var broken = new NativeTransport(new Handler((_, _) => throw new HttpRequestException("offline")));
        Assert.Equal("offline", broken.Request("https://probe.example", 15).Error);
        Assert.Throws<HttpRequestException>(() => broken.Resolve("probe.example", "TXT"));
    }

    [Fact]
    public void Malformed_encodings_crypto_failures_and_timeouts_still_produce_results()
    {
        using var charset = new NativeTransport(new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([65]) };
            response.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("text/plain; charset=not-a-real-charset");
            return response;
        }));
        var invalid = charset.Request("https://probe.example", 15);
        Assert.Equal(0, invalid.Status);
        Assert.Contains("character set", invalid.Error!, StringComparison.OrdinalIgnoreCase);
        using var compressed = new NativeTransport(new Handler((_, _) => throw new InvalidDataException("bad gzip")));
        Assert.Equal("bad gzip", compressed.Request("https://probe.example", 15).Error);
        using var timeout = new NativeTransport(new Handler((_, _) => throw new TaskCanceledException()));
        Assert.Equal("The request was canceled due to the configured HttpClient.Timeout of 90 seconds elapsing.",
            timeout.Request("https://probe.example", 90).Error);
        using var io = new FakeTransport { CertificateError = new CryptographicException("bad certificate") };
        var (code, results, _) = Probe(io);
        Assert.Equal(1, code);
        Assert.Equal("bad certificate", Detail(Check(results, "tls certificate")));
        Assert.Equal("PASS", Check(results, "dns asuid txt").GetProperty("Status").GetString());
        io.CertificateError = new TimeoutException("connect timed out");
        var (_, timedOut, _) = Probe(io);
        Assert.Equal("connect timed out", Detail(Check(timedOut, "tls certificate")));
        io.CertificateError = null;
        io.DnsError = new InvalidDataException("bad compressed DNS response");
        var (warning, dns, _) = Probe(io);
        Assert.Equal(2, warning);
        Assert.Equal("DNS-over-HTTPS lookup failed: bad compressed DNS response", Detail(Check(dns, "dns")));
    }

    [Fact]
    public void Wide_tables_wrap_details_at_words_like_the_original_offline_fixture()
    {
        var host = new string('h', 71);
        var detail = "asuid.relay.slipgates.com TXT doesn't match the environment's verification id (stale or another environment's); renewal will fail";
        using var output = new StringWriter();
        WriteTable(output, [new("production-slipgates", host, "dns asuid txt", "FAIL", detail)]);
        Assert.Equal("\n" +
            "Target".PadRight(21) + "Host".PadRight(72) + "Check".PadRight(14) + "Status".PadRight(7) + "Detail\n" +
            "------".PadRight(21) + "----".PadRight(72) + "-----".PadRight(14) + "------".PadRight(7) + "------\n" +
            "production-slipgates " + host + " dns asuid txt FAIL   " +
            "asuid.relay.slipgates.com TXT doesn't match the environment's verification id (stale\n" +
            new string(' ', 114) + "or another environment's); renewal will fail\n\n\n",
            output.ToString().ReplaceLineEndings("\n"));
        output.GetStringBuilder().Clear();
        WriteTable(output, [new("production-slipgates", new string('h', 218), "dns asuid txt", "FAIL", detail)]);
        Assert.Equal("\n" + "Target".PadRight(21) + "Host\n" +
            "------".PadRight(21) + "----".PadRight(179) + "\n" +
            "production-slipgates " + new string('h', 179) + "\n" +
            new string(' ', 21) + new string('h', 39) + "\n\n\n", output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Self_registration_exposes_help_and_invalid_options_fail_before_io()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["relay-probe", "--help"], output));
        Assert.Equal(Usage + Environment.NewLine, output.ToString());
        using var io = new FakeTransport();
        foreach (string[] args in new[] { new[] { "--target", "missing" }, ["--url", "relative"], ["--url", "https://example.test", "--target", "old"],
            ["--expect-version", "bad"], ["--expect-version", ""], ["--json", "--json"], ["--target"], ["--unknown"], ["--url", "https://example.test", "--url", "https://other.test"] })
            Assert.Equal(1, Run(args, output, io, () => Now));
        Assert.Empty(io.Requests);
        Assert.Equal(1, Program.Run(["relay-probe", "--target", "missing"], output));
    }

    static (int Code, JsonElement[] Results, string Text) Probe(FakeTransport io, string[]? args = null)
    {
        using var output = new StringWriter();
        var code = Run([.. args ?? [], "--json"], output, io, () => Now);
        var text = output.ToString();
        using var doc = JsonDocument.Parse(text);
        return (code, doc.RootElement.GetProperty("results").EnumerateArray().Select(r => r.Clone()).ToArray(), text);
    }
    static JsonElement Check(JsonElement[] results, string check) => Assert.Single(results, r => r.GetProperty("Check").GetString() == check);
    static string Detail(JsonElement result) => result.GetProperty("Detail").GetString()!;
    static Response Good(string body) => new(200, body, new Dictionary<string, string>(), 7);
    sealed class Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request, cancellationToken));
    }
    sealed class FakeTransport : ITransport
    {
        internal Response Health = Good("{\"ok\":true,\"version\":\"abcdef012345\",\"online\":3}");
        internal Response Ready = Good("");
        internal Response Key = Good("{\"key\":\"" + new string('k', 87) + "\"}");
        internal Certificate Cert = new(Now.AddDays(40), "CN=Example, O=Example", SslProtocols.Tls12, SslPolicyErrors.None);
        internal Exception? CertificateError, DnsError;
        internal string CnameValue = ProductionCname + ".", TxtValue = ProductionAsuid.ToLowerInvariant();
        internal int CorsStatus = 204;
        internal bool CorsMatches = true;
        internal List<(string Url, int Timeout, IReadOnlyDictionary<string, string>? Headers, string Method)> Requests = [];
        internal List<(string Name, string Type)> Lookups = [];
        internal List<Uri> CertificateUris = [];
        public Response Request(string url, int timeout, IReadOnlyDictionary<string, string>? headers = null, string method = "GET")
        {
            Requests.Add((url, timeout, headers, method));
            return url.EndsWith("/healthz", StringComparison.Ordinal) ? Health : url.EndsWith("/readyz", StringComparison.Ordinal) ? Ready :
                url.EndsWith("/v1/push/key", StringComparison.Ordinal) ? Key :
                new(CorsStatus, "", new Dictionary<string, string> { ["access-control-allow-origin"] = CorsMatches ? headers!["Origin"] : "" }, 7);
        }
        public Certificate ReadCertificate(Uri uri)
        {
            CertificateUris.Add(uri);
            if (CertificateError is not null) throw CertificateError;
            return Cert;
        }
        public JsonElement[] Resolve(string name, string type)
        {
            Lookups.Add((name, type));
            if (DnsError is not null) throw DnsError;
            var value = type == "CNAME" ? CnameValue : TxtValue;
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value.Length == 0 ? [] : new[] {
                new { type = 1, data = "192.0.2.1" }, new { type = type == "CNAME" ? 5 : 16, data = type == "TXT" ? $" \"{value}\" " : value } }));
            return doc.RootElement.EnumerateArray().Select(r => r.Clone()).ToArray();
        }
        public void Dispose() { }
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class RelayProbeCommand
{
    internal const string Usage = """
          relay-probe [--target production|production-slipgates|production-names|staging|old|all | --url URL]
                      [--expect-version SHA] [--json]
              Anonymous relay HTTP, CORS, TLS and public DNS checks. Exits 0 for pass,
              1 for failures, 2 for warnings only. Existing callers stay unchanged.
        """;
    internal sealed record Target(string Name, string Url, int Timeout, string? Cname = null, string? Asuid = null);
    internal sealed record Response(int Status, string Body, IReadOnlyDictionary<string, string> Headers, long Ms, string? Error = null)
    {
        public string Header(string name) => Headers.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? "";
    }
    internal sealed record Certificate(DateTimeOffset Expires, string Issuer, SslProtocols Protocol, SslPolicyErrors Errors);
    internal sealed record Result(string Target, string Host, string Check, string Status, string Detail);
    internal interface ITransport : IDisposable
    {
        Response Request(string url, int timeout, IReadOnlyDictionary<string, string>? headers = null, string method = "GET");
        Certificate ReadCertificate(Uri uri);
        JsonElement[] Resolve(string name, string type);
    }
    const string Cname = "agent-bridge-relay.icyflower-4f71155d.westus2.azurecontainerapps.io";
    const string Asuid = "9E5A7D37AE5B378B92399BA82D0EEEF5F4674EE876FF3BF49EB6BB4B53A20E60";
    static readonly Target[] Targets = [
        new("production", "https://relay.bad-duck.com", 15, Cname, Asuid),
        new("production-slipgates", "https://relay.slipgates.com", 15, Cname, Asuid),
        new("staging", "https://agent-bridge-relay-staging.icyflower-4f71155d.westus2.azurecontainerapps.io", 90),
        new("old", "https://agent-bridge-relay.agreeablepebble-329880d4.westus2.azurecontainerapps.io", 30)];
    static readonly (string Check, string Origin)[] Origins = [
        ("cors (pwa origin)", "https://danswett.github.io"), ("cors (app origin)", "https://app.slipgates.com")];
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [QualityCommand("relay-probe", Usage, 13)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, ITransport? transport = null, Func<DateTimeOffset>? clock = null)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        (Target[] selected, string version, bool json) parsed;
        try { parsed = Parse(args); }
        catch (ArgumentException e) { output.WriteLine(e.Message); return 1; }
        var (selected, version, json) = parsed;
        using var owned = transport is null ? new NativeTransport() : null;
        return Probe(selected, version, json, output, transport ?? owned!, clock ?? (() => DateTimeOffset.UtcNow));
    }

    static (Target[], string, bool) Parse(IReadOnlyList<string> args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Count; i++)
        {
            var key = args[i];
            if (key.Equals("--json", StringComparison.OrdinalIgnoreCase) && options.TryAdd("--json", "")) continue;
            if (!(key.Equals("--target", StringComparison.OrdinalIgnoreCase) || key.Equals("--url", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("--expect-version", StringComparison.OrdinalIgnoreCase)) || i + 1 == args.Count ||
                args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(key, args[++i]))
                throw new ArgumentException("relay-probe: invalid options.");
        }
        var version = options.GetValueOrDefault("--expect-version") ?? "";
        if (options.ContainsKey("--expect-version") && !Regex.IsMatch(version, "^[0-9a-f]{7,40}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new ArgumentException("relay-probe: --expect-version needs 7 to 40 hexadecimal characters.");
        Target[] selected;
        if (options.TryGetValue("--url", out var url))
        {
            if (options.ContainsKey("--target") || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new ArgumentException("relay-probe: use --url with an absolute URI, or --target.");
            selected = [new("custom", uri.AbsoluteUri.TrimEnd('/'), 30)];
        }
        else
        {
            var name = options.GetValueOrDefault("--target") ?? "production";
            selected = name.ToLowerInvariant() switch
            {
                "all" => Targets,
                "production-names" => Targets[..2],
                _ => Targets.Where(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray()
            };
            if (selected.Length == 0) throw new ArgumentException("relay-probe: unknown target.");
        }
        return (selected, version, options.ContainsKey("--json"));
    }

    static int Probe(Target[] selected, string version, bool json, TextWriter output, ITransport io, Func<DateTimeOffset> now)
    {
        var results = new List<Result>();
        foreach (var t in selected)
        {
            var uri = new Uri(t.Url);
            void Add(string check, string status, string detail) => results.Add(new(t.Name, uri.Host, check, status, Sanitize(detail)));
            var h = io.Request(t.Url + "/healthz", t.Timeout);
            if (h.Status != 200) Add("healthz", "FAIL", h.Error ?? $"HTTP {h.Status} in {h.Ms} ms");
            else
            {
                JsonElement? body = null;
                try { using var doc = JsonDocument.Parse(h.Body); if (doc.RootElement.ValueKind != JsonValueKind.Null) body = doc.RootElement.Clone(); }
                catch (JsonException) { }
                if (body is null)
                    Add("healthz", "FAIL", $"HTTP 200 but not the expected JSON ({Empty(h.Header("Content-Type"), "no content type")}, {h.Body.Length} chars)");
                else
                {
                    var ok = Property(body.Value, "ok");
                    var online = Property(body.Value, "online");
                    var serving = Text(Property(body.Value, "version"));
                    Add("healthz", IsTrue(ok) ? h.Ms > 1500 && t.Name != "staging" ? "WARN" : "PASS" : "FAIL",
                        IsTrue(ok) ? $"ok in {h.Ms} ms; {(online.HasValue ? Text(online) : "?")} online" : "answered, but ok is not true");
                    var shortVersion = serving.Length >= 7 ? serving[..7] : serving;
                    Add("version", version.Length > 0 && !serving.StartsWith(version, StringComparison.OrdinalIgnoreCase) ? "FAIL" : "PASS",
                        version.Length > 0 && !serving.StartsWith(version, StringComparison.OrdinalIgnoreCase)
                        ? $"serving {Empty(shortVersion, "no version")}, expected {version}"
                        : shortVersion.Length > 0 ? $"serving {shortVersion}" : "no version reported (spike build?)");
                }
            }
            var r = io.Request(t.Url + "/readyz", t.Timeout);
            Add("readyz", r.Status == 200 ? "PASS" : r.Status == 404 ? "WARN" : "FAIL", r.Status switch
            {
                200 => $"ready in {r.Ms} ms",
                503 => "draining (503): a revision is stopping; if it persists, no replica is serving",
                404 => "no /readyz (spike build)",
                _ => r.Error ?? $"HTTP {r.Status}"
            });
            var k = io.Request(t.Url + "/v1/push/key", t.Timeout);
            var length = 0;
            if (k.Status == 200)
            {
                try { using var doc = JsonDocument.Parse(k.Body); length = Text(Property(doc.RootElement, "key")).Length; }
                catch (JsonException) { }
            }
            Add("push key", length == 87 ? "PASS" : "FAIL", length == 87 ? "VAPID public key served (87 chars)" :
                $"HTTP {k.Status}, key length {length}; push subscriptions can't be made");
            foreach (var (check, origin) in Origins)
            {
                var c = io.Request(t.Url + "/v1/auth/device", t.Timeout, new Dictionary<string, string> {
                    ["Origin"] = origin, ["Access-Control-Request-Method"] = "POST", ["Access-Control-Request-Headers"] = "content-type" }, "OPTIONS");
                var allow = c.Header("Access-Control-Allow-Origin");
                var pass = c.Status is 200 or 204 && allow.Equals(origin, StringComparison.OrdinalIgnoreCase);
                Add(check, pass ? "PASS" : "FAIL", pass ? $"preflight allows {origin}" : $"preflight HTTP {c.Status}, allow-origin '{allow}': {origin} can't sign in");
            }
            if (uri.Scheme != "https") Add("tls certificate", "WARN", $"not checked: {uri.Scheme}, not https");
            else
            {
                try
                {
                    var cert = io.ReadCertificate(uri);
                    var days = Math.Floor((cert.Expires - now()).TotalDays);
                    var issuer = Regex.Replace(cert.Issuer.Split(',')[0], "^CN=", "", RegexOptions.IgnoreCase);
                    var detail = $"expires {FormatPacific(cert.Expires)} ({days.ToString(CultureInfo.InvariantCulture)} days), issuer {issuer}, {cert.Protocol}";
                    Add("tls certificate", cert.Errors != SslPolicyErrors.None ? "FAIL" : days < 21 ? "WARN" : "PASS",
                        cert.Errors != SslPolicyErrors.None ? $"{cert.Errors}; {detail}" : days < 21 ? $"renewal overdue? {detail}" : detail);
                }
                catch (Exception e) when (e is IOException or SocketException or AuthenticationException or OperationCanceledException or
                    ArgumentException or CryptographicException or InvalidOperationException or TimeoutException)
                { Add("tls certificate", "FAIL", e.Message); }
            }
            if (t.Cname is not null)
            {
                try
                {
                    var cname = io.Resolve(uri.Host, "CNAME").FirstOrDefault(a => Property(a, "type")?.GetInt32() == 5);
                    var data = Text(Property(cname, "data")).TrimEnd('.');
                    Add("dns cname", data.Equals(t.Cname, StringComparison.OrdinalIgnoreCase) ? "PASS" : "FAIL",
                        cname.ValueKind == JsonValueKind.Undefined ? $"no CNAME for {uri.Host} (proxied, or record removed); certificate renewal will fail" :
                        !data.Equals(t.Cname, StringComparison.OrdinalIgnoreCase) ? $"CNAME to {data}, expected {t.Cname}" : "CNAME to the production app (DNS only)");
                    var txt = io.Resolve("asuid." + uri.Host, "TXT").Where(a => Property(a, "type")?.GetInt32() == 16)
                        .Select(a => Text(Property(a, "data")).Trim('"', ' ')).ToArray();
                    var matches = txt.Contains(t.Asuid, StringComparer.OrdinalIgnoreCase);
                    Add("dns asuid txt", matches ? "PASS" : "FAIL", txt.Length == 0 ? $"asuid.{uri.Host} TXT missing; certificate renewal will fail" :
                        matches ? "matches the environment's verification id" : $"asuid.{uri.Host} TXT doesn't match the environment's verification id (stale or another environment's); renewal will fail");
                }
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or JsonException or
                    InvalidOperationException or FormatException or InvalidDataException or ArgumentException)
                { Add("dns", "WARN", $"DNS-over-HTTPS lookup failed: {e.Message}"); }
            }
        }
        var at = FormatPacific(now());
        if (json) output.WriteLine(JsonSerializer.Serialize(new { at, results }, Json));
        else { output.WriteLine($"Relay probe at {at}"); WriteTable(output, results); }
        return results.Any(r => r.Status == "FAIL") ? 1 : results.Any(r => r.Status == "WARN") ? 2 : 0;
    }

    static string Empty(string value, string fallback) => value.Length == 0 ? fallback : value;
    static JsonElement? Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
        ? value.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => (JsonElement?)p.Value).LastOrDefault() : null;
    static bool IsTrue(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.String => Text(value).Equals("True", StringComparison.OrdinalIgnoreCase),
        JsonValueKind.Number => value.Value.GetDouble() == 1,
        _ => false
    };
    static string Text(JsonElement? value) => value?.ValueKind switch
    {
        null or JsonValueKind.Null => "",
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        JsonValueKind.Array => string.Join(' ', value.Value.EnumerateArray().Select(v => Text(v))),
        _ => value.Value.ToString()
    };
    static string FormatPacific(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, Pacific).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " PT";
    internal static string Sanitize(string detail)
    {
        detail = Regex.Replace(detail, @"\b\d{1,3}(\.\d{1,3}){3}(:\d+)?\b", "<address>");
        detail = Regex.Replace(detail, @"\[?(?<![\w:.])(?:[0-9a-f]{0,4}:){2,7}[0-9a-f]{0,4}(?![\w:])\]?(:\d+)?", "<address>", RegexOptions.IgnoreCase);
        return detail.Length > 200 ? detail[..200] + "\u2026" : detail;
    }
    internal static void WriteTable(TextWriter output, IReadOnlyList<Result> results)
    {
        string[] names = ["Target", "Host", "Check", "Status", "Detail"];
        var rows = results.Select(r => new[] { r.Target, r.Host, r.Check, r.Status, r.Detail }).ToArray();
        var widths = names.Select((n, i) => Math.Max(n.Length, rows.Max(r => r[i].Length))).ToArray();
        var columns = names.Length;
        while (columns > 1 && widths.Take(columns - 1).Sum() + columns - 1 >= 200) columns--;
        widths[columns - 1] = Math.Min(widths[columns - 1], 200 - widths.Take(columns - 1).Sum() - columns + 1);
        names = names[..columns];
        widths = widths[..columns];
        output.WriteLine();
        WriteRow(names);
        var separator = string.Join(' ', names.Select((n, i) => new string('-', Math.Min(n.Length, widths[i])).PadRight(widths[i])));
        output.WriteLine(columns < 5 ? separator : separator.TrimEnd());
        foreach (var row in rows) WriteRow(row);
        output.WriteLine();
        output.WriteLine();
        void WriteRow(string[] row)
        {
            var cells = row.Take(columns).Select((cell, i) => Wrap(cell, widths[i]).ToArray()).ToArray();
            for (var line = 0; line < cells.Max(c => c.Length); line++)
                output.WriteLine(string.Join(' ', cells.Select((cell, i) => (line < cell.Length ? cell[line] : "").PadRight(widths[i]))).TrimEnd());
        }
    }
    static IEnumerable<string> Wrap(string text, int width)
    {
        foreach (var part in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var rest = part;
            while (rest.Length > width)
            {
                var end = rest.LastIndexOf(' ', width, width + 1);
                if (end <= 0) end = width;
                yield return rest[..end];
                rest = rest[end..].TrimStart(' ');
            }
            yield return rest;
        }
    }

    internal sealed class NativeTransport : ITransport
    {
        readonly HttpClient client;
        internal NativeTransport(HttpMessageHandler? handler = null) => client = new(handler ?? new SocketsHttpHandler {
            AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All }) { Timeout = Timeout.InfiniteTimeSpan };
        public Response Request(string url, int timeout, IReadOnlyDictionary<string, string>? headers = null, string method = "GET")
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), url);
                request.Headers.UserAgent.ParseAdd("agent-bridge-ops-probe");
                if (headers is not null) foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
                using var response = client.SendAsync(request, cancel.Token).GetAwaiter().GetResult();
                var body = response.Content.ReadAsStringAsync(cancel.Token).GetAwaiter().GetResult();
                var all = response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key, h => h.Value.FirstOrDefault() ?? "", StringComparer.OrdinalIgnoreCase);
                return new((int)response.StatusCode, body, all, sw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException)
            { return new(0, "", new Dictionary<string, string>(), sw.ElapsedMilliseconds, $"The request was canceled due to the configured HttpClient.Timeout of {timeout} seconds elapsing."); }
            catch (Exception e) when (e is HttpRequestException or IOException or NotSupportedException or InvalidOperationException or InvalidDataException or ArgumentException)
            { return new(0, "", new Dictionary<string, string>(), sw.ElapsedMilliseconds, e.Message); }
        }
        public Certificate ReadCertificate(Uri uri)
        {
            using var tcp = new TcpClient();
            try
            {
                using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                tcp.ConnectAsync(uri.Host, uri.Port, connect.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { throw new TimeoutException("connect timed out"); }
            tcp.ReceiveTimeout = tcp.SendTimeout = 10000;
            var errors = SslPolicyErrors.None;
            using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, e) => { errors = e; return true; });
            using var handshake = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.Host }, handshake.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { throw new TimeoutException("TLS handshake timed out"); }
            using var cert = new X509Certificate2(ssl.RemoteCertificate!);
            return new(new DateTimeOffset(cert.NotAfter.ToUniversalTime()), cert.Issuer, ssl.SslProtocol, errors);
        }
        public JsonElement[] Resolve(string name, string type)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://cloudflare-dns.com/dns-query?name={name}&type={type}");
            request.Headers.Accept.ParseAdd("application/dns-json");
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = client.SendAsync(request, cancel.Token).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(response.Content.ReadAsStringAsync(cancel.Token).GetAwaiter().GetResult());
            return Property(doc.RootElement, "Answer") is { } answer ? answer.EnumerateArray().Select(a => a.Clone()).ToArray() : [];
        }
        public void Dispose() => client.Dispose();
    }
}

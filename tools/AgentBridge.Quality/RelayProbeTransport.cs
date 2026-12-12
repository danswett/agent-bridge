using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace AgentBridge.Quality;

sealed record RelayProbeHttp(int Status, string Body, IReadOnlyDictionary<string, string> Headers, long Ms, string? Error = null)
{
    internal string? Header(string name) => Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
}
sealed record RelayProbeCertificate(DateTimeOffset Expires, string Issuer, string Protocol, SslPolicyErrors Errors);
sealed record RelayProbeAnswer(int Type, string Data);
interface IRelayProbeTransport
{
    RelayProbeHttp Request(Uri uri, int timeout, string method = "GET", IReadOnlyDictionary<string, string>? headers = null);
    RelayProbeCertificate Certificate(Uri uri);
    IReadOnlyList<RelayProbeAnswer> Resolve(string name, string type);
}

sealed class RelayProbeTransport : IRelayProbeTransport, IDisposable
{
    readonly HttpClient http;
    readonly HttpClient dns;
    internal RelayProbeTransport(HttpMessageHandler? handler = null, HttpMessageHandler? dnsHandler = null)
    {
        http = new(handler ?? Handler(false)) { Timeout = Timeout.InfiniteTimeSpan };
        dns = new(dnsHandler ?? Handler(true)) { Timeout = Timeout.InfiniteTimeSpan };
    }
    internal static HttpClientHandler Handler(bool redirects) => new()
    { AllowAutoRedirect = redirects, UseCookies = false, AutomaticDecompression = DecompressionMethods.All };
    internal static bool IsNetworkError(Exception e) => e is HttpRequestException or IOException or SocketException
        or AuthenticationException or OperationCanceledException or TimeoutException or NotSupportedException;
    public RelayProbeHttp Request(Uri uri, int timeout, string method = "GET", IReadOnlyDictionary<string, string>? headers = null)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            request.Headers.UserAgent.ParseAdd("agent-bridge-ops-probe");
            if (headers is not null)
                foreach (var (name, value) in headers) request.Headers.Add(name, value);
            using var response = http.SendAsync(request, cancel.Token).GetAwaiter().GetResult();
            if ((int)response.StatusCode is 300 or 301 or 302 or 303 or 307 or 308 && response.Headers.Location is not null)
                return new((int)response.StatusCode, "", new Dictionary<string, string>(), watch.ElapsedMilliseconds, $"HTTP {(int)response.StatusCode}: redirect refused.");
            var body = response.Content.ReadAsStringAsync(cancel.Token).GetAwaiter().GetResult();
            var fields = response.Headers.Concat(response.Content.Headers)
                .ToDictionary(h => h.Key, h => h.Key.Equals("Access-Control-Allow-Headers", StringComparison.OrdinalIgnoreCase)
                    ? string.Join(", ", h.Value) : h.Value.FirstOrDefault() ?? "", StringComparer.OrdinalIgnoreCase);
            return new((int)response.StatusCode, body, fields, watch.ElapsedMilliseconds);
        }
        catch (Exception e) when (IsNetworkError(e) || e is InvalidOperationException) { return new(0, "", new Dictionary<string, string>(), watch.ElapsedMilliseconds, e.Message); }
    }
    public RelayProbeCertificate Certificate(Uri uri)
    {
        using var tcp = new TcpClient();
        using (var connect = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            tcp.ConnectAsync(uri.Host, uri.Port, connect.Token).GetAwaiter().GetResult();
        tcp.ReceiveTimeout = tcp.SendTimeout = 10000;
        var errors = SslPolicyErrors.None;
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, e) => { errors = e; return true; });
        using var handshake = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.Host }, handshake.Token).GetAwaiter().GetResult();
        return Describe(ssl.RemoteCertificate!, ssl.SslProtocol, errors);
    }
    internal static RelayProbeCertificate Describe(X509Certificate certificate, SslProtocols protocol, SslPolicyErrors errors)
    {
        using var cert = new X509Certificate2(certificate);
        return new(cert.NotAfter.ToUniversalTime(), cert.Issuer, protocol.ToString(), errors);
    }
    public IReadOnlyList<RelayProbeAnswer> Resolve(string name, string type)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://cloudflare-dns.com/dns-query?name={Uri.EscapeDataString(name)}&type={Uri.EscapeDataString(type)}");
        request.Headers.Accept.ParseAdd("application/dns-json");
        using var response = dns.SendAsync(request, cancel.Token).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(response.Content.ReadAsStringAsync(cancel.Token).GetAwaiter().GetResult());
        var answers = RelayProbeCommand.Property(body.RootElement, "Answer");
        var records = answers.ValueKind == JsonValueKind.Array ? answers.EnumerateArray().ToArray()
            : answers.ValueKind == JsonValueKind.Object ? [answers] : [];
        return records.Select(a => new RelayProbeAnswer(int.TryParse(RelayProbeCommand.Text(RelayProbeCommand.Property(a, "type")),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0,
            RelayProbeCommand.Text(RelayProbeCommand.Property(a, "data")))).ToArray();
    }
    public void Dispose() { http.Dispose(); dns.Dispose(); }
}

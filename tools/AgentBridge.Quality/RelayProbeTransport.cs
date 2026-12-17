using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace AgentBridge.Quality;

sealed record RelayProbeHttp(int Status, string Body, IReadOnlyDictionary<string, string> Headers, long Ms, string? Error = null)
{
    internal string? Header(string name) => Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
}
interface IRelayProbeTransport
{
    RelayProbeHttp Request(Uri uri, int timeout, string method = "GET", IReadOnlyDictionary<string, string>? headers = null);
}

sealed class RelayProbeTransport : IRelayProbeTransport, IDisposable
{
    readonly HttpClient http;
    internal RelayProbeTransport(HttpMessageHandler? handler = null)
    {
        http = new(handler ?? Handler(false)) { Timeout = Timeout.InfiniteTimeSpan };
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
                return new(0, "", new Dictionary<string, string>(), watch.ElapsedMilliseconds, new InvalidOperationException().Message);
            var body = response.Content.ReadAsStringAsync(cancel.Token).GetAwaiter().GetResult();
            var fields = response.Headers.Concat(response.Content.Headers)
                .ToDictionary(h => h.Key, h => h.Value.FirstOrDefault() ?? "", StringComparer.OrdinalIgnoreCase);
            return new((int)response.StatusCode, body, fields, watch.ElapsedMilliseconds);
        }
        catch (Exception e) when (IsNetworkError(e) || e is InvalidOperationException) { return new(0, "", new Dictionary<string, string>(), watch.ElapsedMilliseconds, e.Message); }
    }
    public void Dispose() { http.Dispose(); }
}

using System.Net;
using System.Text;

namespace AgentBridge.Quality.Tests;

public sealed class SmokeAppDomainTests
{
    static readonly string[] Names =
    [
        "the relay accepts this origin (CORS preflight)", "the app loads at the root",
        "the manifest is JSON, scoped to the root", "the service worker is JavaScript",
        "the spikes stay under /s2/ and /s4/", "/app/ sends on to the root, keeping the deep link"
    ];

    [Fact]
    public void The_registered_command_parses_its_own_options_before_any_network_request()
    {
        using var output = new StringWriter();
        Assert.Throws<UriFormatException>(() => Program.Run(
            ["smoke-app-domain", "--origin", "invalid", "--relay", "https://relay.example", "--relay-only"], output));
    }

    [Theory]
    [InlineData("--origin")]
    [InlineData("--relay")]
    [InlineData("--origin", "--relay-only")]
    [InlineData("--unknown")]
    public void Invalid_command_options_are_rejected(params string[] args) =>
        Assert.Throws<ArgumentException>(() => SmokeAppDomain.ParseOptions(args));

    [Fact]
    public async Task The_default_probe_preserves_every_check_output_and_request_in_order()
    {
        using var handler = new Pages();
        var (exit, lines) = await Run(handler);
        Assert.Equal(0, exit);
        Assert.Equal(Names.Select(n => $"ok    {n}").Append("All checks passed."), lines);
        Assert.Equal(new[]
        {
            "OPTIONS https://relay.slipgates.com/v1/push/key", "GET https://app.slipgates.com/",
            "GET https://app.slipgates.com/manifest.webmanifest", "GET https://app.slipgates.com/sw.js",
            "GET https://app.slipgates.com/s2/", "GET https://app.slipgates.com/s4/",
            "GET https://app.slipgates.com/app/", "GET https://app.slipgates.com/app/redirect.js"
        }, handler.Requests);
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 1)]
    public async Task A_custom_path_uses_its_authority_for_CORS_and_relay_only_skips_all_pages(bool relayOnly, int count)
    {
        using var handler = new Pages();
        string[] args = ["--origin", "https://old.example/site/app///", "--relay", "https://relay.example"];
        var (exit, lines) = await Run(handler, relayOnly ? [.. args, "--relay-only"] : args);
        Assert.Equal(0, exit);
        Assert.Equal(count + 1, lines.Length);
        Assert.Equal("OPTIONS https://relay.example/v1/push/key", handler.Requests[0]);
        Assert.Equal("https://old.example", handler.Origin);
        Assert.Equal(relayOnly ? 1 : 4, handler.Requests.Count);
        if (!relayOnly) Assert.Equal("GET https://old.example/site/app/", handler.Requests[1]);
    }

    [Theory]
    [InlineData("OPTIONS", 200, "", "", "Access-Control-Allow-Origin is ''", 0)]
    [InlineData("/", 302, "", "", "status 302", 1)]
    [InlineData("/", 200, "manifest", "", "no Content-Security-Policy in the page", 1)]
    [InlineData("/", 200, "Content-Security-Policy", "", "no manifest link", 1)]
    [InlineData("/manifest.webmanifest", 404, "", "", "status 404", 2)]
    [InlineData("/manifest.webmanifest", 200, "{}", "text/plain", "content type text/plain", 2)]
    [InlineData("/manifest.webmanifest", 200, "{}", "application/json", "scope , start_url ", 2)]
    [InlineData("/manifest.webmanifest", 200, "{\"scope\":\"/\",\"start_url\":\"./\"}", "application/json", "scope /, start_url ./", 2)]
    [InlineData("/manifest.webmanifest", 200, "{\"scope\":\"./\",\"start_url\":\"/\"}", "application/json", "scope ./, start_url /", 2)]
    [InlineData("/sw.js", 404, "", "", "status 404", 3)]
    [InlineData("/sw.js", 200, "", "text/plain", "content type text/plain", 3)]
    [InlineData("/s2/", 404, "", "", "/s2/ status 404", 4)]
    [InlineData("/s4/", 404, "", "", "/s4/ status 404", 4)]
    [InlineData("/app/", 404, "", "", "status 404", 5)]
    [InlineData("/app/redirect.js", 200, "", "", "no redirect script", 5)]
    public async Task Each_original_failure_is_reported_without_abandoning_later_checks(
        string path, int status, string body, string type, string error, int check)
    {
        using var handler = new Pages(r => (path == "OPTIONS" ? r.Method == HttpMethod.Options : r.RequestUri!.AbsolutePath == path)
            ? Response(status, body, type) : null);
        var (exit, lines) = await Run(handler);
        Assert.Equal(1, exit);
        Assert.Equal($"FAIL  {Names[check]} - {error}", lines[check]);
        Assert.Equal("1 check(s) failed.", lines[^1]);
        Assert.Equal(7, lines.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Malformed_JSON_and_network_failures_are_counted_and_remaining_checks_still_run(bool network)
    {
        using var handler = new Pages(r => r.RequestUri!.AbsolutePath == "/manifest.webmanifest"
            ? network ? throw new HttpRequestException("offline") : Response(200, "{", "application/json") : null);
        var (exit, lines) = await Run(handler);
        Assert.Equal(1, exit);
        Assert.StartsWith($"FAIL  {Names[2]} - ", lines[2]);
        Assert.Equal($"ok    {Names[5]}", lines[5]);
        Assert.Equal("1 check(s) failed.", lines[^1]);
    }

    [Fact]
    public async Task Multiple_failures_are_summed_and_relay_errors_do_not_skip_the_app()
    {
        using var handler = new Pages(_ => Response(503, "", ""));
        var (exit, lines) = await Run(handler);
        Assert.Equal(1, exit);
        Assert.Equal(6, lines.Count(l => l.StartsWith("FAIL  ", StringComparison.Ordinal)));
        Assert.Equal("6 check(s) failed.", lines[^1]);
    }

    [Fact]
    public async Task Case_insensitive_content_and_manifest_fields_keep_the_PowerShell_contract()
    {
        using var handler = new Pages(r => r.RequestUri!.AbsolutePath == "/manifest.webmanifest"
            ? Response(200, """{"SCOPE":"./","START_URL":"./"}""", "application/JSON") : null);
        Assert.Equal(0, (await Run(handler)).Exit);
        using var help = new StringWriter();
        Assert.Equal(0, Program.Run(["--help"], help));
        Assert.Contains("smoke-app-domain [--origin URL] [--relay URL] [--relay-only]", help.ToString());
    }

    static async Task<(int Exit, string[] Lines)> Run(Pages handler, params string[] args)
    {
        using var client = new HttpClient(handler, disposeHandler: false);
        using var output = new StringWriter();
        var exit = await SmokeAppDomain.RunAsync(SmokeAppDomain.ParseOptions(args), output, client, client);
        return (exit, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    static HttpResponseMessage Response(int status, string body, string type)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8) };
        response.Content.Headers.Remove("Content-Type");
        if (type.Length > 0) response.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        return response;
    }

    sealed class Pages(Func<HttpRequestMessage, HttpResponseMessage?>? change = null) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string? Origin { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri}");
            if (request.Method == HttpMethod.Options)
            {
                Origin = Assert.Single(request.Headers.GetValues("Origin"));
                Assert.Equal("GET", Assert.Single(request.Headers.GetValues("Access-Control-Request-Method")));
            }
            var response = change?.Invoke(request);
            if (response is not null) return Task.FromResult(response);
            response = request.RequestUri!.AbsolutePath switch
            {
                var p when p.EndsWith("/manifest.webmanifest", StringComparison.Ordinal) => Response(200, """{"scope":"./","start_url":"./?demo=1"}""", "application/manifest+json"),
                var p when p.EndsWith("/sw.js", StringComparison.Ordinal) => Response(200, "", "application/javascript"),
                var p when p.EndsWith("/redirect.js", StringComparison.Ordinal) => Response(200, "location.replace('/')", ""),
                _ => Response(200, "Content-Security-Policy manifest", "text/html")
            };
            if (request.Method == HttpMethod.Options) response.Headers.Add("Access-Control-Allow-Origin", Origin);
            return Task.FromResult(response);
        }
    }
}

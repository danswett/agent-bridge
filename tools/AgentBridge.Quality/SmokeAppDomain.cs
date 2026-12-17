using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class SmokeAppDomain
{
    const string Usage = """
          smoke-app-domain [--origin URL] [--relay URL] [--relay-only]
              Read-only PWA domain checks: CORS, page, manifest, worker, spikes and redirect.

        """;

    [QualityCommand("smoke-app-domain", Usage, 0)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(ParseOptions(args), output);

    internal static Dictionary<string, string> ParseOptions(IReadOnlyList<string> args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--relay-only") options["relay-only"] = "";
            else if (arg is "--origin" or "--relay")
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"{arg} needs a value.");
                var name = arg[2..];
                var value = args[++i];
                options[name] = options.TryGetValue(name, out var existing) && existing.Length > 0 ? existing + "," + value : value;
            }
            else throw new ArgumentException($"Unexpected argument '{arg}'.");
        }
        return options;
    }

    public static int Run(Dictionary<string, string> options, TextWriter output)
    {
        using var pages = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var relay = new HttpClient();
        return RunAsync(options, output, pages, relay).GetAwaiter().GetResult();
    }

    internal static async Task<int> RunAsync(Dictionary<string, string> options, TextWriter output, HttpClient pages, HttpClient relay)
    {
        var origin = options.GetValueOrDefault("origin", "https://app.slipgates.com").TrimEnd('/');
        var site = new Uri(origin, UriKind.Absolute).GetLeftPart(UriPartial.Authority);
        var relayUrl = options.GetValueOrDefault("relay", "https://relay.slipgates.com");
        var failures = 0;
        async Task Check(string name, Func<Task> test)
        {
            try
            {
                await test();
                output.WriteLine($"ok    {name}");
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or IOException or ArgumentException or FormatException or NotSupportedException)
            {
                failures++;
                output.WriteLine($"FAIL  {name} - {e.Message}");
            }
        }
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
        static bool Match(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static string Header(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values) ? string.Join(" ", values) : "";
        static void Status(HttpResponseMessage response, string prefix = "") =>
            Require((int)response.StatusCode == 200, $"{prefix}status {(int)response.StatusCode}");
        static string Property(JsonElement json, string name) =>
            json.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value.ToString();

        await Check("the relay accepts this origin (CORS preflight)", async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, $"{relayUrl}/v1/push/key");
            request.Headers.Add("Origin", site);
            request.Headers.Add("Access-Control-Request-Method", "GET");
            using var response = await relay.SendAsync(request);
            var allowed = Header(response, "Access-Control-Allow-Origin");
            Require(allowed.Equals(site, StringComparison.OrdinalIgnoreCase), $"Access-Control-Allow-Origin is '{allowed}'");
        });
        if (!options.ContainsKey("relay-only"))
        {
            await Check("the app loads at the root", async () =>
            {
                using var response = await pages.GetAsync($"{origin}/");
                Status(response);
                var text = await response.Content.ReadAsStringAsync();
                Require(Match(text, "Content-Security-Policy"), "no Content-Security-Policy in the page");
                Require(Match(text, "manifest"), "no manifest link");
            });
            await Check("the manifest is JSON, scoped to the root", async () =>
            {
                using var response = await pages.GetAsync($"{origin}/manifest.webmanifest");
                Status(response);
                var type = Header(response, "Content-Type");
                Require(Match(type, "json"), $"content type {type}");
                using var manifest = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var scope = Property(manifest.RootElement, "scope");
                var start = Property(manifest.RootElement, "start_url");
                Require(scope.Equals("./", StringComparison.OrdinalIgnoreCase) && Match(start, @"^\./"), $"scope {scope}, start_url {start}");
            });
            await Check("the service worker is JavaScript", async () =>
            {
                using var response = await pages.GetAsync($"{origin}/sw.js");
                Status(response);
                var type = Header(response, "Content-Type");
                Require(Match(type, "javascript"), $"content type {type}");
            });
            if (site.Equals("https://app.slipgates.com", StringComparison.OrdinalIgnoreCase))
            {
                await Check("the spikes stay under /s2/ and /s4/", async () =>
                {
                    foreach (var path in new[] { "s2", "s4" })
                    {
                        using var response = await pages.GetAsync($"{site}/{path}/");
                        Status(response, $"/{path}/ ");
                    }
                });
                await Check("/app/ sends on to the root, keeping the deep link", async () =>
                {
                    using var response = await pages.GetAsync($"{site}/app/");
                    Status(response);
                    using var script = await pages.GetAsync($"{site}/app/redirect.js");
                    Require(Match(await script.Content.ReadAsStringAsync(), @"location\.replace"), "no redirect script");
                });
            }
        }
        output.WriteLine(failures > 0 ? $"{failures} check(s) failed." : "All checks passed.");
        return failures > 0 ? 1 : 0;
    }
}

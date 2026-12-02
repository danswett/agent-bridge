using System.Globalization;
using System.Net.Security;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class RelayProbeCommand
{
    const string Usage = """
          relay-probe [--target production|production-slipgates|production-names|staging|old|all | --url URL]
                      [--expect-version SHA] [--json]
              Anonymous relay health, readiness, version, push key, CORS, TLS and public DNS.
              Exits 0 for pass, 1 for failures, 2 for warnings only.
        """;
    internal const string Cname = "agent-bridge-relay.icyflower-4f71155d.westus2.azurecontainerapps.io";
    internal const string Asuid = "9E5A7D37AE5B378B92399BA82D0EEEF5F4674EE876FF3BF49EB6BB4B53A20E60";
    static readonly (string Name, string Origin)[] Origins =
        [("cors (pwa origin)", "https://danswett.github.io"), ("cors (app origin)", "https://app.slipgates.com")];
    internal sealed record Target(string Name, string Url, int Timeout, bool Dns = false);
    internal sealed record Result(string Target, string Host, string Check, string Status, string Detail);
    static readonly Target[] Targets =
    [
        new("production", "https://relay.bad-duck.com", 15, true),
        new("production-slipgates", "https://relay.slipgates.com", 15, true),
        new("staging", "https://agent-bridge-relay-staging.icyflower-4f71155d.westus2.azurecontainerapps.io", 90),
        new("old", "https://agent-bridge-relay.agreeablepebble-329880d4.westus2.azurecontainerapps.io", 30)
    ];

    [QualityCommand("relay-probe", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        var options = Parse(args);
        if (options.ContainsKey("--help")) { output.WriteLine(Usage); return 0; }
        using var transport = new RelayProbeTransport();
        return Execute(options, output, transport, () => DateTimeOffset.UtcNow);
    }

    internal static Dictionary<string, string> Parse(IReadOnlyList<string> args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        if (args.Count == 1 && args[0] is "--help" or "-h") { options.Add("--help", ""); return options; }
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is not ("--target" or "--url" or "--expect-version" or "--json")
                || options.ContainsKey(name))
                throw new ArgumentException("relay-probe: invalid or duplicate option.");
            if (name == "--json") { options.Add(name, ""); continue; }
            if (++i == args.Count || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"relay-probe: {name} needs a value.");
            options.Add(name, args[i]);
        }
        if (options.ContainsKey("--url") && options.ContainsKey("--target")
            || options.TryGetValue("--url", out var url) && !Uri.TryCreate(url, UriKind.Absolute, out _)
            || options.TryGetValue("--target", out var target) && !Targets.Any(t => t.Name.Equals(target, StringComparison.OrdinalIgnoreCase)) && target.ToLowerInvariant() is not ("all" or "production-names")
            || options.TryGetValue("--expect-version", out var version) && !Regex.IsMatch(version, @"\A[0-9a-f]{7,40}\z", RegexOptions.IgnoreCase))
            throw new ArgumentException("relay-probe: invalid target, URL or expected version.");
        return options;
    }

    internal static int Execute(Dictionary<string, string> options, TextWriter output, IRelayProbeTransport transport, Func<DateTimeOffset> now)
    {
        var selected = options.TryGetValue("--url", out var url)
            ? [new Target("custom", new Uri(url).AbsoluteUri.TrimEnd('/'), 30)]
            : options.GetValueOrDefault("--target", "production").ToLowerInvariant() switch
            {
                "all" => Targets,
                "production-names" => Targets[..2],
                var name => Targets.Where(t => t.Name == name).Select(t => t with { Name = options.GetValueOrDefault("--target", name) }).ToArray()
            };
        var results = new List<Result>();
        foreach (var target in selected)
        {
            var uri = new Uri(target.Url);
            void Add(string check, string status, string detail) =>
                results.Add(new(target.Name, Redact(uri.Host), check, status, Redact(detail)));
            var h = transport.Request(new(target.Url + "/healthz"), target.Timeout);
            if (h.Status != 200) Add("healthz", "FAIL", h.Error ?? $"HTTP {h.Status} in {h.Ms} ms");
            else
            {
                using var body = ParseJson(h.Body);
                var root = body is null ? default : Unroll(body.RootElement);
                if (root.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    Add("healthz", "FAIL", $"HTTP 200 but not the expected JSON ({h.Header("Content-Type") ?? "no content type"}, {h.Body.Length} chars)");
                else
                {
                    var ok = Property(root, "ok");
                    var healthy = Text(ok).Equals("true", StringComparison.OrdinalIgnoreCase)
                        || ok.ValueKind == JsonValueKind.Number && ok.TryGetDouble(out var number) && number == 1;
                    var online = Property(root, "online");
                    Add("healthz", healthy
                        ? h.Ms > 1500 && !target.Name.Equals("staging", StringComparison.OrdinalIgnoreCase) ? "WARN" : "PASS" : "FAIL",
                        healthy
                        ? $"ok in {h.Ms} ms; {(online.ValueKind == JsonValueKind.Undefined ? "?" : Text(online))} online" : "answered, but ok is not true");
                    var version = Text(Property(root, "version"));
                    var shortVersion = version[..Math.Min(7, version.Length)];
                    var expected = options.GetValueOrDefault("--expect-version");
                    Add("version", expected is not null && !version.StartsWith(expected, StringComparison.OrdinalIgnoreCase) ? "FAIL" : "PASS",
                        expected is not null && !version.StartsWith(expected, StringComparison.OrdinalIgnoreCase)
                        ? $"serving {(shortVersion.Length == 0 ? "no version" : shortVersion)}, expected {expected}"
                        : shortVersion.Length == 0 ? "no version reported (spike build?)" : $"serving {shortVersion}");
                }
            }
            var ready = transport.Request(new(target.Url + "/readyz"), target.Timeout);
            Add("readyz", ready.Status == 200 ? "PASS" : ready.Status == 404 ? "WARN" : "FAIL", ready.Status switch
            {
                200 => $"ready in {ready.Ms} ms",
                503 => "draining (503): a revision is stopping; if it persists, no replica is serving",
                404 => "no /readyz (spike build)",
                _ => ready.Error ?? $"HTTP {ready.Status}"
            });
            var key = transport.Request(new(target.Url + "/v1/push/key"), target.Timeout);
            using var keyBody = key.Status == 200 ? ParseJson(key.Body) : null;
            var length = keyBody is null ? 0 : Text(Property(Unroll(keyBody.RootElement), "key")).Length;
            Add("push key", length == 87 ? "PASS" : "FAIL", length == 87
                ? "VAPID public key served (87 chars)" : $"HTTP {key.Status}, key length {length}; push subscriptions can't be made");
            foreach (var (check, origin) in Origins)
            {
                var cors = transport.Request(new(target.Url + "/v1/auth/device"), target.Timeout, "OPTIONS",
                    new Dictionary<string, string> { ["Origin"] = origin, ["Access-Control-Request-Method"] = "POST", ["Access-Control-Request-Headers"] = "content-type" });
                var allow = cors.Header("Access-Control-Allow-Origin");
                var allowsContentType = cors.Header("Access-Control-Allow-Headers")?.Split(',', StringSplitOptions.TrimEntries)
                    .Any(header => header == "*" || header.Equals("content-type", StringComparison.OrdinalIgnoreCase)) == true;
                var pass = cors.Status is 200 or 204 && string.Equals(allow, origin, StringComparison.OrdinalIgnoreCase) && allowsContentType;
                Add(check, pass ? "PASS" : "FAIL", pass ? $"preflight allows {origin}"
                    : $"preflight HTTP {cors.Status}, allow-origin '{allow}', content-type allowed: {allowsContentType}: {origin} can't sign in");
            }
            if (uri.Scheme != "https") Add("tls certificate", "WARN", $"not checked: {uri.Scheme}, not https");
            else
            {
                try
                {
                    var cert = transport.Certificate(uri);
                    var days = Math.Floor((cert.Expires - now()).TotalDays);
                    var issuer = Regex.Replace(cert.Issuer.Split(',')[0], "^CN=", "", RegexOptions.IgnoreCase);
                    var detail = $"expires {Pacific(cert.Expires)} ({days.ToString(CultureInfo.InvariantCulture)} days), issuer {issuer}, {cert.Protocol}";
                    Add("tls certificate", cert.Errors != SslPolicyErrors.None ? "FAIL" : days < 21 ? "WARN" : "PASS",
                        cert.Errors != SslPolicyErrors.None ? $"{cert.Errors}; {detail}" : days < 21 ? $"renewal overdue? {detail}" : detail);
                }
                catch (Exception e) when (RelayProbeTransport.IsNetworkError(e)) { Add("tls certificate", "FAIL", e.Message); }
            }
            if (!target.Dns) continue;
            try
            {
                var cname = transport.Resolve(uri.Host, "CNAME").FirstOrDefault(a => a.Type == 5);
                Add("dns cname", cname is not null && cname.Data.TrimEnd('.').Equals(Cname, StringComparison.OrdinalIgnoreCase) ? "PASS" : "FAIL",
                    cname is null ? $"no CNAME for {uri.Host} (proxied, or record removed); certificate renewal will fail"
                    : !cname.Data.TrimEnd('.').Equals(Cname, StringComparison.OrdinalIgnoreCase) ? $"CNAME to {cname.Data.TrimEnd('.')}, expected {Cname}"
                    : "CNAME to the production app (DNS only)");
                var txt = transport.Resolve("asuid." + uri.Host, "TXT").Where(a => a.Type == 16).Select(a => a.Data.Trim('"', ' ')).ToArray();
                var matches = txt.Contains(Asuid, StringComparer.OrdinalIgnoreCase);
                Add("dns asuid txt", matches ? "PASS" : "FAIL", txt.Length == 0
                    ? $"asuid.{uri.Host} TXT missing; certificate renewal will fail"
                    : matches ? "matches the environment's verification id"
                    : $"asuid.{uri.Host} TXT doesn't match the environment's verification id (stale or another environment's); renewal will fail");
            }
            catch (Exception e) when (RelayProbeTransport.IsNetworkError(e) || e is JsonException or InvalidOperationException or FormatException)
            { Add("dns", "WARN", $"DNS-over-HTTPS lookup failed: {e.Message}"); }
        }
        var at = Pacific(now());
        if (options.ContainsKey("--json"))
            output.WriteLine(JsonSerializer.Serialize(new { at, results }, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        else
        {
            output.WriteLine($"Relay probe at {at}");
            WriteTable(results, output);
        }
        return results.Any(r => r.Status == "FAIL") ? 1 : results.Any(r => r.Status == "WARN") ? 2 : 0;
    }

    internal static string Pacific(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time,
        TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Pacific Standard Time" : "America/Los_Angeles"))
        .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " PT";
    internal static string Redact(string detail)
    {
        detail = Regex.Replace(detail, @"\b\d{1,3}(\.\d{1,3}){3}(:\d+)?\b", "<address>");
        detail = Regex.Replace(detail, @"\[?(?<![\w:.])(?:[0-9a-f]{0,4}:){2,7}[0-9a-f]{0,4}(?![\w:])\]?(:\d+)?", "<address>", RegexOptions.IgnoreCase);
        return detail.Length > 200 ? detail[..200] + "\u2026" : detail;
    }
    internal static JsonDocument? ParseJson(string text)
    {
        try { return JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 1024 }); }
        catch (JsonException) { return null; }
    }
    internal static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
        ? value.EnumerateObject().LastOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value : default;
    static JsonElement Unroll(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? value.GetArrayLength() == 0 ? default : value.GetArrayLength() == 1 ? value[0] : value : value;
    internal static string Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.TryGetInt64(out var integer) ? integer.ToString(CultureInfo.InvariantCulture) : value.GetDouble().ToString(CultureInfo.InvariantCulture),
        JsonValueKind.Array => string.Join(" ", value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Object ? "" : Text(v))),
        JsonValueKind.Object => "@{" + string.Join("; ", value.EnumerateObject().Select(p => p.Name + "=" + Text(p.Value))) + "}",
        _ => value.ToString()
    };
    internal static void WriteTable(IReadOnlyList<Result> results, TextWriter output)
    {
        string[] names = ["Target", "Host", "Check", "Status", "Detail"];
        var rows = results.Select(r => new[] { r.Target, r.Host, r.Check, r.Status, r.Detail }).ToArray();
        var widths = names.Select((n, i) => Math.Max(n.Length, rows.Select(r => r[i].Length).DefaultIfEmpty().Max())).ToArray();
        for (var i = widths.Length - 1; widths.Sum() + 4 > 200 && i >= 0; i--)
            widths[i] = Math.Max(names[i].Length, widths[i] - (widths.Sum() + 4 - 200));
        output.WriteLine();
        void Line(string[] cells) => output.WriteLine(string.Join(" ", cells.Select((c, i) => c.PadRight(widths[i]))).TrimEnd());
        Line(names);
        Line(names.Select(n => new string('-', n.Length)).ToArray());
        foreach (var row in rows)
        {
            var cells = row.Select((cell, i) => Wrap(cell, widths[i]).ToArray()).ToArray();
            for (var line = 0; line < cells.Max(c => c.Length); line++)
                Line(cells.Select(c => line < c.Length ? c[line] : "").ToArray());
        }
        output.WriteLine();
        output.WriteLine();
    }
    static IEnumerable<string> Wrap(string value, int width)
    {
        foreach (var part in value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var rest = part;
            while (rest.Length > width)
            {
                var cut = rest.LastIndexOf(' ', width, width + 1);
                if (cut <= 0) cut = width;
                yield return rest[..cut];
                rest = rest[cut..].TrimStart(' ');
            }
            yield return rest;
        }
    }
}

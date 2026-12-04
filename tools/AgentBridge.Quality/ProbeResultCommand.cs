using System.Text.Json;

namespace AgentBridge.Quality;

internal static class ProbeResultCommand
{
    internal const string Usage = """
          publish-probe-result --result-file FILE --repository OWNER/REPO --run-url URL [--dry-run]
              Open, comment on or close the daily ops probe issue; dry runs only read GitHub.
              Uses gh's inherited GH_TOKEN/login. Invalid input or a failed gh operation exits 1.

        """;
    internal const string Title = "Ops probe: production relay checks failing";

    [QualityCommand("publish-probe-result", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, (int Exit, string Out, string Err)>? execute = null)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i];
                if (name == "--dry-run" && options.TryAdd(name, "")) continue;
                if (name is not ("--result-file" or "--repository" or "--run-url") ||
                    ++i == args.Count || string.IsNullOrWhiteSpace(args[i]) ||
                    args[i].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(name, args[i]))
                    throw new ArgumentException("Expected " + Usage.Trim());
            }
            string Need(string name) => options.GetValueOrDefault(name) ?? throw new ArgumentException("Missing " + name);
            var repository = Need("--repository");
            var runUrl = Need("--run-url");
            var dry = options.ContainsKey("--dry-run");
            using var probe = JsonDocument.Parse(File.ReadAllText(Need("--result-file")),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var at = Text(probe.RootElement, "at");
            var results = Property(probe.RootElement, "results");
            var rows = (results.ValueKind == JsonValueKind.Array ? results.EnumerateArray().ToArray() : [results])
                .Select(row => new Row(Host(row), Text(row, "Check"), Text(row, "Status"), Text(row, "Detail"))).ToArray();
            var actionable = rows.Where(row => Equal(row.Status, "FAIL") ||
                Equal(row.Status, "WARN") && Equal(row.Check, "tls certificate")).ToArray();
            var inconclusive = rows.Any(row => Equal(row.Status, "WARN") && Equal(row.Check, "dns"));
            string Gh(params string[] arguments)
            {
                var result = execute is null ? GhCli.RunProcess(arguments, null) : execute(arguments);
                if (result.Exit != 0) throw new InvalidOperationException($"gh issue {arguments[1]} failed ({result.Exit}).");
                return result.Out;
            }
            using var issues = JsonDocument.Parse(Gh("issue", "list", "-R", repository, "--state", "open",
                "--label", "area:ops", "--search", $"in:title \"{Title}\"", "--json", "number,title"));
            var open = issues.RootElement.EnumerateArray().FirstOrDefault(issue => Equal(Text(issue, "title"), Title));
            var number = open.ValueKind == JsonValueKind.Undefined ? null : Property(open, "number").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (actionable.Length > 0)
            {
                var what = string.Join(", ", actionable.Select(row => $"{row.Target} {row.Check} {row.Status}"));
                if (dry) { output.WriteLine($"would {(number is null ? "open an issue" : $"comment on #{number}")}: {what}"); return 0; }
                var table = new[] { "| Target | Check | Status | Detail |", "|---|---|---|---|" }
                    .Concat(rows.Select(row => $"| {row.Target} | {row.Check} | {row.Status} | {row.Detail.Replace("|", "\\|", StringComparison.Ordinal)} |"));
                var body = $"Production probe at {at} ([run]({runUrl})):\n\n" + string.Join("\n", table) +
                    "\n\nWhat to do: [ops/runbooks](https://github.com/" + repository +
                    "/blob/main/ops/runbooks/README.md). Confirm by hand with `pwsh ops/tools/relay-probe.ps1`. This issue closes itself on the first clean daily run.";
                var file = Path.GetTempFileName();
                try
                {
                    File.WriteAllText(file, body + Environment.NewLine);
                    if (number is null)
                    {
                        output.Write(Gh("issue", "create", "-R", repository, "--title", Title, "--label", "area:ops", "--body-file", file));
                        output.WriteLine($"opened: {what}");
                    }
                    else
                    {
                        Gh("issue", "comment", number, "-R", repository, "--body-file", file);
                        output.WriteLine($"commented on #{number}: {what}");
                    }
                }
                finally { File.Delete(file); }
            }
            else if (number is not null && inconclusive)
            {
                if (!dry) Gh("issue", "comment", number, "-R", repository, "--body",
                    $"Not closing: the DNS checks couldn't complete at {at} ([run]({runUrl})), so a DNS problem can't be confirmed fixed.");
                output.WriteLine($"{(dry ? "would leave" : "left")} #{number} open: dns not verified");
            }
            else if (number is not null)
            {
                if (!dry) Gh("issue", "close", number, "-R", repository, "--comment", $"Clean again at {at} ([run]({runUrl})).");
                output.WriteLine($"{(dry ? "would close" : "closed")} #{number}");
            }
            else output.WriteLine("clean; no open issue");
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or InvalidDataException)
        {
            output.WriteLine($"publish-probe-result: {e.Message}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        {
            output.WriteLine("publish-probe-result: cannot read probe/issue JSON or complete gh operation.");
        }
        return 1;
    }

    sealed record Row(string Target, string Check, string Status, string Detail);
    static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static JsonElement Property(JsonElement row, string name)
    {
        var value = row.ValueKind == JsonValueKind.Object
            ? row.EnumerateObject().Where(p => Equal(p.Name, name)).Select(p => p.Value).LastOrDefault() : default;
        return value.ValueKind != JsonValueKind.Undefined ? value : throw new InvalidDataException("Missing probe/issue field.");
    }
    static string Text(JsonElement row, string name)
    {
        var value = Property(row, name);
        return value.ValueKind is JsonValueKind.String or JsonValueKind.Null
            ? value.GetString() ?? "" : throw new InvalidDataException("Invalid probe/issue field.");
    }
    static string Host(JsonElement row)
    {
        var host = row.ValueKind == JsonValueKind.Object
            ? row.EnumerateObject().Where(p => Equal(p.Name, "Host")).Select(p => p.Value).LastOrDefault() : default;
        return host.ValueKind == JsonValueKind.String && host.GetString() is { Length: > 0 } name
            ? name : Text(row, "Target");
    }
}

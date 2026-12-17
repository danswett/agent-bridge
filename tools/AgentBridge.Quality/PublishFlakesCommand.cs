using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class PublishFlakesCommand
{
    const string Usage = """
          publish-flakes --plan FILE --repository OWNER/REPO [--dry-run]
              Carries out the flakes issue plan (quality/README.md section 5), using gh
              with the caller's token. Dry run reads labels/issues but only prints writes.
        """;

    [QualityCommand("publish-flakes", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, (int Exit, string Out, string Err)>? runner = null)
    {
        string? work = null;
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var n = 0; n < args.Count; n++)
            {
                var name = args[n];
                if (name == "--dry-run") { options.Add(name, ""); continue; }
                if (name is not ("--plan" or "--repository") || ++n == args.Count)
                    throw new ArgumentException("Expected --plan FILE --repository OWNER/REPO [--dry-run].");
                options.Add(name, args[n]);
            }
            string Need(string name) => options.GetValueOrDefault(name) ?? throw new ArgumentException($"Missing {name}.");
            var repository = Need("--repository");
            var dryRun = options.ContainsKey("--dry-run");
            runner ??= arguments => GhCli.RunProcess(arguments, null);
            string Gh(string[] arguments, bool read = false)
            {
                if (dryRun && !read) { output.WriteLine($"would run: gh {string.Join(' ', arguments)}"); return ""; }
                var result = runner(arguments);
                if (result.Exit != 0)
                {
                    var diagnostic = FailureDiagnostic(result.Err);
                    throw new InvalidOperationException($"gh {arguments[0]} {arguments[1]} failed" + (read ? "" : $" ({result.Exit})")
                        + (diagnostic.Length == 0 ? "" : $": {diagnostic}"));
                }
                return result.Out.TrimEnd('\r', '\n');
            }
            using var plan = JsonDocument.Parse(File.ReadAllText(Need("--plan")));
            var actions = plan.RootElement.ValueKind == JsonValueKind.Array ? plan.RootElement.EnumerateArray().ToArray() : [plan.RootElement];
            if (actions.Length == 0) { output.WriteLine("Nothing to file."); return 0; }
            using var labels = JsonDocument.Parse(Gh(["label", "list", "--repo", repository, "--limit", "500", "--json", "name"], read: true));
            if (!labels.RootElement.EnumerateArray().Any(l => string.Equals(l.GetProperty("name").GetString(), "flaky", StringComparison.OrdinalIgnoreCase)))
            {
                Gh(["label", "create", "flaky", "--repo", repository, "--color", "fbca04",
                    "--description", "Passed and failed on the same code; the flake record (quality/README.md \u00a75)"]);
                output.WriteLine($"{(dryRun ? "Would create" : "Created")} the flaky label.");
            }
            using var issues = JsonDocument.Parse(Gh(["issue", "list", "--repo", repository, "--state", "open", "--limit", "1000", "--json", "number,body,author"], read: true));
            var hunted = OpenIssue.Parse(issues.RootElement.GetRawText()).Where(i =>
                new[] { "app/github-actions", "github-actions[bot]" }.Contains(i.Author, StringComparer.OrdinalIgnoreCase)).ToArray();
            work = Directory.CreateTempSubdirectory("flake-hunt-").FullName;
            for (var n = 0; n < actions.Length; n++)
            {
                var action = actions[n];
                var i = n + 1;
                var add = action.GetProperty("labels").EnumerateArray().Select(l => l.GetString()!).ToArray();
                foreach (var label in add)
                    if (!new[] { "flaky", "bug", "area:testing" }.Contains(label, StringComparer.Ordinal))
                        throw new FormatException($"plan item {i} asks for label '{label}', which the hunt never uses");
                string Text(string name) => action.GetProperty(name).ToString();
                var bodyFile = Path.Combine(work, $"body-{i}.md");
                File.WriteAllText(bodyFile, Text("body") + Environment.NewLine, new UTF8Encoding(false));
                switch (Text("action").ToLowerInvariant())
                {
                    case "create":
                        var title = Text("title");
                        if (title.Length is 0 or > 200) throw new FormatException($"plan item {i} has no usable title");
                        var key = Text("key");
                        if (!key.StartsWith("<!-- flake-hunt: ", StringComparison.Ordinal)) throw new FormatException($"plan item {i} has no marker");
                        var already = hunted.FirstOrDefault(issue => issue.Body.Contains(key, StringComparison.Ordinal));
                        if (already is not null)
                        {
                            output.WriteLine($"Already open as #{already.Number}, so not opened again: {title}");
                            break;
                        }
                        var create = new List<string> { "issue", "create", "--repo", repository, "--title", title, "--body-file", bodyFile };
                        foreach (var label in add) create.AddRange(["--label", label]);
                        var url = Gh([.. create]);
                        output.WriteLine(dryRun ? $"Would open: {title}" : $"Opened {url}");
                        break;
                    case "comment":
                        var number = Text("issue");
                        if (!Regex.IsMatch(number, @"\A[0-9]+\z")) throw new FormatException($"plan item {i} names issue '{number}', not a number");
                        Gh(["issue", "comment", number, "--repo", repository, "--body-file", bodyFile]);
                        if (add.Length > 0) Gh(["issue", "edit", number, "--repo", repository, "--add-label", string.Join(',', add)]);
                        output.WriteLine($"{(dryRun ? "Would comment" : "Commented")} on #{number}{(add.Length > 0 ? $", adding {string.Join(", ", add)}" : "")}.");
                        break;
                    default:
                        throw new FormatException($"plan item {i} has action '{Text("action")}'");
                }
            }
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or JsonException
            or IOException or UnauthorizedAccessException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {
            output.WriteLine($"publish-flakes: {e.Message}");
            return 2;
        }
        finally { if (work is not null) Directory.Delete(work, recursive: true); }
    }

    static string FailureDiagnostic(string stderr)
    {
        foreach (var token in new[] { "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN" }
            .Select(Environment.GetEnvironmentVariable).OfType<string>().Where(t => t.Length > 0).OrderByDescending(t => t.Length))
            stderr = stderr.Replace(token, "[redacted]", StringComparison.Ordinal);
        stderr = Regex.Replace(stderr,
            @"(?:gh[pousr]_|github_pat_)[A-Za-z0-9_]+|(?i:\bauthorization\s*[:=][^\r\n]*|\bbearer\s+[^\s""']+)",
            "[redacted]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        stderr = new string(stderr.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        // Redact before cutting so the diagnostic cannot retain the start of a credential.
        const int limit = 2048;
        const string truncated = "... [truncated]";
        return stderr.Length > limit ? stderr[..(limit - truncated.Length)] + truncated : stderr;
    }
}

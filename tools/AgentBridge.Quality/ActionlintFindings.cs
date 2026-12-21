using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal static class ActionlintFindings
{
    const string Usage = """
          actionlint-findings --findings FILE --exit-code N --allowed MESSAGE [--repo DIR]
              Annotates actionlint JSON; only the exact queue-key findings at the
              approved job and workflow locations pass. An empty MESSAGE disables the exception.

        """;

    [QualityCommand("actionlint-findings", Usage, 2)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is not ("--findings" or "--exit-code" or "--allowed" or "--repo"))
                throw new ArgumentException($"Unexpected argument '{name}'.");
            if (i + 1 == args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"{name} needs a value.");
            var value = args[++i];
            var key = name[2..];
            options[key] = options.TryGetValue(key, out var existing) && existing.Length > 0 ? existing + "," + value : value;
        }
        return Run(options, output);
    }

    static readonly Dictionary<string, string> Targets = new(StringComparer.Ordinal)
    {
        [".github/workflows/ci.yml"] = "publish",
        // Two jobs wait in the global writer's queue there: the judge, and the carry of a checkpoint to a merge commit.
        [".github/workflows/merge-rule.yml"] = "evaluate,carry",
        [".github/workflows/full-red.yml"] = "report",
        [".github/workflows/relay.yml"] = "staging",
        [".github/workflows/infra-deploy.yml"] = "staging",
        // "" is the workflow's own concurrency.
        [".github/workflows/full.yml"] = ""
    };

    internal static int Run(Dictionary<string, string> options, TextWriter output)
    {
        string Need(string key) => options.GetValueOrDefault(key) ?? throw new ArgumentException($"actionlint-findings needs --{key}.");
        var findings = Need("findings");
        var exit = int.Parse(Need("exit-code"), CultureInfo.InvariantCulture);
        var allowed = Need("allowed");
        var root = options.GetValueOrDefault("repo") ?? Directory.GetCurrentDirectory();
        int Unread(string why) { output.WriteLine($"::error title=actionlint::{Message(why)}"); return 1; }
        if (exit is not (0 or 1)) return Unread($"actionlint couldn't lint the workflows (exit {exit})");
        if (!File.Exists(findings)) return Unread($"actionlint wrote no findings to {findings}");
        try
        {
            JsonDocument document;
            try { document = JsonDocument.Parse(File.ReadAllText(findings), new JsonDocumentOptions { MaxDepth = 1024 }); }
            catch (JsonException e) { return Unread($"actionlint's findings aren't JSON: {e.Message}"); }
            using var parsed = document;
            var items = parsed.RootElement;
            if (items.ValueKind != JsonValueKind.Array) return Unread("actionlint's findings aren't a JSON array");
            if ((exit == 0) != (items.GetArrayLength() == 0))
                return Unread($"actionlint exited {exit} with {items.GetArrayLength()} findings");
            var queues = new Dictionary<string, (int Line, int Column)>(StringComparer.Ordinal);
            foreach (var (path, jobs) in Targets)
                foreach (var job in jobs.Split(','))
                    if (JobQueue(Path.Combine(root, path), job) is { } at) queues.Add($"{path}\n{job}", at);
            var let = new HashSet<string>(StringComparer.Ordinal);
            var failed = false;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return Unread("an actionlint finding isn't a JSON object");
                foreach (var name in new[] { "message", "filepath", "kind", "line", "column" })
                {
                    if (!item.TryGetProperty(name, out var value) ||
                        (name is "line" or "column"
                            ? value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out _)
                            : value.ValueKind != JsonValueKind.String))
                        return Unread($"an actionlint finding has no {name}");
                }
                var message = item.GetProperty("message").GetString()!;
                var path = item.GetProperty("filepath").GetString()!;
                var kind = item.GetProperty("kind").GetString()!;
                var line = item.GetProperty("line").GetInt64();
                var column = item.GetProperty("column").GetInt64();
                var file = FormattableString.Invariant($"file={Property(path)},line={line},col={column}");
                var site = queues.FirstOrDefault(q => q.Key.StartsWith(path + "\n", StringComparison.Ordinal) && !let.Contains(q.Key) && line == q.Value.Line && column == q.Value.Column).Key;
                if (site is not null && allowed.Length != 0 && message == allowed && kind == "syntax-check")
                {
                    let.Add(site);
                    output.WriteLine($"::notice {file},title=actionlint exception (#951)::{Message(message)}");
                }
                else
                {
                    failed = true;
                    output.WriteLine($"::error {file},title=actionlint {Property(kind)}::{Message(message)}");
                }
            }
            foreach (var site in queues.Keys)
                if (allowed.Length != 0 && !let.Contains(site))
                {
                    failed = true;
                    Unread($"{site.Split('\n')[0]}'s {(site.Split('\n')[1] is "" ? "workflow" : site.Split('\n')[1])} sets queue: max, but actionlint didn't report the exception workflow-lint.yml lets through; if actionlint now knows queue, remove the exception (#951)");
                }
            return failed ? 1 : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Unread(e.Message);
        }
    }

    static string Message(string value) => value.Replace("%", "%25", StringComparison.Ordinal)
        .Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal);
    static string Property(string value) => Message(value).Replace(":", "%3A", StringComparison.Ordinal).Replace(",", "%2C", StringComparison.Ordinal);

    // Match only the original scripts' exact indentation and unique block headers, not general YAML.
    static (int From, int To)? Block(string[] lines, int from, int to, string key, int indent)
    {
        var header = new string(' ', indent) + key + ":";
        var matches = Enumerable.Range(from, to - from).Where(i => lines[i].TrimEnd() == header).ToArray();
        if (matches.Length != 1) return null;
        var end = matches[0] + 1;
        while (end < to && !Regex.IsMatch(lines[end], $@"^ {{0,{indent}}}[^\s#]", RegexOptions.CultureInvariant)) end++;
        return (matches[0] + 1, end);
    }

    // The queue line (1-based) and column in the job's concurrency, or the workflow's when job is "".
    static (int Line, int Column)? JobQueue(string path, string job)
    {
        if (!File.Exists(path)) return null;
        var lines = File.ReadAllLines(path);
        var indent = job.Length == 0 ? 2 : 6;
        (int From, int To)? found;
        if (job.Length == 0) found = Block(lines, 0, lines.Length, "concurrency", 0);
        else if (Block(lines, 0, lines.Length, "jobs", 0) is not { } jobs ||
            Block(lines, jobs.From, jobs.To, job, 2) is not { } target) return null;
        else found = Block(lines, target.From, target.To, "concurrency", 4);
        if (found is not { } concurrency) return null;
        var queues = Enumerable.Range(concurrency.From, concurrency.To - concurrency.From)
            .Where(i => Regex.IsMatch(lines[i], @"^\s*queue\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray();
        return queues.Length == 1 && lines[queues[0]].TrimEnd() == new string(' ', indent) + "queue: max" ? (queues[0] + 1, indent + 1) : null;
    }
}

using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class IssueReconcileCommand
{
    internal const string Usage = """
          issue-reconcile --snapshot FILE [--json]
              Dry-run planner; inactive until the issue-reconcile workflow lands.
        """;
    internal const string Marker = "<!-- issue-reconcile:v1 -->";
    internal const string AutoClose = "<!-- issue-reconcile:auto-close -->";
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false };
    // Snapshot JSON uses camelCase for these records. Arrays are explicit, not nullable.
    // One merged PR per snapshot; repo is owner/name. Parent is the singular native parent.
    // Acquisition supplies complete candidate parents (search discovery is best-effort),
    // native closing refs, connection completeness, and comment authors, never inferred links.
    internal sealed record Identity(string Repo, int Number);
    internal sealed record Leaf(string Repo, int Number, string State, string? StateReason, Identity? Parent);
    internal sealed record Comment(string Id, string Author, string Body);
    internal sealed record Parent(string Repo, int Number, string Body, string UpdatedAt, bool Locked,
        string State, string? StateReason, Identity? ParentIssue, Leaf[] SubIssues, bool SubIssuesComplete,
        Comment[] Comments, bool CommentsComplete);
    internal sealed record Snapshot(string Repo, int PrNumber, string Body, Leaf[] ClosingIssuesReferences,
        Parent[] Parents, string BotAuthor = "github-actions[bot]");
    internal sealed record Operation(string Kind, string Repo, int Number, string? Value, string? CommentId, string UpdatedAt);
    internal sealed record Plan(Operation[] Operations, string[] Reports);
    [QualityCommand("issue-reconcile", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            if (args is not (["--snapshot", _] or ["--snapshot", _, "--json"]))
                throw new FormatException("Expected issue-reconcile --snapshot FILE [--json].");
            var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(args[1]), Json)
                ?? throw new FormatException("Null snapshot.");
            var plan = Build(snapshot);
            if (args.Count == 3) output.WriteLine(JsonSerializer.Serialize(plan, Json));
            else
            {
                output.WriteLine("Dry-run planner; inactive until the issue-reconcile workflow lands.");
                foreach (var op in plan.Operations) output.WriteLine($"{op.Kind} {op.Repo}#{op.Number}: {op.Value}");
                foreach (var report in plan.Reports) output.WriteLine(report);
            }
            return 0;
        }
        catch (Exception e) when (e is JsonException or FormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            output.WriteLine(e is FormatException ? e.Message : "Invalid or unreadable reconciliation snapshot.");
            return 2;
        }
    }

    internal static Plan Build(Snapshot s)
    {
        if (string.IsNullOrWhiteSpace(s.Repo) || s.PrNumber <= 0 || s.Body is null || string.IsNullOrWhiteSpace(s.BotAuthor) ||
            s.ClosingIssuesReferences is null || s.Parents is null ||
            s.ClosingIssuesReferences.Any(l => l is null || l.Number <= 0 || l.Repo is null || l.State is null ||
                l.Parent is { } id && (id.Repo is null || id.Number <= 0)) ||
            s.Parents.Any(p => p is null || p.Number <= 0 || p.Repo is null || p.Body is null || p.UpdatedAt is null ||
                p.State is null || p.Comments is null || p.SubIssues is null ||
                p.Comments.Any(c => c is null || c.Id is null || c.Author is null || c.Body is null) ||
                p.SubIssues.Any(l => l is null || l.Number <= 0 || l.Repo is null || l.State is null)) ||
            s.Parents.GroupBy(p => (p.Repo.ToUpperInvariant(), p.Number)).Any(g => g.Count() > 1))
            throw new FormatException("Snapshot fields must be explicit, valid and unambiguous.");
        var ops = new List<Operation>(); var reports = new List<string>();
        var delivered = s.ClosingIssuesReferences.Where(Completed).ToArray();
        foreach (var leaf in s.ClosingIssuesReferences.Where(l => !Completed(l)))
            reports.Add($"{leaf.Repo}#{leaf.Number}: {(leaf.State == "OPEN" ? "pending" : "not completed")}");
        var prLines = Prose(s.Body, out _); var mappings = Lines(s.Body).Select((l, i) => Regex.Match(
            prLines[i].StartsWith("Delivers #", StringComparison.Ordinal) ? l.TrimEnd('\r') : "",
            @"^Delivers #([1-9]\d*): (.+)$")).Where(m => m.Success).ToArray();
        foreach (var map in mappings.Where(m => !s.Parents.Any(p => SameRepo(p.Repo, s.Repo) &&
            p.Number.ToString(System.Globalization.CultureInfo.InvariantCulture) == m.Groups[1].Value)))
            reports.Add($"#{map.Groups[1].Value}: mapping target missing from snapshot");
        foreach (var p in s.Parents.OrderBy(p => p.Repo, StringComparer.Ordinal).ThenBy(p => p.Number))
        {
            var target = $"{p.Repo}#{p.Number}";
            var reason = !SameRepo(p.Repo, s.Repo) ? "cross-repo needs a credential" :
                IssueReconcileDenyList.Contains(p.Repo, p.Number) ? "deny-list" : p.Locked ? "locked" :
                p.State != "OPEN" ? "closed/not-planned" : null;
            if (reason is not null) { reports.Add($"{target}: skipped: {reason}"); continue; }
            var lines = Lines(p.Body); var visible = Prose(p.Body, out _);
            var acceptance = Prose(p.Body, out var ambiguous, includeIndented: true);
            var boxes = lines.Select((line, i) => (Match: Regex.Match(line, @"^((?:\s*>|\s*(?:[-*+]|\d+[.)])\s+)+\s*\[)([ xX])(\][ \t]?)(.*?)$", RegexOptions.NonBacktracking), Index: i))
                .Where(row => row.Match.Success && acceptance[row.Index].Length > 0).ToArray();
            var rewritable = boxes.Where(row => Regex.IsMatch(visible[row.Index], @"^(?:[-*+]|\d+[.)])\s+\[")).ToArray();
            var unaccounted = acceptance.Where((line, i) => Regex.Matches(line, @"\[ \]").Count >
                (boxes.Any(row => row.Index == i && row.Match.Groups[2].Value == " ") ? 1 : 0)).Any();
            var referenced = rewritable.Where(row => delivered.Any(l =>
                SameRepo(l.Repo, p.Repo) && References(visible[row.Index], l.Repo, l.Number))).ToArray();
            var selected = referenced.Where(row => row.Match.Groups[2].Value == " ").Select(row => row.Index).ToHashSet();
            var maps = mappings.Where(m => m.Groups[1].Value == p.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            foreach (var map in maps)
            {
                var matches = rewritable.Where(row => row.Match.Groups[4].Value == map.Groups[2].Value).ToArray();
                if (matches.Length != 1 || maps.Count(m => m.Groups[2].Value == map.Groups[2].Value) != 1)
                    reports.Add($"{target}: ambiguous or missing mapping");
                else if (matches[0].Match.Groups[2].Value == " ") selected.Add(matches[0].Index);
            }
            var relevant = referenced.Length > 0 || maps.Length > 0 ||
                delivered.Any(l => l.Parent is { } parent && SameRepo(parent.Repo, p.Repo) && parent.Number == p.Number) ||
                prLines.Any(l => Regex.IsMatch(l, $@"^Part[ -]of #{p.Number}(?!\d)[.]?$", RegexOptions.IgnoreCase));
            if (!relevant) continue;
            if (unaccounted || ambiguous)
            { reports.Add($"{target}: unaccounted task row or ambiguous fence"); selected.Clear(); }
            var original = Regex.Split(p.Body, @"(\r\n|\r|\n)");
            foreach (var i in selected)
            {
                var pos = original[2 * i].IndexOf("[ ]", StringComparison.Ordinal);
                original[2 * i] = original[2 * i].Remove(pos + 1, 1).Insert(pos + 1, "x");
            }
            if (selected.Count > 0) ops.Add(new("tick-line", p.Repo, p.Number, string.Concat(original), null, p.UpdatedAt));
            if (!p.CommentsComplete || !p.SubIssuesComplete)
            {
                reports.Add($"{target}: incomplete comments/sub-issues; no marker choice or closure");
                continue;
            }
            var marked = p.Comments.Where(c => c.Body.Contains(Marker, StringComparison.Ordinal)).ToArray();
            if (marked.Length > 1 || marked.Any(c => c.Author != s.BotAuthor))
            { reports.Add($"{target}: duplicate or untrusted marker; no upsert or closure"); continue; }
            var comment = marked.SingleOrDefault();
            var evidence = $"- PR #{s.PrNumber}: merged; delivered " +
                string.Join(',', delivered.Select(l => $"{l.Repo}#{l.Number}").Order(StringComparer.Ordinal)) +
                (maps.Length == 0 ? "; evidence only (no acceptance mapping)." : "; explicit acceptance mapping.");
            string body;
            try { body = Progress(comment?.Body, s.PrNumber, evidence); }
            catch (FormatException) { reports.Add($"{target}: malformed progress marker; no upsert or closure"); continue; }
            if (body != comment?.Body) ops.Add(new("upsert-progress", p.Repo, p.Number, body, comment?.Id, p.UpdatedAt));
            if (!unaccounted && !ambiguous && lines.Where((l, i) => !l.Contains('`') && visible[i].Contains(AutoClose, StringComparison.Ordinal)).Any() &&
                p.SubIssues.All(Completed) && boxes.All(row => row.Match.Groups[2].Value != " " || selected.Contains(row.Index)) &&
                (p.SubIssues.Length > 0 || boxes.Length > 0))
                ops.Add(new("close-parent", p.Repo, p.Number, null, null, p.UpdatedAt));
        }
        foreach (var op in ops.Skip(25)) reports.Add($"{op.Repo}#{op.Number}: cap deferred {op.Kind}");
        return new(ops.Take(25).ToArray(), reports.ToArray());
    }

    static bool Completed(Leaf leaf) => leaf.State == "CLOSED" && leaf.StateReason == "COMPLETED";
    static string[] Lines(string body) => body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    static bool SameRepo(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static bool References(string line, string repo, int number) => Regex.IsMatch(
        Regex.Replace(line, @"\[[^\]]*\]", ""),
        $@"(?<![\w/#])#{number}(?!\d)|https://github\.com/{Regex.Escape(repo)}/issues/{number}(?![\w/])");
    static string[] Prose(string body, out bool ambiguous, bool includeIndented = false)
    {
        var lines = Lines(body); ambiguous = false;
        char fence = '\0'; int width = 0, indent = 0, inline = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) inline = 0;
            // Once a list fence may have ended, no later indentation can safely hide acceptance.
            if (includeIndented && (ambiguous || fence != '\0' && !string.IsNullOrWhiteSpace(line) &&
                line.Length - line.TrimStart(' ').Length < indent))
            { ambiguous = true; lines[i] = line; continue; }
            var edge = Regex.Match(line, @"^ {0,3}(`{3,}|~{3,})(.*)$");
            // Invalid backtick info strings must not hide later tasks as an open code span either.
            if (fence == '\0' && inline == 0 && edge.Success && edge.Groups[1].Value[0] == '`' && edge.Groups[2].Value.Contains('`'))
            { lines[i] = line; continue; }
            if (edge.Success && inline == 0 && (fence == '\0' ||
                (edge.Groups[1].Value[0] == fence && edge.Groups[1].Length >= width && edge.Groups[2].Value.Trim().Length == 0)))
            {
                if (fence == '\0') { fence = edge.Groups[1].Value[0]; width = edge.Groups[1].Length; indent = line.Length - line.TrimStart(' ').Length; }
                else fence = '\0';
                lines[i] = ""; continue;
            }
            if (fence != '\0' || (!includeIndented && (line.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('\t'))))
            { lines[i] = ""; continue; }
            if (!includeIndented)
            {
                var wasInline = inline != 0;
                foreach (Match run in Regex.Matches(line, "`+"))
                    inline = inline == 0 ? run.Length : inline == run.Length ? 0 : inline;
                if (wasInline || inline != 0) { lines[i] = ""; continue; }
            }
            // Ambiguous multiline spans stay visible rather than hiding unfinished acceptance.
            lines[i] = Regex.Replace(line, @"(?<!`)(`+)(?!`).*?(?<!`)\1(?!`)", m => new string(' ', m.Length));
        }
        return lines;
    }
    static string Progress(string? old, int pr, string evidence)
    {
        var entries = new SortedDictionary<int, string>();
        var count = 0; var through = 0;
        if (old is not null)
        {
            var lines = old.Split('\n');
            if (lines.Length < 2 || lines[0] != Marker) throw new FormatException("Malformed progress marker.");
            var watermark = Regex.Match(lines[1], @"^<!-- dropped:(\d+) through:(\d+) -->$");
            if (!watermark.Success || !int.TryParse(watermark.Groups[1].Value, out count) ||
                !int.TryParse(watermark.Groups[2].Value, out through))
                throw new FormatException("Malformed progress watermark.");
            foreach (var line in lines.Skip(2))
            {
                var key = Regex.Match(line, @"^- PR #([1-9]\d*): ");
                if (!key.Success || !int.TryParse(key.Groups[1].Value, out var n) || n <= through || !entries.TryAdd(n, line))
                    throw new FormatException("Malformed or duplicate progress entry.");
            }
        }
        if (pr > through) entries[pr] = evidence;
        string Render() => Marker + $"\n<!-- dropped:{count} through:{through} -->" +
            string.Concat(entries.Values.Select(line => "\n" + line));
        while (entries.Count > 100 || Render().Length > 60000)
        {
            through = entries.First().Key;
            entries.Remove(through);
            if (count < int.MaxValue) count++;
        }
        return Render();
    }
}

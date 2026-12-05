using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal static class PriorityOrder
{
    internal const string Repository = "danswett/agent-bridge";
    internal sealed record Issue(string State, IReadOnlyList<string> Labels, string Repository = PriorityOrder.Repository,
        IReadOnlyList<int>? Children = null);
    internal sealed record Position(int Number, int Rank, string Priority);
    internal sealed record Ignored(int Number, string Reason);
    internal sealed record Order(string Source, IReadOnlyList<Position> Positions, IReadOnlyList<Ignored> Ignored, DateOnly? Confirmed);
    internal sealed record Write(int Number, string Label, bool Add);
    internal sealed record Plan(IReadOnlyList<Write> Writes, int Remaining);
    static readonly (int LastPosition, string Label)[] PriorityBands =
        [(2, "priority:P0"), (4, "priority:P1"), (6, "priority:P2"), (int.MaxValue, "priority:P3")];
    static readonly Regex Reference = new(@"(?:\[[^\]\r\n]*\]\(<?)?https://github\.com/(?<repo>[\w.-]+/[\w.-]+)/issues/(?<number>[1-9]\d*)|(?<repo>[\w.-]+/[\w.-]+)#(?<number>[1-9]\d*)|#(?<number>[1-9]\d*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static bool Eq(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);
    static Issue Required(IReadOnlyDictionary<int, Issue> issues, int number) => issues.TryGetValue(number, out var issue)
        ? issue : throw new ArgumentException($"Missing issue evidence for #{number}.");

    internal static Order Parse(string body, IReadOnlyDictionary<int, Issue> issues, DateOnly todayPacific)
    {
        var lines = body.Replace("\r", "").Split('\n');
        var current = lines.TakeWhile(l => !Regex.IsMatch(l, @"^## Earlier orders\b", RegexOptions.IgnoreCase)).ToArray();
        var block = Regex.Match(string.Join('\n', current), @"<!-- roadmap-order -->([\s\S]*?)<!-- /roadmap-order -->");
        var entries = block.Success
            ? block.Groups[1].Value.Split('\n').Where(l => Regex.IsMatch(l, @"^\s*(\d+\.\s+|\|)")).ToArray()
            : Table(current);
        var positions = new List<Position>();
        var ignored = new List<Ignored>();
        var seen = new HashSet<int>();
        foreach (var entry in entries)
        {
            var match = Reference.Match(entry);
            if (!match.Success) continue;
            if (!int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                throw new ArgumentException("Order issue number is out of range.");
            var repo = match.Groups["repo"];
            string? reason = repo.Success && !Eq(repo.Value, Repository) ? "other repository" : !seen.Add(number) ? "duplicate" : null;
            if (reason is null)
            {
                var issue = Required(issues, number);
                reason = !Eq(issue.Repository, Repository) ? "other repository" : !Eq(issue.State, "OPEN") ? "closed" :
                    !issue.Labels.Contains("epic", StringComparer.OrdinalIgnoreCase) ? "not epic" : null;
            }
            if (reason is not null) ignored.Add(new(number, reason));
            else
            {
                var rank = positions.Count + 1;
                positions.Add(new(number, rank, PriorityBands.First(b => rank <= b.LastPosition).Label));
            }
        }
        DateOnly? confirmed = null;
        foreach (var line in lines)
        {
            var match = Regex.Match(line.Trim(' ', '\t', '*', '_', '>'), @"^Order confirmed (\d{4}-\d{2}-\d{2}) by \S.*$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success && DateOnly.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) && date.DayNumber <= todayPacific.DayNumber + 1 && (confirmed is null || date > confirmed))
                confirmed = date;
        }
        return new(block.Success ? "block" : "table", positions, ignored, confirmed);
    }

    static string[] Cells(string line) => line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
    static string[] Table(string[] lines)
    {
        var heading = Array.FindIndex(lines, l => Regex.IsMatch(l, @"^## Current order\b", RegexOptions.IgnoreCase));
        if (heading < 0) throw new ArgumentException("Missing Current order section.");
        for (var i = heading + 1; i < lines.Length && !Regex.IsMatch(lines[i], @"^#{1,6}\s"); i++)
        {
            if (!lines[i].TrimStart().StartsWith('|')) continue;
            var cells = Cells(lines[i]);
            var epic = Array.FindIndex(cells, c => Eq(c, "Epic"));
            if (epic < 0 || !cells.Any(c => Eq(c, "Rank"))) continue;
            var entries = new List<string>();
            while (++i < lines.Length && lines[i].TrimStart().StartsWith('|'))
            {
                cells = Cells(lines[i]);
                if (epic >= cells.Length) throw new ArgumentException("Malformed order table row.");
                entries.Add(cells[epic]);
            }
            return entries.ToArray();
        }
        throw new ArgumentException("Missing Rank/Epic order table.");
    }

    internal static Plan Labels(Order order, IReadOnlyDictionary<int, Issue> issues)
    {
        var targets = new Dictionary<int, Position>();
        foreach (var epic in order.Positions.OrderBy(p => p.Rank))
        {
            var queue = new Queue<(int Number, int Depth)>();
            var seen = new HashSet<int>();
            queue.Enqueue((epic.Number, 0));
            while (queue.TryDequeue(out var node))
            {
                if (!seen.Add(node.Number)) continue;
                var issue = Required(issues, node.Number);
                if (!Eq(issue.State, "OPEN") || !Eq(issue.Repository, Repository)) continue;
                targets.TryAdd(node.Number, epic);
                if (node.Depth < 3)
                    foreach (var child in issue.Children ?? []) queue.Enqueue((child, node.Depth + 1));
            }
        }
        var writes = new List<Write>();
        foreach (var (number, target) in targets.OrderBy(t => t.Value.Rank).ThenBy(t => t.Key))
        {
            var labels = Required(issues, number).Labels;
            if (!labels.Contains(target.Priority, StringComparer.OrdinalIgnoreCase)) writes.Add(new(number, target.Priority, true));
            writes.AddRange(PriorityBands.Where(b => !Eq(b.Label, target.Priority)).SelectMany(b => labels.Where(l => Eq(l, b.Label)))
                .Select(label => new Write(number, label, false)));
        }
        return new(writes.Take(300).ToArray(), Math.Max(0, writes.Count - 300));
    }
}

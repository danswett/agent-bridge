using System.Text.RegularExpressions;
using Xunit;

// #8419: docs/design/update-holds.md is the one list of every refusal, hold and wait in the
// update path. Every row needs an owning issue, and the files it names must
// exist unless its target is "removed"; an `update-hold: H<n>` tag in code must name a row whose
// sites include the tagged file. Rows leave the Untagged ratchet as they are tagged; the rest must be tagged.
public sealed partial class UpdateHoldsListTests
{
    const string List = "docs/design/update-holds.md";

    static string Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AgentBridge.slnx"))) { return dir.FullName; }
            }
            throw new InvalidOperationException("AgentBridge.slnx not found above " + AppContext.BaseDirectory);
        }
    }

    [GeneratedRegex(@"^\| H(\d+) \|")]
    private static partial Regex RowPattern();

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex CellPattern();

    [GeneratedRegex(@"update-hold: H(\d+)\b")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^#\d+(, #\d+)*$")]
    private static partial Regex IssuePattern();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex CodePattern();

    // The Dec 18 audit's rows, H1..H83: the ratchet below may hold only these, so it can shrink but never grow or swap.
    const int Frozen = 83;

    // The ratchet: rows whose sites carry no `update-hold` tag yet. It only shrinks. The change that tags a row, or
    // removes it, takes it out here; every other row, a new one included, must be tagged in a file it names.
    static readonly IReadOnlySet<int> Untagged = new HashSet<int>([
        1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28,
        29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55,
        56, 57, 58, 59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78, 79, 80, 81, 82, 83,
    ]);

    sealed record Row(int Number, IReadOnlyList<string> Sites, string Issue, string Target);

    static List<Row> Rows(string doc) =>
        [.. doc.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => RowPattern().IsMatch(line)).Select(line =>
        {
            // | H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |
            var cells = CellPattern().Split(line)[1..^1].Select(c => c.Trim()).ToArray();
            var cell = (int i) => i < cells.Length ? cells[i] : "";
            return new Row(int.Parse(cells[0][1..]), [.. CodePattern().Matches(cell(1)).Select(c => c.Groups[1].Value)], cell(6), cell(7));
        })];

    static List<string> Problems(string doc, Func<string, bool> exists, IEnumerable<(string File, string Text)> sources, IReadOnlySet<int> untagged, int frozen = Frozen)
    {
        var problems = new List<string>();
        var rows = Rows(doc);
        if (rows.Count == 0) { return ["no rows"]; }
        var byNumber = new Dictionary<int, Row>();
        foreach (var row in rows)
        {
            if (!byNumber.TryAdd(row.Number, row)) { problems.Add($"H{row.Number} is listed twice"); }
            if (!IssuePattern().IsMatch(row.Issue)) { problems.Add($"H{row.Number} has no owning issue ('{row.Issue}')"); }
            if (row.Sites.Count == 0) { problems.Add($"H{row.Number} names no file"); }
            if (row.Target.StartsWith("removed", StringComparison.OrdinalIgnoreCase)) { continue; }
            problems.AddRange(row.Sites.Where(site => !exists(site)).Select(site => $"H{row.Number} names {site}, which does not exist"));
        }
        // Numbers are never reused or dropped: a removed hold keeps its row with target "removed".
        problems.AddRange(Enumerable.Range(1, byNumber.Keys.Max()).Where(n => !byNumber.ContainsKey(n)).Select(n => $"H{n} is missing"));
        var tagged = new HashSet<int>();
        foreach (var (file, text) in sources)
        {
            foreach (Match tag in TagPattern().Matches(text))
            {
                var number = int.Parse(tag.Groups[1].Value);
                if (!byNumber.TryGetValue(number, out var row)) { problems.Add($"{file} is tagged H{number}, which is not on the list"); }
                else if (!row.Sites.Contains(file)) { problems.Add($"{file} is tagged H{number}, whose row does not name it"); }
                else { tagged.Add(number); }
            }
        }
        foreach (var row in byNumber.Values.OrderBy(r => r.Number))
        {
            var removed = row.Target.StartsWith("removed", StringComparison.OrdinalIgnoreCase);
            if (untagged.Contains(row.Number))
            {
                if (removed) { problems.Add($"H{row.Number} is removed; take it out of Untagged"); }
                else if (tagged.Contains(row.Number)) { problems.Add($"H{row.Number} is tagged; take it out of Untagged"); }
            }
            else if (!removed && !tagged.Contains(row.Number))
            {
                problems.Add($"H{row.Number} has no `update-hold: H{row.Number}` tag in a file its row names");
            }
        }
        problems.AddRange(untagged.Where(n => !byNumber.ContainsKey(n)).Order().Select(n => $"Untagged names H{n}, which is not on the list"));
        problems.AddRange(untagged.Where(n => n < 1 || n > frozen).Order().Select(n => $"Untagged names H{n}, which the frozen audit (H1..H{frozen}) never held"));
        return problems;
    }

    static IEnumerable<(string, string)> Sources(string root) =>
        new[] { "src", "build", "tools", "docs" }.Select(d => Path.Combine(root, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Where(f => Path.GetExtension(f) is ".cs" or ".ps1" or ".psm1" or ".xaml" or ".md"
                && !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(f => (Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText(f)))
            .Where(s => s.Item1 != List);

    [Fact]
    public void The_update_holds_list_is_complete_owned_and_names_files_that_exist()
    {
        var root = Root;
        var doc = File.ReadAllText(Path.Combine(root, List));

        Assert.Empty(Problems(doc, site => File.Exists(Path.Combine(root, site)), Sources(root), Untagged));
        Assert.True(Rows(doc).Count >= 83, "the Dec 18 audit's 83 rows are the starting list");
    }

    [Fact]
    public void A_row_without_an_owner_a_missing_file_or_a_stray_tag_is_reported()
    {
        const string head = "| H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |\n|---|---|---|---|---|---|---|---|---|\n";
        string Doc(params string[] rows) => head + string.Join("\n", rows) + "\n";
        var exists = (string site) => site == "src/A.cs";
        const string ok = "| H1 | `src/A.cs` | t | told | No / no / x | UA | #8403 | | |";
        const string two = "| H2 | `src/A.cs` | t | told | No / no / x | UA | #8406, #8412 | | |";

        HashSet<int> U(params int[] n) => [.. n];

        Assert.Empty(Problems(Doc(ok, two), exists, [("src/A.cs", "// update-hold: H1\n// update-hold: H2")], U()));
        Assert.Equal(["H2 has no owning issue ('')"], Problems(Doc(ok, "| H2 | `src/A.cs` | t | told | x | UA |  | | |"), exists, [], U(1, 2)));
        Assert.Equal(["H2 has no owning issue ('owner: pending')"], Problems(Doc(ok, "| H2 | `src/A.cs` | t | told | x | UA | owner: pending | | |"), exists, [], U(1, 2)));
        Assert.Equal(["H2 names src/Gone.cs, which does not exist"], Problems(Doc(ok, "| H2 | `src/Gone.cs` | t | told | x | UA | #1 | | |"), exists, [], U(1, 2)));
        Assert.Empty(Problems(Doc(ok, "| H2 | `src/Gone.cs` | t | told | x | UA | #1 | removed by #1 | |"), exists, [], U(1)));
        Assert.Equal(["H2 is missing"], Problems(Doc(ok, "| H3 | `src/A.cs` | t | told | x | UA | #1 | | |"), exists, [], U(1, 3)));
        Assert.Equal(["src/B.cs is tagged H1, whose row does not name it", "src/A.cs is tagged H9, which is not on the list"],
            Problems(Doc(ok), exists, [("src/B.cs", "// update-hold: H1"), ("src/A.cs", "# update-hold: H9")], U(1)));
    }

    [Fact]
    public void The_untagged_set_only_shrinks_and_every_other_row_is_tagged()
    {
        const string head = "| H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |\n|---|---|---|---|---|---|---|---|---|\n";
        string Doc(params string[] rows) => head + string.Join("\n", rows) + "\n";
        var exists = (string site) => site is "src/A.cs" or "docs/a.md";
        const string one = "| H1 | `src/A.cs` | t | told | x | UA | #1 | | |";
        const string doc = "| H2 | `docs/a.md` | t | told | x | UA | #1 | | |";
        HashSet<int> U(params int[] n) => [.. n];
        (string, string)[] tags = [("src/A.cs", "// update-hold: H1"), ("docs/a.md", "<!-- update-hold: H2 -->")];

        // A new row, or one taken out of the set, must be tagged; a tag in a doc it names counts.
        Assert.Empty(Problems(Doc(one, doc), exists, tags, U()));
        Assert.Equal(["H2 has no `update-hold: H2` tag in a file its row names"], Problems(Doc(one, doc), exists, tags[..1], U()));
        // A tag in a file the row does not name does not count.
        Assert.Equal(["src/A.cs is tagged H2, whose row does not name it", "H2 has no `update-hold: H2` tag in a file its row names"],
            Problems(Doc(one, doc), exists, [.. tags[..1], ("src/A.cs", "// update-hold: H2")], U()));
        // The set stays exact: a tagged or removed row, or a number not on the list, is reported.
        Assert.Equal(["H1 is tagged; take it out of Untagged"], Problems(Doc(one, doc), exists, tags, U(1)));
        Assert.Equal(["H2 is removed; take it out of Untagged"],
            Problems(Doc(one, "| H2 | `docs/a.md` | t | told | x | UA | #1 | removed by #1 | |"), exists, tags[..1], U(2)));
        Assert.Equal(["Untagged names H7, which is not on the list"], Problems(Doc(one, doc), exists, tags, U(7)));
        // Only the frozen audit rows may be untagged: a new id, or one swapped in for a row that got its tag, is reported.
        const string three = "| H3 | `src/A.cs` | t | told | x | UA | #1 | | |";
        Assert.Equal(["Untagged names H3, which the frozen audit (H1..H2) never held"], Problems(Doc(one, doc, three), exists, tags[..1], U(2, 3), frozen: 2));
        Assert.Equal(["Untagged names H3, which the frozen audit (H1..H2) never held"], Problems(Doc(one, doc, three), exists, tags, U(3), frozen: 2));
    }
}

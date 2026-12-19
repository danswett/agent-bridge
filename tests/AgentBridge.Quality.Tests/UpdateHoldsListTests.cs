using System.Text.RegularExpressions;
using Xunit;

// #8419: docs/design/update-holds.md is the one list of every refusal, hold and wait in the
// update path. Every row needs an owning issue, and the files it names must
// exist unless its target is "removed"; an `update-hold: H<n>` tag in code must name a row whose
// sites include the tagged file.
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

    sealed record Row(int Number, IReadOnlyList<string> Sites, string Issue, string Target);

    static List<Row> Rows(string doc) =>
        [.. doc.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => RowPattern().IsMatch(line)).Select(line =>
        {
            // | H | Sites | Trigger | Person is told | Exit today | Sev | Issue | Target | Proof |
            var cells = CellPattern().Split(line)[1..^1].Select(c => c.Trim()).ToArray();
            var cell = (int i) => i < cells.Length ? cells[i] : "";
            return new Row(int.Parse(cells[0][1..]), [.. CodePattern().Matches(cell(1)).Select(c => c.Groups[1].Value)], cell(6), cell(7));
        })];

    static List<string> Problems(string doc, Func<string, bool> exists, IEnumerable<(string File, string Text)> sources)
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
        foreach (var (file, text) in sources)
        {
            foreach (Match tag in TagPattern().Matches(text))
            {
                var number = int.Parse(tag.Groups[1].Value);
                if (!byNumber.TryGetValue(number, out var row)) { problems.Add($"{file} is tagged H{number}, which is not on the list"); }
                else if (!row.Sites.Contains(file)) { problems.Add($"{file} is tagged H{number}, whose row does not name it"); }
            }
        }
        return problems;
    }

    static IEnumerable<(string, string)> Sources(string root) =>
        new[] { "src", "build", "tools" }.Select(d => Path.Combine(root, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Where(f => Path.GetExtension(f) is ".cs" or ".ps1" or ".psm1" or ".xaml"
                && !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(f => (Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText(f)));

    [Fact]
    public void The_update_holds_list_is_complete_owned_and_names_files_that_exist()
    {
        var root = Root;
        var doc = File.ReadAllText(Path.Combine(root, List));

        Assert.Empty(Problems(doc, site => File.Exists(Path.Combine(root, site)), Sources(root)));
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

        Assert.Empty(Problems(Doc(ok, two), exists, [("src/A.cs", "// update-hold: H1\n// update-hold: H2")]));
        Assert.Equal(["H2 has no owning issue ('')"], Problems(Doc(ok, "| H2 | `src/A.cs` | t | told | x | UA |  | | |"), exists, []));
        Assert.Equal(["H2 has no owning issue ('owner: pending')"], Problems(Doc(ok, "| H2 | `src/A.cs` | t | told | x | UA | owner: pending | | |"), exists, []));
        Assert.Equal(["H2 names src/Gone.cs, which does not exist"], Problems(Doc(ok, "| H2 | `src/Gone.cs` | t | told | x | UA | #1 | | |"), exists, []));
        Assert.Empty(Problems(Doc(ok, "| H2 | `src/Gone.cs` | t | told | x | UA | #1 | removed by #1 | |"), exists, []));
        Assert.Equal(["H2 is missing"], Problems(Doc(ok, "| H3 | `src/A.cs` | t | told | x | UA | #1 | | |"), exists, []));
        Assert.Equal(["src/B.cs is tagged H1, whose row does not name it", "src/A.cs is tagged H9, which is not on the list"],
            Problems(Doc(ok), exists, [("src/B.cs", "// update-hold: H1"), ("src/A.cs", "# update-hold: H9")]));
    }
}

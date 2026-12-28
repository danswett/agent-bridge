using System.Text.RegularExpressions;
using Xunit;

// #8419: docs/design/update-holds.md is the one list of every refusal, hold and wait in the
// update path. Every row needs an owning issue, and the files it names must
// exist unless its target is "removed"; an `update-hold: H<n>` tag in code must name a row whose
// sites include the tagged file.
public sealed partial class UpdateHoldsListTests
{
    const string List = "docs/design/update-holds.md";

    // The highest H number ever allocated. Raise it in the same change that adds a row: the list is checked through it,
    // so deleting the newest row is reported too, not only a gap below the last row left (#8720's review).
    const int Allocated = 83;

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

    static List<string> Problems(string doc, Func<string, bool> exists, IEnumerable<(string File, string Text)> sources, int allocated)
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
        var highest = byNumber.Keys.Max();
        if (highest > allocated) { problems.Add($"H{highest} is above the allocated H{allocated}: raise Allocated with the new row"); }
        problems.AddRange(Enumerable.Range(1, Math.Max(highest, allocated)).Where(n => !byNumber.ContainsKey(n)).Select(n => $"H{n} is missing"));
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

        Assert.Empty(Problems(doc, site => File.Exists(Path.Combine(root, site)), Sources(root), Allocated));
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

        Assert.Empty(Problems(Doc(ok, two), exists, [("src/A.cs", "// update-hold: H1\n// update-hold: H2")], 2));
        Assert.Equal(["H2 has no owning issue ('')"], Problems(Doc(ok, "| H2 | `src/A.cs` | t | told | x | UA |  | | |"), exists, [], 2));
        Assert.Equal(["H2 has no owning issue ('owner: pending')"], Problems(Doc(ok, "| H2 | `src/A.cs` | t | told | x | UA | owner: pending | | |"), exists, [], 2));
        Assert.Equal(["H2 names src/Gone.cs, which does not exist"], Problems(Doc(ok, "| H2 | `src/Gone.cs` | t | told | x | UA | #1 | | |"), exists, [], 2));
        Assert.Empty(Problems(Doc(ok, "| H2 | `src/Gone.cs` | t | told | x | UA | #1 | removed by #1 | |"), exists, [], 2));
        Assert.Equal(["H2 is missing"], Problems(Doc(ok, "| H3 | `src/A.cs` | t | told | x | UA | #1 | | |"), exists, [], 3));
        Assert.Equal(["src/B.cs is tagged H1, whose row does not name it", "src/A.cs is tagged H9, which is not on the list"],
            Problems(Doc(ok, two), exists, [("src/B.cs", "// update-hold: H1"), ("src/A.cs", "# update-hold: H9")], 2));
        // The newest row deleted leaves no gap below the rows left: the ratchet still reports it.
        Assert.Equal(["H2 is missing"], Problems(Doc(ok), exists, [], 2));
        Assert.Equal(["H3 is above the allocated H2: raise Allocated with the new row"],
            Problems(Doc(ok, two, "| H3 | `src/A.cs` | t | told | x | UA | #1 | | |"), exists, [], 2));
    }

    // The list sits under no_test_paths and the tags in any scanned file: each change must still run this check. So must a
    // change to a Markdown file, which some holds name as a Site (H37, H74, H77; #9178).
    [Theory]
    [InlineData("docs/design/update-holds.md")]
    [InlineData("docs/app-windows.md")]
    [InlineData("src/AgentBridge.App.Core/AutoUpdater.cs")]
    [InlineData("src/AgentBridge.App/MainWindow.xaml")]
    [InlineData("build/pack-app.ps1")]
    [InlineData("tools/AgentBridge.Quality/CiPlan.cs")]
    public void A_change_to_the_list_or_a_scanned_file_selects_the_update_holds_check(string file)
    {
        var selector = new AgentBridge.Quality.Selector(AgentBridge.Quality.Catalog.Load(Path.Combine(Root, "quality", "catalog.yml")), AgentBridge.Quality.ProjectGraph.Load(Root));

        var suite = Assert.Single(selector.Select([file], ring: 1).Suites, s => s.Suite.Id == "update-holds").Suite;
        Assert.Contains("FullyQualifiedName~UpdateHoldsListTests", suite.Command);
    }
}

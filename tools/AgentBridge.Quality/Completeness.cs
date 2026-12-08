using System.Text.RegularExpressions;
using System.Xml.Linq;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality;

sealed record Problem(string Kind, string Message);

/// <summary>
/// Keeps the catalog honest: anything that tests or runs in CI must be in it, and everything it
/// names must exist. Without this the catalog rots silently and the selector stops selecting.
/// </summary>
static class Completeness
{
    public sealed record Inputs(
        IReadOnlyList<string> SolutionProjects,
        IReadOnlyDictionary<string, IReadOnlyList<string>> WorkflowJobs,
        IReadOnlyList<string> TrackedFiles,
        string? CiWorkflow = null,
        string? FullWorkflow = null,
        IReadOnlyList<string>? MainGreenJobs = null);

    public static IReadOnlyList<Problem> Check(Catalog catalog, ProjectGraph graph, Inputs inputs)
    {
        var problems = new List<Problem>();
        var cataloged = catalog.Suites.Where(s => s.Project is not null).Select(s => s.Project!).ToHashSet(StringComparer.Ordinal);

        foreach (var folder in inputs.SolutionProjects)
            if (graph[folder]?.IsTestProject == true && !cataloged.Contains(folder))
                problems.Add(new("test-project", $"{folder} is a test project in AgentBridge.slnx, but no suite's project names it"));

        problems.AddRange(catalog.Validate(graph.CsprojCount));

        var covered = new HashSet<(string File, string Job)>();
        foreach (var suite in catalog.Suites.Where(s => !string.IsNullOrWhiteSpace(s.Where)))
            foreach (var (file, jobs) in ParseWhere(suite.Where!))
            {
                if (!inputs.WorkflowJobs.TryGetValue(file, out var actual))
                {
                    problems.Add(new("workflow-job", $"suite {suite.Id} says it runs in {file}, which isn't in .github/workflows"));
                    continue;
                }
                foreach (var job in jobs.Count == 0 ? actual : jobs)
                {
                    if (!actual.Contains(job, StringComparer.Ordinal))
                        problems.Add(new("workflow-job", $"suite {suite.Id} says it runs in {file} job {job}, which doesn't exist"));
                    covered.Add((file, job));
                }
            }
        foreach (var (file, jobs) in inputs.WorkflowJobs.OrderBy(w => w.Key, StringComparer.Ordinal))
            foreach (var job in jobs)
                if (!covered.Contains((file, job)))
                    problems.Add(new("workflow-job", $"{file} job {job} isn't named in any suite's where:"));

        // The merge waits on the FAST lane only (S2, #4104): every job main_green names is a ci.yml job, never one of full.yml's (the FULL lane never gates a merge).
        if (inputs.MainGreenJobs is { } mainGreen && inputs.WorkflowJobs.TryGetValue("ci.yml", out var fastJobs))
        {
            if (fastJobs.Contains("product-complete") && !mainGreen.Contains("product-complete"))
                problems.Add(new("main-green", "main_green must require product-complete's planned shard evidence"));
            inputs.WorkflowJobs.TryGetValue("full.yml", out var fullJobs);
            foreach (var job in mainGreen.Where(j => !fastJobs.Contains(j.Split(" (")[0], StringComparer.Ordinal)))
                problems.Add(new("main-green", fullJobs?.Contains(job.Split(" (")[0], StringComparer.Ordinal) == true
                    ? $"merge-rule.yml's main_green names {job}, a FULL-lane job (full.yml): the merge waits only on the FAST lane's jobs"
                    : $"merge-rule.yml's main_green names {job}, which is no ci.yml job"));
        }

        if (inputs.CiWorkflow is not null)
            problems.AddRange(CiPlan.Check(catalog, inputs.CiWorkflow));
        if (inputs.FullWorkflow is not null)
            problems.AddRange(FullLane.Check(catalog, inputs.FullWorkflow));

        var commands = catalog.Suites.Where(s => s.Command is not null).Select(s => s.Command!).ToList();
        foreach (var folder in PwaSpecFolders(inputs.TrackedFiles))
            if (!commands.Any(c => RunsFolder(c, folder.Path, folder.HasPlaywrightSpecs)))
                problems.Add(new("pwa-spec-folder", $"{folder.Path} holds tests, but no suite's command runs them"));

        var selector = new Selector(catalog, graph);
        foreach (var file in inputs.TrackedFiles)
            if (!selector.IsClaimed(file))
                problems.Add(new("unclaimed", $"{file} is claimed by no rule, so a change to it runs the full ring"));

        return problems;
    }

    public static IReadOnlyList<Problem> CheckRepo(string root, Catalog catalog, ProjectGraph graph)
    {
        var slnx = Path.Combine(root, "AgentBridge.slnx");
        var workflows = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var workflowDir = Path.Combine(root, ".github", "workflows");
        if (Directory.Exists(workflowDir))
            foreach (var file in Directory.EnumerateFiles(workflowDir).Where(f => f.EndsWith(".yml", StringComparison.Ordinal) || f.EndsWith(".yaml", StringComparison.Ordinal)))
                workflows[Path.GetFileName(file)] = WorkflowJobs(File.ReadAllText(file));
        var ci = Path.Combine(workflowDir, "ci.yml");
        var full = Path.Combine(workflowDir, FullLane.File);
        var mergeRule = Path.Combine(root, "quality", "merge-rule.yml");
        var guard = Path.Combine(root, ContractGuardFile);
        var tracked = ChangedFiles.Tracked(root);
        var filters = tracked
            .Where(f => (f.StartsWith(".github/", StringComparison.Ordinal) || f.StartsWith("quality/", StringComparison.Ordinal)) &&
                Path.GetExtension(f) is ".yml" or ".yaml" or ".ps1" or ".psm1" or ".json" && File.Exists(Path.Combine(root, f)))
            .Select(f => (f, File.ReadAllText(Path.Combine(root, f))));
        return [.. Check(catalog, graph, new Inputs(
            File.Exists(slnx) ? SolutionProjects(File.ReadAllText(slnx)) : [],
            workflows,
            tracked,
            File.Exists(ci) ? File.ReadAllText(ci) : null,
            File.Exists(full) ? File.ReadAllText(full) : null,
            File.Exists(mergeRule) ? MergeRuleConfig.Load(mergeRule).MainGreen.Jobs : null)),
            .. ContractGuard(File.Exists(guard) ? File.ReadAllText(guard) : null), .. ContractFilters(filters)];
    }

    internal const string ContractGuardFile = "tests/AgentBridge.Host.Tests/TypedDelivery/TypedDeliveryContractGuardTests.cs";

    // A skipped or tagged guard cannot report itself, so check, which runs on every PR, reads its source (#4791).
    internal static IEnumerable<Problem> ContractGuard(string? source)
    {
        var why = source is null ? "is missing"
            : !Regex.IsMatch(source, @"(?m)^[ \t]*\[Fact\][ \t]*\r?\n[ \t]*public void TypedDeliveryContractIsNeverSkipped\(\)") ? "lost the plain, uncommented [Fact] on TypedDeliveryContractIsNeverSkipped"
            : Regex.IsMatch(source, @"\b(?:Fact|Theory|InlineData|MemberData|ClassData)(?:Attribute)?\s*\([^\]]*\bSkip\s*=") ? "has a skipped test or data row"
            : Regex.IsMatch(source, @"\bTrait(?:Attribute)?\s*\(") ? "has a Trait, which can take it out of a ring's filter"
            : Regex.IsMatch(source, @"new SkipException|Assert\.Skip\w*\s*\(|\bSkip\.(?:If|Unless)\s*\(") ? "skips at run time"
            : Regex.IsMatch(source, @"/\*|^\s*#\s*(?:if|define)\b|\busing\s+\w+\s*=", RegexOptions.Multiline) ? "has a block comment, #if or using alias that can hide a skip"
            : null;
        if (why is not null) yield return new("contract-guard", $"{ContractGuardFile} {why}; the typed-delivery contract guard must always run (#4791).");
    }

    // A negated filter matching the guard's name drops the guard with the contract, so check reads workflow and quality/ filters.
    // A filter value from a variable with no literal assignment in the same file is left to the guard's own fail-closed scan.
    internal static IEnumerable<Problem> ContractFilters(IEnumerable<(string Path, string Text)> files)
    {
        const string guardName = "TypedDeliveryContractGuardTests.TypedDeliveryContractIsNeverSkipped";
        foreach (var (path, text) in files)
            foreach (Match filter in Regex.Matches(text, @"(?i)(?<![.\w$-])(?:FullyQualifiedName|Name|ClassName|DisplayName)\s*!\s*[=~]\s*(?<v>[^\s&|""'`),;]*)"))
            {
                var name = Regex.Match(filter.Groups["v"].Value, @"^\$(?:env:|script:|global:)?(?<n>\w+)$");
                IEnumerable<string> values = name.Success
                    ? Regex.Matches(text, @"(?im)^[ \t]*\$(?:env:|script:|global:)?" + Regex.Escape(name.Groups["n"].Value) + @"\s*=\s*(['""])(?<l>[^'""\r\n]+)\1")
                        .Select(m => m.Groups["l"].Value)
                    : [filter.Groups["v"].Value];
                if (values.Any(v => v.Length > 0 && guardName.Contains(v, StringComparison.OrdinalIgnoreCase)))
                    yield return new("contract-guard", $"{path} filters out {filter.Value}, which drops the typed-delivery contract guard (#4791).");
            }
    }

    public static IReadOnlyList<string> SolutionProjects(string slnxXml) =>
        XDocument.Parse(slnxXml).Descendants("Project")
            .Select(p => p.Attribute("Path")?.Value)
            .Where(p => p is not null)
            .Select(p => RepoPath.Folder(RepoPath.Normalize(p!)))
            .ToList();

    public static IReadOnlyList<string> WorkflowJobs(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            return [];
        return root.Children.TryGetValue(new YamlScalarNode("jobs"), out var jobs) && jobs is YamlMappingNode map
            ? map.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value!).ToList()
            : [];
    }

    /// <summary>
    /// "ci.yml product" names one job, "ci.yml spikes, s2-noise-interop" several, and
    /// "ha-contract-drift.yml" alone the whole workflow. An item that starts with another file
    /// switches to it ("dependencies.yml review, dependencies.yml audit"; ';' works too). A where
    /// that doesn't start with a workflow file is prose about a place that isn't one (secret-scan's
    /// "GitHub secret scanning ..."), so it names no jobs.
    /// </summary>
    public static IEnumerable<(string File, IReadOnlyList<string> Jobs)> ParseWhere(string where)
    {
        static bool IsWorkflow(string token) =>
            token.EndsWith(".yml", StringComparison.Ordinal) || token.EndsWith(".yaml", StringComparison.Ordinal);

        var items = where.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length == 0 || !IsWorkflow(items[0].Split(' ')[0]))
            yield break;
        string? file = null;
        var jobs = new List<string>();
        foreach (var item in items)
        {
            var space = item.IndexOf(' ');
            var first = space < 0 ? item : item[..space];
            if (IsWorkflow(first))
            {
                if (file is not null)
                    yield return (file, jobs);
                file = first;
                jobs = space < 0 ? [] : [item[(space + 1)..].Trim()];
            }
            else
                jobs.Add(item);
        }
        yield return (file!, jobs);
    }

    static IEnumerable<(string Path, bool HasPlaywrightSpecs)> PwaSpecFolders(IEnumerable<string> tracked) =>
        tracked.Where(f => f.StartsWith("pwa/test/", StringComparison.Ordinal)
                && (f.EndsWith(".spec.mjs", StringComparison.Ordinal) || f.EndsWith(".test.mjs", StringComparison.Ordinal)))
            .GroupBy(RepoPath.Folder)
            .Select(g => (g.Key, g.Any(f => f.EndsWith(".spec.mjs", StringComparison.Ordinal))))
            .OrderBy(x => x.Key, StringComparer.Ordinal);

    /// <summary>
    /// Whether a suite's command runs a test folder: it names the folder, alone or with one file
    /// glob after it (after its own "cd"), or it's a bare "playwright test", which runs every spec
    /// under pwa/test (playwright.config.mjs). "test/unit/*.test.mjs" names test/unit, not test.
    /// </summary>
    internal static bool RunsFolder(string command, string folder, bool hasPlaywrightSpecs)
    {
        var relative = folder;
        var trimmed = command.TrimStart();
        if (trimmed.StartsWith("cd ", StringComparison.Ordinal))
        {
            var end = trimmed.IndexOf("&&", StringComparison.Ordinal);
            var dir = RepoPath.Normalize(trimmed[3..(end < 0 ? trimmed.Length : end)]);
            if (folder.StartsWith(dir + "/", StringComparison.Ordinal))
                relative = folder[(dir.Length + 1)..];
        }
        // "playwright test" is a subcommand, not the folder "test".
        var words = command.Replace("playwright test", "playwright", StringComparison.Ordinal);
        if (System.Text.RegularExpressions.Regex.IsMatch(words, $"""(^|[\s"']){System.Text.RegularExpressions.Regex.Escape(relative)}(/[^/\s"']*[*.][^/\s"']*)?([\s"']|$)"""))
            return true;
        if (!hasPlaywrightSpecs)
            return false;
        var at = command.IndexOf("playwright test", StringComparison.Ordinal);
        if (at < 0)
            return false;
        var rest = command[(at + "playwright test".Length)..].TrimStart();
        return rest.Length == 0 || rest.StartsWith('#') || rest.StartsWith('-');
    }
}

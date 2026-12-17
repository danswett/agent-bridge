using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class PlanCommand
{
    const string Usage = """
          plan --base REF --head REF --jobs JOB[,JOB...] [--repo DIR] [--ring 0..4]
               [--fast-ring] [--pull-request] [--main-push] [--compare-ring1]
               [--narrow JOB[,JOB...]] [--exclude-platform PLATFORM...] [--release-train]
               [--github-output FILE] [--summary FILE]
              Plans CI jobs; appends GitHub outputs and the Markdown summary.
              Without paths or GITHUB_OUTPUT/GITHUB_STEP_SUMMARY, prints both locally.
              --release-train (with --main-push): app-installer runs only when an installer input changed.
        """;
    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly string[] Platforms = ["linux-x64", "win-x64", "win-arm64"];
    static readonly string[] Runners = ["ubuntu-latest", "windows-latest", "windows-11-arm"];
    static readonly string[] AppInputs = ["AgentBridge.slnx", "nuget.config", "global.json", "**/Directory.Build.*", "**/Directory.Packages.props"];
    // What the installers run beyond the app itself, which app (win-x64) self-tests on every push: their workflow steps, the pack,
    // channel, notice, identity and self-test scripts, and Velopack's version.
    static readonly Regex InstallerInput = new(@"^(\.github/workflows/ci\.yml|\.github/actions/arm64-foreground/.+|build/(pack-app|host-identity|app-[^/]+)\.ps1|build/notices/.+|Directory\.Packages\.props|src/AgentBridge\.App/[^/]+\.csproj)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    static string[] Split(IEnumerable<string> values) => values.SelectMany(v => Regex.Split(v, @"[,\s]+")).Where(v => v.Length > 0).ToArray();
    static bool Has(IEnumerable<string> values, string value) => values.Contains(value, StringComparer.OrdinalIgnoreCase);
    static bool WholeReason(string rule) => rule.StartsWith("global_triggers ", StringComparison.Ordinal) || rule.StartsWith("unclaimed path", StringComparison.Ordinal);

    [QualityCommand("plan", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var group in Parse(args))
            if (!options.TryAdd(group.Key, group.Value)) throw new ArgumentException($"Duplicate option {group.Key}.");
        string Need(string key) => options.TryGetValue(key, out var value) ? value[0] : throw new ArgumentException($"plan needs {key}.");
        bool Flag(string key) => options.ContainsKey(key);
        var baseRef = Need("--base");
        var head = Need("--head");
        _ = Need("--jobs");
        var jobs = Split(options["--jobs"]);
        var narrow = Split(options.GetValueOrDefault("--narrow") ?? []);
        var excluded = options.GetValueOrDefault("--exclude-platform") ?? [];
        var ring = Program.ParseRing(options.GetValueOrDefault("--ring")?.SingleOrDefault() ?? "1");
        var fast = Flag("--fast-ring");
        var compare = Flag("--compare-ring1");
        if (fast && compare) throw new ArgumentException("--compare-ring1 is for a ring-2 run, not --fast-ring.");
        if (fast) ring = 0;
        if (compare && ring <= 1) throw new ArgumentException("--compare-ring1 needs a ring-2 or later run.");
        var train = Flag("--release-train");
        if (train && !Flag("--main-push")) throw new ArgumentException("--release-train is for a --main-push plan.");
        var root = options.GetValueOrDefault("--repo")?.Single() ?? ChangedFiles.RepoRoot(Directory.GetCurrentDirectory());
        var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));
        var graph = ProjectGraph.Load(root);
        var errors = catalog.Validate(graph.CsprojCount).Where(p => p.Kind != "tier").ToArray();
        if (errors.Length > 0) throw new FormatException("quality/catalog.yml breaks its schema: " + errors[0].Message);
        var (files, mergeBase) = ChangedFiles.Since(root, baseRef, head);
        var selector = new Selector(catalog, graph);
        var selection = selector.Select(files, ring, fast ? "linux-x64" : null);
        var ci = Jobs(selection);
        var docsOnly = Flag("--pull-request") && selection.DocumentationOnly;
        var whole = !docsOnly && selection.Mode is "full" or "everything";
        var product = selection.Suites.Where(s => Has(ci.GetValueOrDefault("product") ?? [], s.Suite.Id)).ToArray();
        var projects = product.Select(s => s.Suite.Project).OfType<string>().Order(StringComparer.CurrentCultureIgnoreCase).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var productPlatforms = product.SelectMany(s => s.Suite.Platforms).ToArray();
        var os = Platforms.Where(p => (whole || Has(productPlatforms, p)) && (!fast || p == "linux-x64") && !Has(excluded, p)).Select(Runner).ToArray();
        if (os.Length == 0 && product.Length > 0) os = Platforms.Where(p => !fast || p == "linux-x64").Select(Runner).ToArray();
        var ring1 = ring > 1 && (narrow.Length > 0 || compare) ? selector.Select(files, 1) : null;
        var ring1Ci = ring1 is null ? [] : Jobs(ring1);
        var packaging = ring1 is not null && ChangedFiles.Git(root, "diff", "--name-only", "--find-renames=100%", $"{baseRef}...{head}").Split('\n', StringSplitOptions.TrimEntries).Any(f =>
            f.Equals(".github/workflows/ci.yml", StringComparison.OrdinalIgnoreCase) || f.StartsWith(".github/actions/install-trivy/", StringComparison.OrdinalIgnoreCase));
        bool Own(string job) => packaging && Has(["app-pack", "app", "app-installer"], job) || ring1!.Suites.Any(s =>
            Has(ring1Ci.GetValueOrDefault(job) ?? [], s.Suite.Id) && s.Reasons.Any(r =>
                !r.Rule.StartsWith("unclaimed path", StringComparison.Ordinal) &&
                (!r.Rule.StartsWith("global_triggers ", StringComparison.Ordinal) || Has(AppInputs, r.Rule["global_triggers ".Length..]))));
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            var runs = Has(narrow, job) && ring1 is not null ? Own(job) : ci.ContainsKey(job);
            if (Flag("--main-push") && job.Equals("product", StringComparison.OrdinalIgnoreCase) && !whole && selection.NonProductOnly) runs = false;
            if (docsOnly && Has(["product", "app-pack", "app", "app-installer"], job)) runs = false;
            if (train && job.Equals("app-installer", StringComparison.OrdinalIgnoreCase) && !files.Any(InstallerInput.IsMatch)) runs = false;
            outputs[job] = runs ? "true" : "false";
        }
        var tiers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var postMerge = selection.PostMergeJobs.Order(StringComparer.Ordinal).ToArray();
        foreach (var job in jobs) tiers[job] = postMerge.Contains(job, StringComparer.Ordinal) ? "post-merge" : "blocking";
        foreach (var name in postMerge) tiers[name] = "post-merge";
        outputs["suites"] = Serialize(selection.Suites.Select(s => s.Suite.Id).ToArray());
        outputs["test-projects"] = Serialize(projects);
        outputs["whole-solution"] = whole ? "true" : "false";
        outputs["product-os"] = Serialize(os);
        outputs["test-filter"] = ring == 0 ? string.Join('&', RingCommand.Ring0Exclusions) : "";
        outputs["tiers"] = Serialize(tiers);
        var lines = OutputLines(outputs);
        var md = new List<string> { "## What runs and why", "" };
        if (fast) md.AddRange([$"> **A draft: this run is partial.** Only the fast ring runs: ring 0's suites on Linux, in-process tests only (`{outputs["test-filter"]}`), the catalog check, and actionlint when a workflow changes. Nothing on Windows, no browsers, no CodeQL or dependency review. Marking the pull request ready for review runs ring 1: everything it selects, on every system.", ""]);
        md.Add($"Ring {ring} over {files.Count} changed file(s) from {Text($"{baseRef}..{head} (merge base {mergeBase[..Math.Min(10, mergeBase.Length)]})")}. Mode: **{selection.Mode}**.");
        if (train) md.Add("Release train: the Arm64 app legs, " + (outputs.GetValueOrDefault("app-installer") == "true" ? "" : "the installers, ") + "and publishing wait for the release dispatch" + (outputs.GetValueOrDefault("app-installer") == "true" ? "; an installer input changed, so the installers and their Arm64 packages run here." : "."));
        if (docsOnly) md.Add("Documentation-only PR: product and app shards are skipped; their existing aggregate gates still report success. Shipped project inputs and selection roots are never documentation-only.");
        md.Add($"Validation plans (reporting only): native={selection.Suites.Count(s => s.Suite.ValidationPlan == "native")}, ha-compatibility={selection.Suites.Count(s => s.Suite.ValidationPlan == "ha-compatibility")}.");
        foreach (var g in selection.Suites.SelectMany(s => s.Reasons).Where(r => WholeReason(r.Rule)).GroupBy(r => r.Rule).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            md.Add($"The whole ring runs, by {Code(g.Key)}: {Files(g.SelectMany(r => r.Files).Order(StringComparer.CurrentCultureIgnoreCase).Distinct(StringComparer.CurrentCultureIgnoreCase))}.");
        if (selection.Mode == "docs-only") md.Add("Every file is in `no_test_paths`, so only suites whose triggers name them run, and no sentinels.");
        md.AddRange(["", "| ci.yml job | Runs | Tier | Suites |", "|---|---|---|---|"]);
        foreach (var job in jobs)
        {
            var legs = postMerge.Where(p => p.StartsWith(job + " (", StringComparison.Ordinal)).ToArray();
            var tier = tiers[job] == "post-merge" ? "post-merge" : legs.Length > 0 ? "blocking; post-merge: " + string.Join(", ", legs.Select(Code)) : "blocking";
            md.Add($"| {job} | {(outputs[job] == "true" ? "yes" : "skipped")} | {tier} | {string.Join(", ", (ci.GetValueOrDefault(job) ?? []).Select(Code))} |");
        }
        md.Add("");
        if (outputs.GetValueOrDefault("product") == "true")
            md.AddRange([$"product tests {(whole ? "all of AgentBridge.slnx" : projects.Length > 0 ? string.Join(", ", projects.Select(Code)) : "no .NET test project")}, on {string.Join(", ", os)}.", ""]);
        md.AddRange(["| Suite | Status | Runs in | Why |", "|---|---|---|---|"]);
        foreach (var s in selection.Suites)
        {
            var whys = s.Reasons.Select(r => WholeReason(r.Rule) ? "the whole ring (above)" : r.Files.Count > 0 ? $"{Text(r.Rule)}: {Files(r.Files)}" : Text(r.Rule)).Distinct(StringComparer.Ordinal);
            md.Add($"| {Code(s.Suite.Id)} | {s.Suite.Status} | {(!string.IsNullOrEmpty(s.Suite.Where) ? Text(s.Suite.Where) : s.Suite.Status == "planned" ? "not built yet" : "")} | {string.Join("; ", whys)} |");
        }
        if (files.Count > 0) md.AddRange(["", $"<details><summary>{files.Count} changed file(s)</summary>", "", .. files.Select(f => "- " + Code(f)), "", "</details>"]);
        if (compare)
        {
            var prJobs = ring1Ci.Keys.Where(j => Has(jobs, j)).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
            md.AddRange(["", $"Ring 1 over the same change (what its pull request ran, mode {ring1?.Mode}): {(prJobs.Length > 0 ? string.Join(", ", prJobs.Select(Code)) : "none of the gated jobs")}."]);
        }
        Write(lines, options.GetValueOrDefault("--github-output")?.Single() ?? Environment.GetEnvironmentVariable("GITHUB_OUTPUT"), output);
        Write(md, options.GetValueOrDefault("--summary")?.Single() ?? Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"), output);
        return 0;
    }

    static Dictionary<string, List<string>> Jobs(Selection selection) => Program.JobsOf(selection).GetValueOrDefault("ci.yml")?.ToDictionary(StringComparer.Ordinal) ?? [];
    static string Runner(string platform) => Runners[Array.IndexOf(Platforms, platform)];
    static string Cell(string text) => Regex.Replace(text.Replace("|", "\\|", StringComparison.Ordinal), "\\r?\\n", " ");
    static string Text(string text) => Cell(text).Replace("*", "\\*", StringComparison.Ordinal);
    static string Code(string text) => text.Length == 0 ? "" : "`" + Cell(text) + "`";
    static string Files(IEnumerable<string> files)
    {
        var all = files.ToArray();
        return string.Join(", ", all.Take(3).Select(Code)) + (all.Length > 3 ? $" (+{all.Length - 3} more)" : "");
    }
    internal static string[] OutputLines(Dictionary<string, string> outputs)
    {
        var lines = outputs.Select(p => $"{p.Key}={p.Value}").ToArray();
        if (lines.Any(l => l.IndexOfAny(['\r', '\n']) >= 0)) throw new ArgumentException("plan output holds a line break, which would write a second output line.");
        return lines;
    }
    static void Write(IEnumerable<string> lines, string? path, TextWriter output)
    {
        if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false));
        else foreach (var line in lines) output.WriteLine(line);
    }
    static IEnumerable<KeyValuePair<string, string[]>> Parse(IReadOnlyList<string> args)
    {
        string[] flags = ["--fast-ring", "--pull-request", "--main-push", "--compare-ring1", "--release-train"];
        string[] lists = ["--jobs", "--narrow", "--exclude-platform"];
        string[] valued = ["--base", "--head", "--repo", "--ring", "--github-output", "--summary"];
        for (var i = 0; i < args.Count; i++)
        {
            var key = args[i];
            if (flags.Contains(key)) { yield return new(key, []); continue; }
            if (!lists.Contains(key) && !valued.Contains(key)) throw new ArgumentException($"Unknown plan option {key}.");
            var values = new List<string>();
            while (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && (values.Count == 0 || lists.Contains(key))) values.Add(args[++i]);
            if (values.Count == 0 || values.Any(string.IsNullOrEmpty)) throw new ArgumentException($"plan needs a value for {key}.");
            yield return new(key, values.ToArray());
        }
    }
}

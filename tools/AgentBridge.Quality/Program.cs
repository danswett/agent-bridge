using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality;

static class Program
{
    const string Usage = """
        agent-bridge-quality: test selection from quality/catalog.yml (quality/README.md §4).

          select [--ring N] [--base REF] [--head REF] [--files a,b] [--suite a,b]
                 [--platform this|any|<platform>] [--explain] [--repo DIR]
              The suites a change reaches, as JSON, or as a table with --explain. Without
              --files, the change is the diff from the merge base with --base (origin/main),
              plus uncommitted and untracked files unless --head is given.
          check [--repo DIR]
              Fails when a test project, workflow job or pwa test folder is missing from the
              catalog, a catalog project doesn't exist, a tracked file is claimed by no rule, or
              ci.yml's wiring to the plan (gated jobs, the plan's JOBS, quality-gate's and
              publish-gate's needs, the suite ids steps test for) has drifted.
          logcap-alerts [--repo DIR]
              Checks the A-LOGCAP queries, Bicep alert wiring and Built alert inventory offline.
          test-report --results DIR [--coverage-summary FILE] [--title TEXT] [--slowest N] [--repo DIR]
              Writes coverage, test-project timings, slowest tests and watchdog evidence as Markdown.
          silent-revert --base REF [--head REF] [--pr N] [--repo DIR] [--summary FILE] [--max-seconds N] [--max-lines N]
              The silent-revert guard (#4465): for every line this change deletes against its merge base,
              names the merged pull request that last changed it (git blame, the "(#N)" of the squash
              subject) and the deleted test methods. A warning only: it exits 0 once its arguments parse (what it could not do is a note; a bad option exits 2). --pr leaves out its own.
              Bounded: a hard time box (--max-seconds, 90) and line budget (--max-lines, 20000), and lines older
              than a shallow clone are reported as not checked, not blamed on its boundary commit.
          flakes --results DIR [--issues FILE] [--owner LOGIN] [--run-url URL] [--commit SHA]
                 [--plan FILE] [--summary FILE] [--dry-run]
              The flake hunt's reporter: classifies each test in DIR/<os>/run-<i>/*.trx (a TRX
              per test project, and the run's exit code in exit) as flaky, failing every run or
              passing, and plans the issues to open or comment on, given the open issues (gh
              issue list --json number,title,body,labels,author); only the hunt's own and
              --owner's count. Exits 1 when a test failed every run on some OS, or a run broke
              outside any test.
          shard-plan --results DIR --shards N --out FILE [--whole-under SECONDS]
              Generates a shard plan (quality/test-shards.json) offline from CI's TRX files (the
              coverage-<os> artifact): per-class seconds, balanced; the last shard is the remainder.
          shard-verify --plan FILE --dll TESTS.dll [--dll ...] [--max-seconds N]
              The verify-only CI gate for the shards: reads each built test assembly's methods from
              metadata alone (no test code runs) and fails unless every one runs in exactly one shard
              under VSTest's containment rule; also fails on an unreadable plan or assembly, an assembly
              with no tests, or none given. Names the offending methods.
          shard-filter --plan FILE [--of M] (--check | --project NAME --shard N)
              What test shard N of a plan (quality/test-shards.json) runs of a project: prints none,
              all, or the dotnet test --filter to use. Shard N of N is the remainder: it runs what
              no other shard lists. --check only reads the plan, and fails if it is malformed,
              ambiguous (a class in two shards) or over the filter size budget.
        """ + "\n" + MergeRuleCommand.Usage + "\n" + ReportCommand.Usage + "\n" + AbCiCapacity.Usage + "\n" + TrivyDb.Usage + "\n" + ReleaseSpacingCommand.Usage;

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static int Main(string[] args)
    {
        try
        {
            return Run(args, Console.Out);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or IOException or YamlDotNet.Core.YamlException)
        {
            Console.Error.WriteLine($"agent-bridge-quality: {e.Message}");
            return 2;
        }
    }

    internal static int Run(string[] args, TextWriter output)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            output.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }
        // Reads GitHub, not the catalog or the project graph, so it loads neither.
        if (args[0] == "merge-rule")
            return MergeRuleCommand.Run(args[1..], output, GhCli.Instance);
        if (args[0] == "report")
            return ReportCommand.Run(args[1..], output, GhCli.Instance);
        if (args[0] == "release-spacing")
            return ReleaseSpacingCommand.Run(args[1..], output);
        var options = ParseOptions(args.Skip(1));
        if (args[0] == "test-report")
            return TestReport.Run(options, output, Console.Error);
        if (args[0] == "logcap-alerts")
            return LogcapAlerts.Run(options.GetValueOrDefault("repo") ?? ChangedFiles.RepoRoot(Directory.GetCurrentDirectory()), output);
        if (args[0] == "trivy-db")
            return TrivyDb.Run(options, output);
        // The flake hunt's reporter reads test results, not the catalog, so it runs anywhere.
        if (args[0] == "flakes")
            return Flakes(options, output);
        // The silent-revert guard reads git, nothing else (#4465).
        if (args[0] == "silent-revert")
            return SilentRevert.Run(options, output);
        // The ab-ci pool's capacity check reads fetched runner and job JSON, so it runs anywhere too.
        if (args[0] == "ab-ci-capacity")
            return AbCiCapacity.Run(options, output);
        // So does the shard plan, a file (S4, #4104).
        if (args[0] == "shard-filter")
            return ShardFilter(options, output);
        if (args[0] == "shard-plan")
            return ShardPlan(options, output);
        if (args[0] == "shard-verify")
            return ShardVerify.Run(options.GetValueOrDefault("plan") ?? throw new ArgumentException("shard-verify needs --plan."),
                (options.GetValueOrDefault("dll") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries), output,
                TimeSpan.FromSeconds(int.Parse(options.GetValueOrDefault("max-seconds") ?? "120", System.Globalization.CultureInfo.InvariantCulture)));
        var root = options.GetValueOrDefault("repo") ?? ChangedFiles.RepoRoot(Directory.GetCurrentDirectory());
        var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));
        var graph = ProjectGraph.Load(root);

        switch (args[0])
        {
            case "select":
                {
                    // A catalog that breaks its own schema would select wrongly, and silently. A bad
                    // tier only ever blocks (Catalog.PostMergeJobs), so check alone reports it.
                    var schema = catalog.Validate(graph.CsprojCount).Where(p => p.Kind != "tier").ToList();
                    if (schema.Count > 0)
                        throw new FormatException("quality/catalog.yml breaks its schema; run check for the list. First: " + schema[0].Message);
                    var ring = ParseRing(options.GetValueOrDefault("ring"));
                    var platform = ParsePlatform(options.GetValueOrDefault("platform"));

                    var named = List(options.GetValueOrDefault("suite"));
                    var baseRef = options.GetValueOrDefault("base") ?? "origin/main";
                    var head = options.GetValueOrDefault("head");
                    IReadOnlyList<string> files;
                    string? mergeBase = null;
                    if (options.TryGetValue("files", out var list))
                        files = List(list);
                    else if (named.Count > 0)
                        files = [];
                    else
                        (files, mergeBase) = ChangedFiles.Since(root, baseRef, head);
                    var selection = new Selector(catalog, graph).Select(files, ring, platform, named);
                    var source = options.ContainsKey("files") ? "the files given"
                        : named.Count > 0 ? "the suites named"
                        : $"{baseRef}{(head is null ? " and the working tree" : $"..{head}")} (merge base {mergeBase?[..Math.Min(10, mergeBase.Length)]})";
                    if (options.ContainsKey("explain"))
                        Explain(selection, source, output);
                    else
                        output.WriteLine(ToJson(selection, source));
                    return 0;
                }
            case "check":
                {
                    var problems = Completeness.CheckRepo(root, catalog, graph);
                    foreach (var group in problems.GroupBy(p => p.Kind))
                    {
                        output.WriteLine($"{group.Key} ({group.Count()}):");
                        foreach (var problem in group)
                            output.WriteLine($"  {problem.Message}");
                    }
                    output.WriteLine(problems.Count == 0 ? "The catalog is complete." : $"{problems.Count} problem(s).");
                    return problems.Count == 0 ? 0 : 1;
                }
            default:
                throw new ArgumentException($"Unknown command '{args[0]}'.\n{Usage}");
        }
    }

    static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "explain", "dry-run", "check" };
    static readonly HashSet<string> Valued = new(StringComparer.Ordinal) { "ring", "base", "head", "files", "suite", "platform", "repo", "results", "issues", "run-url", "commit", "plan", "summary", "owner",
        "runners", "jobs", "max-queued", "max-wait", "min-online", "now", "project", "shard", "shards", "out", "whole-under", "pr", "max-seconds", "max-lines", "dll", "of",
        "cache-dir", "fallback-dir", "trivy", "output", "coverage-summary", "title", "slowest" };

    /// <summary>
    /// The flake hunt's reporter (quality/README.md §5): classifies every test in the hunt's TRX
    /// files, writes the summary and the issues to open or comment on, and fails when a test
    /// failed every run on some OS or a run broke outside any test. It never touches GitHub;
    /// quality/publish-flakes.ps1 carries out the plan.
    /// </summary>
    /// <summary>
    /// What one test shard runs of one project (quality/test-shards.json): prints <c>none</c>, <c>all</c> or the <c>dotnet test --filter</c> to use. <c>--check</c>
    /// only reads the plan and fails if it is malformed, ambiguous or over the filter budget.
    /// </summary>
    static int ShardFilter(Dictionary<string, string> options, TextWriter output)
    {
        string Need(string name) => options.GetValueOrDefault(name) ?? throw new ArgumentException($"shard-filter needs --{name}.");
        var plan = ShardPlanFile.Parse(File.ReadAllText(Need("plan")));
        // A CI matrix of M jobs on a plan of N shards would never run the last ones, the remainder among them: --of M turns that into a failure (#4104).
        if (options.TryGetValue("of", out var of) && int.Parse(of, System.Globalization.CultureInfo.InvariantCulture) != plan.Shards)
            throw new ArgumentException($"The plan has {plan.Shards} shards, not {of}: a matrix of {of} would never run shard {plan.Shards}, the remainder.");
        if (options.ContainsKey("check"))
        {
            output.WriteLine($"ok: {plan.Shards} shards");
            return 0;
        }
        var choice = plan.For(Need("project"), int.Parse(Need("shard"), System.Globalization.CultureInfo.InvariantCulture));
        output.WriteLine(choice.Run switch { ShardRun.None => "none", ShardRun.All => "all", _ => string.IsNullOrWhiteSpace(choice.Filter) ? "none" : choice.Filter });
        return 0;
    }

    /// <summary>Generates quality/test-shards.json from CI's TRX files (offline; S4, #4104).</summary>
    static int ShardPlan(Dictionary<string, string> options, TextWriter output)
    {
        string Need(string name) => options.GetValueOrDefault(name) ?? throw new ArgumentException($"shard-plan needs --{name}.");
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var text = ShardWeights.Generate(ShardWeights.Read(Need("results")), int.Parse(Need("shards"), inv), double.Parse(options.GetValueOrDefault("whole-under") ?? "60", inv));
        ShardPlanFile.Parse(text);
        File.WriteAllText(Need("out"), text);
        output.WriteLine($"wrote {Need("out")}");
        return 0;
    }

    static int Flakes(Dictionary<string, string> options, TextWriter output)
    {
        var results = options.GetValueOrDefault("results") ?? throw new ArgumentException("flakes needs --results DIR.");
        var hunt = FlakeHunt.Load(results);
        // No runs at all would read as a clean night. Runs that all left nothing are reported below.
        if (hunt.Runs.Count == 0 && hunt.Broken.Count == 0)
            throw new InvalidOperationException($"{results} holds no runs.");
        var verdicts = hunt.Classify();
        var open = options.TryGetValue("issues", out var issues) ? OpenIssue.Parse(File.ReadAllText(issues)) : [];
        var context = new FlakeContext(options.GetValueOrDefault("run-url") ?? "(no run)", options.GetValueOrDefault("commit") ?? "(unknown commit)", DateTimeOffset.UtcNow, options.GetValueOrDefault("owner"));
        var plan = FlakeReport.Plan(verdicts, open, context);
        var summary = FlakeReport.Summary(hunt, verdicts, plan, options.ContainsKey("dry-run"));
        if (options.TryGetValue("plan", out var planFile))
            File.WriteAllText(planFile, JsonSerializer.Serialize(plan, Json));
        if (options.TryGetValue("summary", out var summaryFile))
            File.WriteAllText(summaryFile, summary);
        output.WriteLine(summary);
        return verdicts.Any(v => v.Kinds.Contains(Verdict.Failing)) || hunt.Broken.Count > 0 ? 1 : 0;
    }

    internal static Dictionary<string, string> ParseOptions(IEnumerable<string> args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string? pending = null;
        foreach (var arg in args)
        {
            if (pending is not null)
            {
                if (arg.StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"--{pending} needs a value.");
                // Repeated --files and --suite accumulate, so a shell can pass one per argument.
                options[pending] = options.TryGetValue(pending, out var existing) && existing.Length > 0 ? existing + "," + arg : arg;
                pending = null;
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal) && Flags.Contains(arg[2..]))
                options[arg[2..]] = "";
            else if (arg.StartsWith("--", StringComparison.Ordinal) && Valued.Contains(arg[2..]))
                pending = arg[2..];
            else
                throw new ArgumentException($"Unexpected argument '{arg}'.");
        }
        if (pending is not null)
            throw new ArgumentException($"--{pending} needs a value.");
        return options;
    }

    // A misspelled platform would match no suite, and every one would be skipped as if that were
    // the plan.
    internal static string? ParsePlatform(string? value) => value switch
    {
        null or "any" => null,
        "this" => Selector.ThisPlatform(),
        _ when Catalog.PlatformNames.Contains(value, StringComparer.Ordinal) => value,
        _ => throw new ArgumentException($"--platform {value} is not a platform: use any, this, or one of {string.Join(", ", Catalog.PlatformNames)}."),
    };
    // Out of range would select nothing at all, and look like a passing plan.
    internal static int ParseRing(string? value)
    {
        if (!int.TryParse(value ?? "0", System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ring) || ring is < 0 or > 4)
            throw new ArgumentException($"--ring {value} is not a ring: rings are 0 to 4.");
        return ring;
    }

    static List<string> List(string? value) =>
        value is null ? [] : value.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    internal static string ToJson(Selection selection, string source) =>
        JsonSerializer.Serialize(new
        {
            selection.Ring,
            selection.Platform,
            Source = source,
            selection.Mode,
            selection.NonProductOnly,
            selection.DocumentationOnly,
            // The dotnet test filter for the ring as a whole, so CI's product job (a draft's fast
            // ring) leaves out what ring 0 does without a second copy of the categories.
            TestFilter = selection.Ring == 0 ? string.Join('&', RingCommand.Ring0Exclusions) : null,
            selection.Files,
            selection.Unclaimed,
            Matrix = selection.Matrix,
            Jobs = JobsOf(selection),
            PostMergeJobs = selection.PostMergeJobs.Order(StringComparer.Ordinal),
            Suites = selection.Suites.Select(s => new
            {
                s.Suite.Id,
                s.Suite.Kind,
                s.Suite.ValidationPlan,
                s.Suite.Ring,
                s.Suite.Runner,
                s.Suite.Status,
                s.Suite.Platforms,
                s.Suite.Project,
                s.Suite.Command,
                s.Suite.Where,
                // What run.ps1 runs: the command with this ring's test filter, if any.
                RunCommand = RingCommand.For(s.Suite.Command, selection.Ring),
                s.Suite.SecuritySensitive,
                Reasons = s.Reasons.Select(r => new { r.Rule, r.Files }),
            }),
            Skipped = selection.Skipped.Select(s => new { s.Suite.Id, s.Suite.ValidationPlan, s.Why }),
        }, Json);

    /// <summary>
    /// The workflow jobs the selected suites run in, by their where:, with the suites each one
    /// runs: CI's plan job skips any job not listed (quality/README.md §4.7). Read from the
    /// catalog, not kept in ci.yml as well, so moving a suite to another job moves its trigger with
    /// it. A where naming a whole workflow ("ha-contract-drift.yml") is listed as job "*".
    /// </summary>
    internal static SortedDictionary<string, SortedDictionary<string, List<string>>> JobsOf(Selection selection)
    {
        var jobs = new SortedDictionary<string, SortedDictionary<string, List<string>>>(StringComparer.Ordinal);
        foreach (var s in selection.Suites.Where(s => !string.IsNullOrWhiteSpace(s.Suite.Where)))
            foreach (var (file, names) in Completeness.ParseWhere(s.Suite.Where!))
            {
                if (!jobs.TryGetValue(file, out var byJob))
                    jobs[file] = byJob = new(StringComparer.Ordinal);
                foreach (var job in names.Count == 0 ? ["*"] : names)
                {
                    if (!byJob.TryGetValue(job, out var ids))
                        byJob[job] = ids = [];
                    if (!ids.Contains(s.Suite.Id))
                        ids.Add(s.Suite.Id);
                }
            }
        return jobs;
    }

    internal static void Explain(Selection selection, string source, TextWriter output)
    {
        output.WriteLine($"Ring {selection.Ring}{(selection.Platform is null ? ", every platform" : $", on {selection.Platform}")}. " +
            $"{selection.Files.Count} changed file(s) from {source}. Mode: {selection.Mode}.");
        // Global triggers and the fail-safe pull in every suite, so say so once rather than per row.
        static bool WholeRing(Reason r) => r.Rule.StartsWith("global_triggers ", StringComparison.Ordinal) || r.Rule == Selector.FailSafe;
        var wholeRing = selection.Suites.SelectMany(s => s.Reasons).Where(WholeRing).GroupBy(r => r.Rule)
            .Select(g => new Reason(g.Key, g.SelectMany(r => r.Files).Distinct(StringComparer.Ordinal).ToList())).ToList();
        foreach (var reason in wholeRing)
            output.WriteLine($"The whole ring runs, by {reason.Rule}: {Files(reason.Files)}");
        if (selection.Mode == "docs-only")
            output.WriteLine("Every file is in no_test_paths, so only suites whose triggers name them run, and no sentinels.");
        output.WriteLine();

        if (selection.Suites.Count == 0)
            output.WriteLine("No suites selected.");
        else
        {
            var width = Math.Max(5, selection.Suites.Max(s => s.Suite.Id.Length));
            output.WriteLine($"{"Suite".PadRight(width)}  Ring  {"Runner",-7}  {"Status",-7}  Why");
            foreach (var s in selection.Suites)
            {
                var prefix = $"{s.Suite.Id.PadRight(width)}  {s.Suite.Ring,-4}  {s.Suite.Runner,-7}  {s.Suite.Status,-7}  ";
                var whys = s.Reasons.Where(r => !WholeRing(r))
                    .Select(r => r.Files.Count == 0 ? r.Rule : $"{r.Rule}: {Files(r.Files)}")
                    .Prepend(s.Reasons.Any(WholeRing) ? "the whole ring (above)" : null)
                    .OfType<string>();
                var first = true;
                foreach (var why in whys)
                {
                    output.WriteLine((first ? prefix : new string(' ', prefix.Length)) + why);
                    first = false;
                }
            }
        }

        if (selection.Skipped.Count > 0)
        {
            output.WriteLine();
            output.WriteLine("Selected, but not on this platform:");
            var width = selection.Skipped.Max(s => s.Suite.Id.Length);
            foreach (var s in selection.Skipped)
                output.WriteLine($"  {s.Suite.Id.PadRight(width)}  {s.Why}");
        }

        if (selection.Suites.Count > 0)
        {
            output.WriteLine();
            output.WriteLine("OS matrix:");
            foreach (var (platform, ids) in selection.Matrix)
                output.WriteLine($"  {platform}: {string.Join(", ", ids)}");
        }
    }

    static string Files(IReadOnlyList<string> files)
    {
        var sb = new StringBuilder(string.Join(", ", files.Take(3)));
        if (files.Count > 3)
            sb.Append($" (+{files.Count - 3} more)");
        return sb.ToString();
    }
}

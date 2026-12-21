using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

public class CatalogTests
{
    // One of the few tests that read the live repository: the selector is only as good as its ability
    // to read the real catalog, so a schema change there must fail here, not in CI's plan job.
    [Fact]
    public void The_repository_catalog_keeps_its_schema_and_every_project_it_names_is_a_test_project()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output.");

        var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));
        var graph = ProjectGraph.Load(root);

        Assert.NotEmpty(catalog.Suites);
        Assert.Empty(catalog.Validate(graph.CsprojCount).Select(p => p.Message));
        // A perf suite's project is the benchmark or tool it runs (dotnet run), not a test project.
        Assert.All(catalog.Suites.Where(s => s.Project is not null), s => Assert.True(s.Kind == "perf" ? graph[s.Project!] is not null : graph[s.Project!]?.IsTestProject, $"{s.Id}: {s.Project}"));
    }

    // Files a CI job checks without owning them, which neither the project graph nor a folder
    // glob would reach: what generate.mjs writes and the design tests read outside design/, what
    // the dev stack links in from other spikes, the tests the AOT checks rerun, and repository
    // files .NET tests read at run time. Each once slipped past a pull request's selection
    // (#443's review).
    [Theory]
    [InlineData("src/AgentBridge.App.Core/DesignLayout.cs", "design-gen")]
    [InlineData("pwa/index.html", "design-gen")]
    [InlineData("pwa/manifest.webmanifest", "design-gen")]
    [InlineData("pwa/icons/icon-192.png", "design-gen")]
    [InlineData("src/AgentBridge.App/Assets/AgentBridge.ico", "design-gen")]
    [InlineData("pwa/app.css", "design-gen")]
    [InlineData("pwa/sw.js", "design-gen")]
    [InlineData("src/AgentBridge.App/App.xaml.cs", "design-gen")]
    [InlineData("build/pack-app.ps1", "design-gen")]
    [InlineData("docs/design/ui.md", "design-gen")]
    [InlineData("tests/AgentBridge.Host.Delivery.Tests/InjectorIntegrationTests.cs", "injector-aot")]
    [InlineData("tests/AgentBridge.Hooks.Tests/HookProcessTests.cs", "hook-aot")]
    [InlineData("docs/parity-checklist.md", "rehearsal-tool")]
    [InlineData("docs/parity.md", "rehearsal-tool")]
    [InlineData("src/AgentBridge.App/AgentBridge.App.csproj", "host")]
    [InlineData("build/pack-app.ps1", "host")]
    [InlineData("docs/protocol/vectors/signed-command.json", "host")]
    [InlineData(".github/actions/install-trivy/action.yml", "container-scan")]
    [InlineData(".github/actions/playwright-system-packages/download.sh", "playwright-apt")]
    [InlineData("tools/AgentBridge.Quality/ReleaseManifestCommand.cs", "beta-release-manifest")]
    [InlineData("tests/AgentBridge.Quality.Tests/ReleaseManifestCommandTests.cs", "beta-release-manifest")]
    [InlineData("build/app-channels.ps1", "beta-release-manifest")]
    [InlineData("tools/AgentBridge.Quality/StalePwaCommand.cs", "stale-pwa")]
    [InlineData("tests/AgentBridge.Quality.Tests/StalePwaCommandTests.cs", "stale-pwa")]
    [InlineData("tests/AgentBridge.Quality.Tests/StalePwaWorkflowTests.cs", "stale-pwa")]
    [InlineData(".github/workflows/stale-pwa.yml", "stale-pwa")]
    [InlineData("tools/AgentBridge.Quality/RedMinutesCommand.cs", "red-minutes")]
    [InlineData("tests/fixtures/red-minutes/runs.json", "red-minutes")]
    [InlineData("spikes/s2-noise-interop/dotnet/Noise.cs", "pwa-e2e")]
    [InlineData("spikes/s2-noise-interop/web/noise-p256.js", "pwa-e2e")]
    [InlineData("spikes/s6-tpm-keys/src/DeviceKeys.cs", "pwa-e2e")]
    // Embedded in App.Core for the demo the app job's self-test runs (#487).
    [InlineData("docs/protocol/examples/sessions-list.json", "app-package")]
    // The native rollback fence belongs to quality-tool; the shared Pages script tests select it through quality/**'s global trigger.
    [InlineData("tools/AgentBridge.Quality/PagesRollbackCommand.cs", "quality-tool")]
    [InlineData("quality/test-pages-workflow.ps1", "quality-tool")]
    [InlineData("tools/AgentBridge.Quality/LabNightlyGateCommand.cs", "lab-nightly")]
    [InlineData("tools/AgentBridge.Quality/LabNightlyVerdict.cs", "lab-nightly")]
    public void A_file_a_job_checks_from_outside_its_folders_selects_that_suite_in_the_repository_catalog(string file, string suite)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output.");
        var selector = new Selector(Catalog.Load(Path.Combine(root, "quality", "catalog.yml")), ProjectGraph.Load(root));

        var selection = selector.Select([file], ring: 1);

        Assert.True(File.Exists(Path.Combine(root, file)), $"{file} no longer exists; update this test");
        Assert.Contains(suite, Fixture.Ids(selection));
    }

    // What decides selection must not narrow its own: a change to the selector, its tests or the
    // catalog runs the whole ring (#487). CI's plan job also forces ring 2 for these, apart from it.
    [Theory]
    [InlineData("tools/AgentBridge.Quality/ChangedFiles.cs")]
    [InlineData("tools/AgentBridge.QualityBootstrap/Bootstrap.cs")]
    [InlineData("tests/AgentBridge.Quality.Tests/SelectorTests.cs")]
    [InlineData("quality/catalog.yml")]
    [InlineData(".github/workflows/ci.yml")]
    public void A_change_to_what_decides_selection_runs_the_whole_ring_in_the_repository_catalog(string file)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output.");
        var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));

        var selection = new Selector(catalog, ProjectGraph.Load(root)).Select([file], ring: 1);

        Assert.Equal("full", selection.Mode);
        Assert.Equal(catalog.Suites.Where(s => s.Ring <= 1).Select(s => s.Id), Fixture.Ids(selection));
    }

    [Theory]
    [InlineData("tools/lab/forms-soak/README.md")]
    [InlineData("tools/lab/forms-soak/results-first-run.md")]
    public void Archived_forms_soak_evidence_selects_link_checks_without_running_the_retired_rig(string file)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var selector = new Selector(Catalog.Load(Path.Combine(root, "quality", "catalog.yml")), ProjectGraph.Load(root));

        var selection = selector.Select([file], ring: 1);

        Assert.Equal("docs-only", selection.Mode);
        Assert.Equal(["ha-callsite-guard", "docs-links"], Fixture.Ids(selection));
        Assert.Empty(selection.Unclaimed);
    }

    [Fact]
    public void Every_linked_selector_source_is_inside_the_independent_selection_boundary()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var project = Path.Combine(root, "tools", "AgentBridge.Quality");
        var roots = Assert.Single(File.ReadLines(Path.Combine(root, ".github", "workflows", "ci.yml")),
            line => line.TrimStart().StartsWith("$roots = '", StringComparison.Ordinal)).Split('\'')[1];
        var catalog = Catalog.Load(Path.Combine(root, "quality", "catalog.yml"));
        var owners = File.ReadAllLines(Path.Combine(root, ".github", "CODEOWNERS"));
        var sensitive = MergeRuleConfig.Load(Path.Combine(root, "quality", "merge-rule.yml")).SensitivePaths.Select(path => new Glob(path, ignoreCase: true)).ToArray();
        // One key, whichever job reads it: evaluate, and the merge job, which restores the same entry.
        var evaluatorKey = Assert.Single(File.ReadLines(Path.Combine(root, ".github", "workflows", "merge-rule.yml")).Select(line => line.Trim())
            .Where(line => line.StartsWith("key: merge-rule-evaluator-", StringComparison.Ordinal)).Distinct());
        foreach (var include in XDocument.Load(Path.Combine(project, "AgentBridge.Quality.csproj")).Descendants("Compile").Attributes("Include"))
        {
            var file = Path.GetRelativePath(root, Path.GetFullPath(include.Value.Replace('\\', '/'), project)).Replace('\\', '/');
            Assert.Contains(sensitive, glob => glob.IsMatch(file));
            if (file.StartsWith("tools/AgentBridge.Quality/", StringComparison.Ordinal)) continue;
            Assert.Matches(new Regex(roots, RegexOptions.IgnoreCase), file);
            Assert.Contains(file, catalog.GlobalTriggers);
            Assert.Contains(owners, line => Regex.IsMatch(line, $"^/{Regex.Escape(file)}\\s+@danswett\\s*$"));
            // The evaluator is cached per main's exact commit, which pins every source it links (#7462).
            Assert.Contains("${{ steps.main.outputs.sha }}", evaluatorKey, StringComparison.Ordinal);
        }
    }

    // The folder's tests are mostly partials of classes named for other things, so "TypedDelivery" alone
    // matched 20 of its 125 and the suite its triggers select skipped the rest.
    [Fact]
    public void The_typed_delivery_suite_filter_names_every_test_class_in_its_folder()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var suite = Assert.Single(Catalog.Load(Path.Combine(root, "quality", "catalog.yml")).Suites, s => s.Id == "typed-delivery-contract");
        var terms = Regex.Matches(suite.Command ?? "", @"FullyQualifiedName~([^|""]+)").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(terms);
        var classes = Directory.EnumerateFiles(Path.Combine(root, "tests", "AgentBridge.Host.Tests", "TypedDelivery"), "*.cs")
            .SelectMany(file =>
            {
                var text = File.ReadAllText(file);
                var ns = Regex.Match(text, @"(?m)^namespace\s+([\w.]+)\s*;");
                return Regex.Matches(text, @"\bclass\s+(\w+Tests)\b").Select(m => (ns.Success ? ns.Groups[1].Value + "." : "") + m.Groups[1].Value + ".");
            })
            .Distinct().ToList();
        Assert.NotEmpty(classes);
        var unmatched = classes.Where(c => !terms.Any(t => c.Contains(t, StringComparison.Ordinal))).ToList();
        Assert.Empty(unmatched);
    }

    [Fact]
    public void A_catalog_with_no_suites_is_refused_since_nothing_could_ever_be_selected()
    {
        var problem = Assert.Single(Catalog.Parse("sutes:\n  - id: a\n").Validate(_ => 1));

        Assert.Equal("the catalog lists no suites", problem.Message);
    }

    [Fact]
    public void Only_exact_tier_jobs_in_a_post_merge_suites_where_are_post_merge_and_an_unknown_tier_stays_blocking()
    {
        static string Suite(string id, string where, string tier) => $"""
              - id: {id}
                validation_plan: native
                kind: ui
                ring: 1
                select: always
                platforms: [browser]
                runner: hosted
                command: see ci.yml
                where: ci.yml {where}
                status: exists
            {tier}
            """ + "\n";
        var catalog = Catalog.Parse("suites:\n" + string.Concat(
            Suite("ui", "pwa-ui", "    tier: post-merge\n    tier_jobs: [pwa-ui (webkit 1/3), app (win-arm64)]"),
            Suite("e2e", "pwa-e2e, light", "    tier: post-merge\n    tier_jobs: [pwa-e2e]"),
            Suite("typo", "spikes", "    tier: post_merge\n    tier_jobs: [spikes]"),
            Suite("bare", "product", "    tier: post-merge"),
            Suite("plain", "app", "    tier: blocking")));

        Assert.Equal(["pwa-e2e", "pwa-ui (webkit 1/3)"], catalog.PostMergeJobs().Order(StringComparer.Ordinal));
        Assert.Equal([
            "tier: suite ui names tier job 'app (win-arm64)', which isn't a ci.yml job in its where",
            "tier: suite typo has tier 'post_merge', not one of blocking, post-merge, so it counts as blocking",
            "tier: suite typo names tier_jobs but isn't tier post-merge",
            "tier: suite bare is tier post-merge but names no tier_jobs",
        ], catalog.Validate(_ => 1).Select(p => $"{p.Kind}: {p.Message}"));
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("null")]
    [InlineData("''")]
    public void Scheduling_only_names_must_belong_to_the_suites_ci_jobs_and_never_grant_exemptions(string invalid)
    {
        var catalog = Catalog.Parse(Fixture.CatalogYaml.Replace("where: ci.yml ha-integration",
            $"where: ci.yml ha-integration\n    schedule_after_merge: [ha-integration, {invalid}]", StringComparison.Ordinal));
        Assert.Empty(catalog.PostMergeJobs());
        Assert.Contains(catalog.Validate(_ => 1), p => p.Kind == "schema"
            && p.Message.Contains("schedule_after_merge job '", StringComparison.Ordinal));
    }

    [Fact]
    public void A_catalog_that_lists_a_suite_twice_is_refused()
    {
        var yaml = "suites:\n  - id: a\n    ring: 0\n  - id: a\n    ring: 1\n";

        var error = Assert.Throws<FormatException>(() => Catalog.Parse(yaml));

        Assert.Contains("'a'", error.Message);
    }
}

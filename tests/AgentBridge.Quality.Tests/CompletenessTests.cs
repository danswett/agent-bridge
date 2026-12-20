namespace AgentBridge.Quality.Tests;

public class CompletenessTests
{
    static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Workflows = new Dictionary<string, IReadOnlyList<string>>
    {
        ["ci.yml"] = ["product", "ha-integration"],
    };

    static IReadOnlyList<Problem> Check(
        IReadOnlyList<string>? solution = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? workflows = null,
        IReadOnlyList<string>? tracked = null,
        ProjectGraph? graph = null,
        IReadOnlyList<string>? mainGreen = null) =>
        Completeness.Check(Fixture.Catalog(), graph ?? Fixture.Graph(), new Completeness.Inputs(
            solution ?? ["src/Protocol", "tests/Protocol.Tests"],
            workflows ?? Workflows,
            tracked ?? [],
            MainGreenJobs: mainGreen));

    [Fact]
    public void The_fixture_catalog_is_complete_so_each_test_below_shows_one_gap()
    {
        Assert.Empty(Check());
    }

    // A skipped guard cannot report its own Skip or Category trait, so check reads its source (#4791).
    [Fact]
    public void A_skipped_or_tagged_typed_delivery_guard_fails_check()
    {
        var guard = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), Completeness.ContractGuardFile));
        Assert.Empty(Completeness.ContractGuard(guard));
        var fact = new System.Text.RegularExpressions.Regex(@"\[Fact\](?=\s*public void TypedDeliveryContractIsNeverSkipped\(\))");
        foreach (var bad in new[] { fact.Replace(guard, "[Fact(Skip = \"red on main\")]"), fact.Replace(guard, ""), fact.Replace(guard, "// [Fact]"),
            guard.Replace("public sealed class", "[Trait(\"Category\", \"Slow\")]\npublic sealed class", StringComparison.Ordinal),
            guard.Replace("public sealed class", "[Xunit.TraitAttribute(\"Category\", \"Process\")]\npublic sealed class", StringComparison.Ordinal),
            guard.Replace("[Theory]", "[Theory(Skip = \"x\")]", StringComparison.Ordinal),
            guard.Replace("[Theory]", "[Xunit.TheoryAttribute(Skip = \"x\")]", StringComparison.Ordinal),
            guard.Replace("Assert.NotEmpty(ContractMethods());", "Skip.If(true);\n        Assert.NotEmpty(ContractMethods());", StringComparison.Ordinal),
            guard.Replace("using Xunit;", "using Xunit;\nusing RingTag = Xunit.TraitAttribute;", StringComparison.Ordinal),
            fact.Replace(guard, "/* [Fact]").Replace("    [Theory]", "*/\n    [Theory]", StringComparison.Ordinal), null })
            Assert.Single(Completeness.ContractGuard(bad), p => p.Kind == "contract-guard");
    }

    // A filter matching the guard's own name drops the guard with the contract, so it can never report itself.
    [Theory]
    [InlineData("run: dotnet test --filter \"FullyQualifiedName!~TypedDelivery\"", true)]
    [InlineData("$exclude = \"Name!=TypedDeliveryContractIsNeverSkipped\"", true)]
    [InlineData("$t = 'Contract'\n$exclude = \"FullyQualifiedName!~$t\"", true)]
    [InlineData("$test = 'DiscoveryTests.Windows_names_the_process'\n$exclude = \"FullyQualifiedName!=$test\"", false)]
    [InlineData("if: github.event_name != 'push'", false)]
    public void A_filter_that_drops_the_typed_delivery_guard_fails_check(string text, bool fails) =>
        Assert.Equal(fails, Completeness.ContractFilters([("quality/run.ps1", text)]).Any(p => p.Kind == "contract-guard"));

    // The typed-delivery ring runs FullyQualifiedName~TypedDelivery over tests/AgentBridge.Host.Tests/TypedDelivery/**, and only
    // TypedDeliveryContract[Guard]Tests are never retried or skipped (#4791): a case there in another class slips both (#9007).
    // These classes ran there before the guard; the list only shrinks.
    static readonly string[] OutsideTypedDeliveryFilter = ["AgentLiteDeliveryTests", "AuditStorageBoundTests", "DeliveryLaneSchedulerTests",
        "MailboxActivationTests", "MailboxDeliveryTests", "PersonReplyMailboxTests"];

    [Fact]
    public void Every_typed_delivery_test_is_in_the_ring_filter_and_every_contract_case_is_never_retried()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        Assert.Contains("--filter \"FullyQualifiedName~TypedDelivery\"", File.ReadAllText(Path.Combine(root, "quality", "catalog.yml")), StringComparison.Ordinal);
        var folder = Path.Combine(root, "tests", "AgentBridge.Host.Tests", "TypedDelivery");
        var files = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText(f))).ToList();
        Assert.Empty(TypedDeliveryEscapes(files));
        // Each listed class still runs there and still misses the filter: one moved out or renamed in comes off the list.
        var tests = files.SelectMany(f => TypedDeliveryTests(f.Item2)).ToList();
        Assert.All(OutsideTypedDeliveryFilter, c => Assert.Contains(tests, t => t.Class == c));
        Assert.All(OutsideTypedDeliveryFilter, c => Assert.DoesNotContain(tests, t => t.Class == c && (t.Space + c).Contains("TypedDelivery", StringComparison.Ordinal)));

        Assert.Single(TypedDeliveryEscapes([("New.cs", "public sealed class NewTests\n{\n    [Fact]\n    public void Delivers() { }\n}\n")]));
        Assert.Single(TypedDeliveryEscapes([("New.cs", "public sealed partial class DeliveryLaneSchedulerTests\n{\n    [Theory, InlineData(1)]\n    public async Task Contract_holds(int n) { }\n}\n")]));
        Assert.Empty(TypedDeliveryEscapes([("New.cs", "namespace AgentBridge.Host.Tests.TypedDelivery;\n\npublic sealed class NewTests\n{\n    [Fact]\n    public void Delivers() { }\n}\n")]));
        Assert.Empty(TypedDeliveryEscapes([("New.cs", "public sealed partial class RootTests\n{\n    [Fact]\n    public void TypedDelivery_delivers() { }\n}\n")]));
    }

    static IEnumerable<(string Space, string Class, string Method)> TypedDeliveryTests(string source)
    {
        var space = System.Text.RegularExpressions.Regex.Match(source, @"(?m)^namespace\s+(?<n>[\w.]+)\s*;") is { Success: true } n ? n.Groups["n"].Value + "." : "";
        var classes = System.Text.RegularExpressions.Regex.Matches(source, @"(?m)^(?:\w+\s+)*class\s+(?<c>\w+)");
        foreach (System.Text.RegularExpressions.Match test in System.Text.RegularExpressions.Regex.Matches(source,
            @"\[\s*(?:Xunit\.)?\w*(?:Fact|Theory)(?:Attribute)?\b[^\]]*\](?:\s*\[[^\]]*\])*\s*(?:(?:public|internal|private|static|async)\s+)*[\w<>?]+\s+(?<m>\w+)\s*\("))
        {
            var owner = classes.LastOrDefault(c => c.Index < test.Index)?.Groups["c"].Value ?? "";
            yield return (space, owner, test.Groups["m"].Value);
        }
    }

    static IEnumerable<string> TypedDeliveryEscapes(IEnumerable<(string Path, string Text)> files)
    {
        foreach (var (path, text) in files)
            foreach (var (space, type, method) in TypedDeliveryTests(text))
            {
                if (!(space + type).Contains("TypedDelivery", StringComparison.Ordinal) && !OutsideTypedDeliveryFilter.Contains(type))
                    yield return $"{path}: {type}.{method} is outside the ring's FullyQualifiedName~TypedDelivery filter";
                else if (method.StartsWith("Contract", StringComparison.Ordinal) && type is not ("TypedDeliveryContractTests" or "TypedDeliveryContractGuardTests"))
                    yield return $"{path}: {type}.{method} is a contract case outside TypedDeliveryContractTests, so it may be retried or skipped (#4791)";
            }
    }

    // The merge waits on the FAST lane only (S2, #4104): main_green's jobs are ci.yml's, never a FULL-lane job of full.yml.
    static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> TwoLanes = new Dictionary<string, IReadOnlyList<string>>
    {
        ["ci.yml"] = ["product", "ha-integration"],
        ["full.yml"] = ["trigger", "pwa-ui", "full-gate"],
    };

    [Fact]
    public void Main_green_may_name_ci_yml_jobs_by_job_or_display_name_and_nothing_is_read_without_it()
    {
        var clean = Check(workflows: TwoLanes, mainGreen: ["product", "product (ubuntu-latest)", "ha-integration"]).Where(p => p.Kind == "main-green");
        var unread = Check(workflows: TwoLanes).Where(p => p.Kind == "main-green");

        Assert.Empty(clean);
        Assert.Empty(unread);
    }

    [Fact]
    public void Main_green_naming_a_full_lane_job_or_one_no_workflow_has_is_reported()
    {
        var problems = Check(workflows: TwoLanes, mainGreen: ["product", "pwa-ui (chromium 1/3)", "full-gate", "ghost"]).Where(p => p.Kind == "main-green").Select(p => p.Message);

        Assert.Equal([
            "merge-rule.yml's main_green names pwa-ui (chromium 1/3), a FULL-lane job (full.yml): the merge waits only on the FAST lane's jobs",
            "merge-rule.yml's main_green names full-gate, a FULL-lane job (full.yml): the merge waits only on the FAST lane's jobs",
            "merge-rule.yml's main_green names ghost, which is no ci.yml job",
        ], problems);
    }

    [Fact]
    public void A_test_project_in_the_solution_that_no_suite_names_is_reported()
    {
        var graph = new ProjectGraph(Fixture.Graph().Projects.Append(Project.Create("tests/New.Tests", isTestProject: true)).Append(Project.Create("tests/Echo")));

        var problems = Check(solution: ["tests/Protocol.Tests", "tests/New.Tests", "tests/Echo"], graph: graph);

        var problem = Assert.Single(problems);
        Assert.Equal("test-project", problem.Kind);
        Assert.StartsWith("tests/New.Tests", problem.Message);
    }

    [Fact]
    public void A_workflow_job_no_suite_names_is_reported_and_a_bare_file_covers_all_its_jobs()
    {
        var problems = Check(workflows: new Dictionary<string, IReadOnlyList<string>>
        {
            ["ci.yml"] = ["product", "ha-integration", "publish"],
        });

        Assert.Equal(["ci.yml job publish isn't named in any suite's where:"], problems.Select(p => p.Message));
        Assert.Equal([("drift.yml", 0)], Completeness.ParseWhere("drift.yml").Select(w => (w.File, w.Jobs.Count)));
        Assert.Equal(["spikes", "s4-relay"], Completeness.ParseWhere("ci.yml spikes, s4-relay").Single().Jobs);
    }

    [Fact]
    public void A_where_can_switch_workflow_files_and_one_that_names_no_workflow_is_prose()
    {
        var parsed = Completeness.ParseWhere("dependencies.yml review, dependencies.yml audit; relay.yml build, staging")
            .Select(w => $"{w.File}: {string.Join(" ", w.Jobs)}");

        Assert.Equal(["dependencies.yml: review", "dependencies.yml: audit", "relay.yml: build staging"], parsed);
        Assert.Empty(Completeness.ParseWhere("GitHub secret scanning with push protection (a repository setting, not a workflow job)"));
    }

    [Fact]
    public void A_where_that_names_a_job_that_doesnt_exist_is_reported()
    {
        var problems = Check(workflows: new Dictionary<string, IReadOnlyList<string>> { ["ci.yml"] = ["product"] });

        Assert.Equal(["suite ha-integration says it runs in ci.yml job ha-integration, which doesn't exist"], problems.Select(p => p.Message));
    }

    [Fact]
    public void A_catalog_project_folder_must_hold_exactly_one_csproj()
    {
        var none = new ProjectGraph(Fixture.Graph().Projects.Where(p => p.Folder != "tests/Transport.Tests"));
        var two = new ProjectGraph(Fixture.Graph().Projects.Append(Project.Create("tests/Transport.Tests", isTestProject: true)));

        Assert.Equal(["suite transport names project tests/Transport.Tests, which holds no .csproj files, not one"], Check(graph: none).Select(p => p.Message));
        Assert.Equal(["suite transport names project tests/Transport.Tests, which holds 2 .csproj files, not one"], Check(graph: two).Select(p => p.Message));
    }

    [Fact]
    public void Every_suite_needs_the_required_fields_with_known_values()
    {
        var catalog = Catalog.Parse("""
            suites:
              - id: bare
              - id: odd
                kind: vibes
                ring: 7
                select: sometimes
                platforms: [win-x64, amiga]
                runner: cloud
                status: done
                project: tests/Protocol.Tests
            """);

        var problems = catalog.Validate(Fixture.Graph().CsprojCount).Select(p => p.Message);

        Assert.Equal([
            "suite bare has no kind", "suite bare has no ring", "suite bare has no select", "suite bare has no validation_plan", "suite bare has no platforms",
            "suite bare has no runner", "suite bare has no status",
            "suite odd has kind 'vibes', not one of unit, component, process, integration, e2e, live, ui, perf, security, a11y, static, packaging",
            "suite odd has ring 7, not 0 to 4",
            "suite odd has select 'sometimes', not one of affected, always",
            "suite odd has no validation_plan",
            "suite odd has platform 'amiga', not one of win-x64, win-arm64, linux-x64, linux-arm64, macos-arm64, ios-sim, ios-device, browser",
            "suite odd has runner 'cloud', not one of local, hosted, lab, staging, device",
            "suite odd has status 'done', not one of exists, partial, planned",
        ], problems);
    }

    [Theory]
    [InlineData("hosted", "command: x", "suite s exists on a hosted runner but has no where")]
    [InlineData("hosted", "where: ci.yml product", "suite s exists but has no command")]
    [InlineData("lab", "command: x", null)]
    [InlineData("staging", "command: x", null)]
    [InlineData("device", "command: x", null)]
    public void An_existing_suite_needs_a_command_and_a_where_unless_a_person_runs_it(string runner, string field, string? problem)
    {
        var catalog = Catalog.Parse($"""
            suites:
              - id: s
                validation_plan: native
                kind: e2e
                ring: 3
                select: always
                platforms: [linux-x64]
                runner: {runner}
                status: exists
                {field}
            """);

        var problems = catalog.Validate(_ => 1).Select(p => p.Message);

        Assert.Equal(problem is null ? [] : [problem], problems);
    }

    [Fact]
    public void An_affected_suite_with_neither_project_nor_triggers_is_reported()
    {
        var catalog = Catalog.Parse("""
            suites:
              - id: orphan
                validation_plan: native
                kind: unit
                ring: 1
                select: affected
                platforms: [macos-arm64]
                runner: hosted
                status: planned
            """);

        var problem = Assert.Single(catalog.Validate(_ => 1));

        Assert.Equal("suite orphan is select: affected with neither project nor triggers, so nothing can select it", problem.Message);
    }

    [Fact]
    public void A_pwa_test_folder_that_no_command_runs_is_reported()
    {
        var problems = Check(tracked: [
            "pwa/test/answer.spec.mjs",       // run by the bare "playwright test"
            "pwa/test/unit/a.test.mjs",       // named by pwa-unit's command
            "pwa/test/visual/b.test.mjs",
        ]);

        Assert.Equal(["pwa/test/visual holds tests, but no suite's command runs them"], problems.Select(p => p.Message));
    }

    [Theory]
    [InlineData("cd pwa && node --test \"test/unit/*.test.mjs\"", "pwa/test/unit", false, true)]
    [InlineData("cd pwa && node --test \"test/unit/*.test.mjs\"", "pwa/test", false, false)]
    [InlineData("cd pwa && npx playwright test test/e2e   # through the relay", "pwa/test/e2e", true, true)]
    [InlineData("cd pwa && npx playwright test test/e2e   # through the relay", "pwa/test", true, false)]
    [InlineData("cd pwa && npx playwright test   # Chromium and WebKit", "pwa/test", true, true)]
    [InlineData("cd pwa && npx playwright test   # Chromium and WebKit", "pwa/test/unit", false, false)]
    public void A_command_runs_a_test_folder_only_by_naming_it_or_as_a_bare_playwright_run(string command, string folder, bool hasSpecs, bool runs) =>
        Assert.Equal(runs, Completeness.RunsFolder(command, folder, hasSpecs));

    [Fact]
    public void A_tracked_file_no_rule_claims_is_reported()
    {
        var problems = Check(tracked: ["README.md", "pwa/app.css", "src/Host/Program.cs", "LICENSE"]);

        Assert.Equal(["LICENSE is claimed by no rule, so a change to it runs the full ring"], problems.Select(p => p.Message));
    }

    [Fact]
    public void Ci_workflow_wiring_is_part_of_the_check_when_ci_yml_exists()
    {
        var problems = Completeness.Check(Fixture.Catalog(), Fixture.Graph(), new Completeness.Inputs(
            ["src/Protocol", "tests/Protocol.Tests"], Workflows, [], CiWorkflow: "jobs:\n  product:\n    runs-on: ubuntu-latest\n"));

        Assert.Equal([(CiPlan.Kind, "ci.yml has no plan job")], problems.Select(p => (p.Kind, p.Message)));
    }

    [Fact]
    public void Workflow_jobs_and_solution_projects_are_read_from_their_files()
    {
        var jobs = Completeness.WorkflowJobs("""
            name: CI
            on: { push: { branches: [main] } }
            jobs:
              product:
                runs-on: ubuntu-latest
                steps: [{ run: echo }]
              pwa:
                runs-on: ubuntu-latest
            """);
        var projects = Completeness.SolutionProjects("""
            <Solution><Folder Name="/tests/"><Project Path="tests/A.Tests/A.Tests.csproj" /></Folder></Solution>
            """);

        Assert.Equal(["product", "pwa"], jobs);
        Assert.Equal(["tests/A.Tests"], projects);
    }
}

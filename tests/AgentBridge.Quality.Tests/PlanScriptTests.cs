using System.Diagnostics;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

[Trait("Category", "Process")]
public class PlanScriptTests
{
    // The installer rows each start the native workflow step, and a class runs its tests one after
    // another: four nested classes (each its own xUnit collection, so they run in parallel) hold every row once,
    // in its order, under the same method name (#2454). Each repeats the class's Process trait, which nesting drops.
    [Trait("Category", "Process")]
    public sealed class Installer1
    {
        [Theory]
        [InlineData("pull_request", ".github/workflows/merge-rule.yml", false, true)]
        [InlineData("pull_request", "quality/merge-rule.yml", false, true)]
        [InlineData("pull_request", ".github/workflows/ci.yml", true, true)]
        [InlineData("pull_request", "src/AgentBridge.App/View.cs", true, true)]
        [InlineData("pull_request", "build/pack-app.ps1", true, true)]
        [InlineData("pull_request", "Directory.Build.props", true, true)]
        [InlineData("pull_request", ".github/actions/install-trivy/action.yml", true, true)]
        public Task The_workflows_plan_selects_the_installer_only_with_its_app_input(
            string eventName, string changed, bool packages, bool wholeRing) =>
            CheckPlan(eventName, changed, packages, wholeRing);
    }

    [Trait("Category", "Process")]
    public sealed class Installer2
    {
        [Theory]
        [InlineData("push", "docs/guide.md", false, false)]
        [InlineData("push", "docs/guide.md", false, true)]
        [InlineData("push", ".github/workflows/merge-rule.yml", false, true)]
        [InlineData("push", ".github/CODEOWNERS", false, true)]
        [InlineData("push", "quality/merge-rule.yml", false, true)]
        [InlineData("push", ".github/workflows/ci.yml", true, true)]
        public Task The_workflows_plan_selects_the_installer_only_with_its_app_input(
            string eventName, string changed, bool packages, bool wholeRing) =>
            CheckPlan(eventName, changed, packages, wholeRing);
    }

    [Trait("Category", "Process")]
    public sealed class Installer3
    {
        [Theory]
        [InlineData("push", "src/AgentBridge.App/View.cs", true, false)]
        [InlineData("push", "src/AgentBridge.App/View.cs", true, true)]
        [InlineData("push", "build/pack-app.ps1", true, true)]
        [InlineData("push", "Directory.Build.props", true, true)]
        [InlineData("push", ".github/actions/install-trivy/action.yml", true, true)]
        [InlineData("push", "tests/Example.Tests/Test.cs", false, false)]
        public Task The_workflows_plan_selects_the_installer_only_with_its_app_input(
            string eventName, string changed, bool packages, bool wholeRing) =>
            CheckPlan(eventName, changed, packages, wholeRing);
    }

    [Trait("Category", "Process")]
    public sealed class Installer4
    {
        [Theory]
        [InlineData("push", "tests/Example.Tests/Shared.cs", true, false)]
        [InlineData("pull_request", "tests/Example.Tests/Test.cs", false, false)]
        [InlineData("push", "tests/AgentBridge.Quality.Tests/Test.cs", false, true)]
        [InlineData("push", "docs/protocol/examples/demo.json", true, false)]
        [InlineData("push", "unknown/input.txt", false, true)]
        [InlineData("workflow_dispatch", ".github/workflows/merge-rule.yml", true, true)]
        public Task The_workflows_plan_selects_the_installer_only_with_its_app_input(
            string eventName, string changed, bool packages, bool wholeRing) =>
            CheckPlan(eventName, changed, packages, wholeRing);
    }
    [Theory]
    [InlineData("docs/nested/guide.md", true, false)]
    [InlineData("docs/nested/diagram.svg", true, false)]
    [InlineData("docs/protocol/contract.md", false, true)]
    [InlineData("docs/protocol/vectors/demo.json", false, true)]
    [InlineData("docs/fleet-load-limits.json", false, false)]
    [InlineData("docs/design/session-details.json", false, false)]
    [InlineData("pwa/README.md", true, false)]
    [InlineData("src/AgentBridge.App/README.md", false, true)]
    [InlineData("tests/Example.Tests/README.md", false, false)]
    [InlineData("quality/README.md", false, false)]
    [InlineData("docs/protocol/examples/demo.json", false, true)]
    public Task Only_documentation_PRs_skip_product_and_packaging_not_shipped_or_selection_inputs(string path, bool docsOnly, bool packages) =>
        CheckPlan("pull_request", path, packages, path.StartsWith("quality/", StringComparison.Ordinal), docsOnly: docsOnly);

    [Fact]
    public Task Documentation_mixed_with_product_code_keeps_the_PR_product_and_packaging_jobs() =>
        CheckPlan("pull_request", "docs/nested/guide.md", true, false, anotherFile: "src/AgentBridge.App/View.cs");

    [Fact]
    public Task A_test_and_code_change_cannot_skip_main_product() =>
        CheckPlan("push", "tests/Example.Tests/Test.cs", true, false, anotherFile: "src/AgentBridge.App/View.cs");

    [Theory]
    [InlineData("docs/guide.md")]
    [InlineData("tests/Example.Tests/Test.cs")]
    public Task A_green_but_unpublished_app_change_is_carried_by_the_next_main_head(string changed) =>
        CheckPlan("push", changed, true, false, unpaidApp: true);

    [Fact]
    public void The_planner_can_read_check_annotations_without_write_permissions()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var permissions = (YamlMappingNode)((YamlMappingNode)jobs["plan"])["permissions"];

        Assert.Contains(new YamlScalarNode("checks"), permissions.Children.Keys);
        Assert.Equal("read", permissions["checks"].ToString());
        Assert.All(permissions.Children.Values, permission => Assert.Equal("read", permission.ToString()));
    }

    [Theory]
    [InlineData("windows-latest", true)]
    [InlineData("windows-11-arm", true)]
    [InlineData("ubuntu-latest", false)]
    public void Both_Windows_product_legs_use_the_same_bounded_retry_without_waiving_failure(string os, bool retry)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var steps = ((YamlSequenceNode)((YamlMappingNode)jobs["product"])["steps"]).Children.Cast<YamlMappingNode>();
        var windows = steps.Single(s => s.Children.TryGetValue("run", out var run) && run.ToString().Contains("product-test-retry --target", StringComparison.Ordinal));
        var coverage = steps.Single(s => s.Children.TryGetValue("name", out var name) && name.ToString() == "dotnet test, with coverage and per-test times");
        var context = new Dictionary<string, string?> { ["env.DOTNET_TARGET"] = "selected.slnf", ["matrix.os"] = os };
        Assert.Equal(retry, MergeRuleTests.IfExpression.Evaluate(windows["if"].ToString(), context));
        Assert.Equal(!retry, MergeRuleTests.IfExpression.Evaluate(coverage["if"].ToString(), context));
        Assert.Matches(@"product-test-retry --target[^\r\n]+\r?\n\s*exit \$LASTEXITCODE", windows["run"].ToString());
        Assert.DoesNotContain(". ./quality/product-test-retry.ps1", windows["run"].ToString(), StringComparison.Ordinal);
        Assert.False(windows.Children.ContainsKey("continue-on-error"));
    }

    [Theory]
    [InlineData("docs/guide.md", false)]
    [InlineData("docs/guide.md", true)]
    [InlineData(".github/workflows/merge-rule.yml", false)]
    [InlineData(".github/workflows/merge-rule.yml", true)]
    public Task A_push_without_a_proven_base_packages_an_earlier_untested_app_change(
        string changed, bool runsUnreadable) => CheckPlan("push", changed, true, true, runsUnreadable);

    // The daily run (#2567) has no base to prove: the whole ring, the app jobs and product's windows-11-arm leg included.
    [Fact]
    public Task A_scheduled_run_on_main_is_the_whole_ring_with_the_Arm64_legs() => CheckPlan("schedule", "docs/guide.md", true, true, runsUnreadable: false);

    // Design §3.10: on the release train a push owes no release debt, and runs the installers only for their own inputs.
    [Theory]
    [InlineData("src/AgentBridge.App/View.cs", true, false, false)]
    [InlineData("build/pack-app.ps1", true, true, true)]
    [InlineData(".github/workflows/ci.yml", true, true, true)]
    [InlineData(".github/workflows/merge-rule.yml", false, true, false)]
    public Task A_release_train_push_runs_the_installers_only_for_their_inputs(string changed, bool packages, bool wholeRing, bool installer) =>
        CheckPlan("push", changed, packages, wholeRing, train: true, installer: installer);

    [Fact]
    public Task A_release_train_push_owes_no_release_debt() => CheckPlan("push", "docs/guide.md", false, false, unpaidApp: true, train: true);

    // #8282 slice 1: a merge-queue group runs the fast ring (ring 0, Linux, in-process tests) from the group's base, even when
    // it touches what decides selection: each pull request in it already passed its own ring. It asks GitHub for no run history.
    [Theory]
    [InlineData("src/AgentBridge.App/View.cs")]
    [InlineData(".github/workflows/ci.yml")]
    public async Task A_merge_group_runs_the_fast_ring_from_the_groups_base(string changed)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var workflow = (YamlMappingNode)stream.Documents[0].RootNode;
        var jobs = (YamlMappingNode)workflow["jobs"];
        var plan = (YamlMappingNode)jobs["plan"];
        var steps = ((YamlSequenceNode)plan["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        YamlMappingNode Step(string id) => steps.Single(s => s.Children.TryGetValue("id", out var v) && v.ToString() == id);
        var whole = Step("whole-ring");
        var select = Step("select");

        Assert.Equal("[checks_requested]", "[" + string.Join(',', (YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)workflow["on"])["merge_group"])["types"]) + "]");
        Assert.Equal("${{ github.event.merge_group.base_sha }}", ((YamlMappingNode)whole["env"])["MERGE_BASE"].ToString());
        var group = new Dictionary<string, string?> { ["github.event_name"] = "merge_group", ["github.ref"] = "refs/heads/gh-readonly-queue/main/pr-1-abc", ["github.run_attempt"] = "1", ["vars.AB_CI_PR_RERUN_WAITS"] = "true" };
        Assert.False(MergeRuleTests.IfExpression.Evaluate(((YamlMappingNode)workflow["concurrency"])["cancel-in-progress"].ToString().Trim()[3..^2], group));
        Assert.False(MergeRuleTests.IfExpression.Evaluate(((YamlMappingNode)jobs["runner-pool"])["if"].ToString(), group));
        var checkout = (YamlMappingNode)steps.Single(s => s.Children.TryGetValue("uses", out var u) && u.ToString().StartsWith("actions/checkout@", StringComparison.Ordinal))["with"];
        Assert.Equal("0", MergeRuleTests.IfExpression.Value(checkout["fetch-depth"].ToString().Trim()[3..^2], group));
        Assert.Equal("blob:none", MergeRuleTests.IfExpression.Value(checkout["filter"].ToString().Trim()[3..^2], group));
        var filter = ((YamlMappingNode)((YamlMappingNode)jobs["product"])["env"])["TEST_FILTER"].ToString().Trim()[3..^2];
        Assert.Equal("Category!=Process", MergeRuleTests.IfExpression.Value(filter, new Dictionary<string, string?>(group) { ["needs.plan.outputs.test-filter"] = "Category!=Process" }));

        var folder = Fixture.ScratchFolder();
        try
        {
            Write("src/AgentBridge.App/App.csproj", "<Project />");
            Write("tests/Example.Tests/Tests.csproj", """<Project><ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" /></ItemGroup></Project>""");
            Write("quality/catalog.yml", """
                global_triggers: [.github/workflows/**, quality/**]
                suites:
                  - id: tests
                    validation_plan: native
                    kind: unit
                    ring: 0
                    select: always
                    platforms: [linux-x64, win-x64]
                    runner: hosted
                    project: tests/Example.Tests
                    command: see ci.yml product
                    where: ci.yml product
                    status: exists
                  - id: app
                    validation_plan: native
                    kind: packaging
                    ring: 1
                    select: affected
                    platforms: [win-x64]
                    runner: hosted
                    builds: src/AgentBridge.App
                    command: see ci.yml app
                    where: ci.yml app-pack, app, app-installer
                    status: exists
                """);
            var tool = Path.Combine("tools", "AgentBridge.Quality", "bin", "Release", "net10.0");
            Directory.CreateDirectory(Path.Combine(folder, tool));
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, tool)))
                File.Copy(file, Path.Combine(folder, tool, Path.GetFileName(file)));
            ChangedFiles.Git(folder, "init", "-q", "-b", "main");
            Commit("base", "quality/catalog.yml", "src/AgentBridge.App/App.csproj", "tests/Example.Tests/Tests.csproj");
            var baseSha = ChangedFiles.Git(folder, "rev-parse", "HEAD").Trim();
            Write(changed, "changed");
            Commit("change", changed);
            Write("README.md", "queued after the change");
            Commit("tip", "README.md");

            var output = Path.Combine(folder, "outputs");
            var start = new ProcessStartInfo("pwsh") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["CI_PLAN_TEST_WHOLE"] = whole["run"].ToString();
            start.Environment["CI_PLAN_TEST_RUN"] = select["run"].ToString();
            start.Environment["JOBS"] = ((YamlMappingNode)select["env"])["JOBS"].ToString();
            start.Environment["EVENT"] = "merge_group";
            start.Environment["DRAFT"] = "";
            start.Environment["MERGE_BASE"] = baseSha;
            start.Environment["RELEASE_TRAIN"] = "";
            start.Environment["GITHUB_OUTPUT"] = output;
            start.Environment["GITHUB_STEP_SUMMARY"] = Path.Combine(folder, "summary");
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                         """
                         $ErrorActionPreference = 'Stop'
                         function global:gh { throw "A merge group must not read run history: gh $($args -join ' ')" }
                         & ([scriptblock]::Create($env:CI_PLAN_TEST_WHOLE))
                         $whole = Get-Content $env:GITHUB_OUTPUT -Raw | ConvertFrom-StringData
                         $env:BASE = $whole['base']
                         $env:WHOLE_RING = $whole['whole-ring']
                         $env:BASE_KNOWN = $whole['base-known']
                         & ([scriptblock]::Create($env:CI_PLAN_TEST_RUN))
                         """ })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var error = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, (await error) + (await stdout));

            var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var parts in File.ReadAllLines(output).Select(line => line.Split('=', 2)))
                outputs.TryAdd(parts[0], parts[1]);
            Assert.Equal(("false", baseSha, "true"), (outputs["whole-ring"], outputs["base"], outputs["base-known"]));
            Assert.Equal("true", outputs["product"]);
            Assert.Equal(new[] { "ubuntu-latest" }, JsonSerializer.Deserialize<string[]>(outputs["product-os"]));
            Assert.NotEqual("", outputs["test-filter"]);
            Assert.Equal("app-pack=false app=false app-installer=false", $"app-pack={outputs["app-pack"]} app={outputs["app"]} app-installer={outputs["app-installer"]}");
        }
        finally
        {
            Fixture.Delete(folder);
        }

        void Write(string path, string text)
        {
            var full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        void Commit(string message, params string[] paths)
        {
            ChangedFiles.Git(folder, ["add", "--", .. paths]);
            ChangedFiles.Git(folder, "-c", "user.name=quality", "-c", "user.email=quality@example.invalid",
                "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
        }
    }

    static async Task CheckPlan(
        string eventName, string changed, bool packages, bool wholeRing, bool? runsUnreadable = null, string? anotherFile = null, bool unpaidApp = false, bool docsOnly = false,
        bool train = false, bool? installer = null)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var folder = Fixture.ScratchFolder();
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
            var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
            var steps = (YamlSequenceNode)((YamlMappingNode)jobs["plan"])["steps"];
            var select = steps.Children.Cast<YamlMappingNode>().Single(step =>
                step.Children.TryGetValue(new YamlScalarNode("id"), out var id) && id.ToString() == "select");
            var whole = steps.Children.Cast<YamlMappingNode>().Single(step =>
                step.Children.TryGetValue(new YamlScalarNode("id"), out var id) && id.ToString() == "whole-ring");
            Write("src/AgentBridge.App/App.csproj", """<Project><ItemGroup><EmbeddedResource Include="../../docs/protocol/examples/*.json" /><Compile Include="../../tests/Example.Tests/Shared.cs" /></ItemGroup></Project>""");
            Write("tests/Example.Tests/Tests.csproj", """<Project><ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" /></ItemGroup></Project>""");
            Write("quality/catalog.yml", """
                global_triggers: [.github/workflows/**, .github/actions/**, quality/**, tests/AgentBridge.Quality.Tests/**, '**/Directory.Build.*']
                no_test_paths: [docs/*.md, .github/CODEOWNERS]
                suites:
                  - id: checks
                    validation_plan: ha-compatibility
                    kind: unit
                    ring: 1
                    select: always
                    triggers: [docs/protocol/**, docs/fleet-load-limits.json, docs/design/*.json]
                    platforms: [linux-x64, win-x64, win-arm64]
                    runner: hosted
                    command: see ci.yml
                    where: ci.yml product, ha-integration, light-node, light-dotnet, light-pwa
                    status: exists
                  - id: docs
                    validation_plan: native
                    kind: static
                    ring: 1
                    select: affected
                    platforms: [linux-x64]
                    runner: hosted
                    triggers: [docs/**]
                    command: see ci.yml light-pwa
                    where: ci.yml light-pwa
                    status: exists
                  - id: app
                    validation_plan: native
                    kind: packaging
                    ring: 1
                    select: affected
                    platforms: [win-x64]
                    runner: hosted
                    builds: src/AgentBridge.App
                    triggers: [build/**, docs/protocol/**]
                    command: see ci.yml app
                    where: ci.yml app-pack, app
                    tier: post_merge
                    status: exists
                  - id: app-installer
                    validation_plan: native
                    kind: packaging
                    ring: 1
                    select: affected
                    platforms: [win-x64]
                    runner: hosted
                    builds: src/AgentBridge.App
                    triggers: [build/**, docs/protocol/**]
                    command: see ci.yml app-installer
                    where: ci.yml app-installer
                    tier: post-merge
                    tier_jobs: [app-installer (win-arm64)]
                    status: exists
                  - id: tests
                    validation_plan: native
                    kind: unit
                    ring: 1
                    select: affected
                    platforms: [linux-x64]
                    runner: hosted
                    project: tests/Example.Tests
                    command: see ci.yml product
                    where: ci.yml product
                    status: exists
                """);
            var tool = Path.Combine("tools", "AgentBridge.Quality", "bin", "Release", "net10.0");
            var target = Path.Combine(folder, tool);
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, tool)))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));

            ChangedFiles.Git(folder, "init", "-q", "-b", "main");
            Commit("base", "quality/catalog.yml", "src/AgentBridge.App/App.csproj", "tests/Example.Tests/Tests.csproj");
            ChangedFiles.Git(folder, "tag", "v0.1.1");
            if (runsUnreadable.HasValue || unpaidApp)
            {
                Write("src/AgentBridge.App/Earlier.cs", "earlier untested app change");
                Commit("untested app", "src/AgentBridge.App/Earlier.cs");
            }
            Write(changed, changed.EndsWith(".props", StringComparison.Ordinal) ? "<Project />" : "changed");
            Commit("change", changed);
            if (anotherFile is not null) { Write(anotherFile, "code"); Commit("code", anotherFile); }

            var output = Path.Combine(folder, "outputs");
            var start = new ProcessStartInfo("pwsh")
            {
                WorkingDirectory = folder,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["CI_PLAN_TEST_RUN"] = select["run"].ToString();
            start.Environment["CI_PLAN_TEST_WHOLE"] = whole["run"].ToString();
            start.Environment["CI_PLAN_TEST_RUNS"] = unpaidApp ? "release-debt" : runsUnreadable.HasValue ? (runsUnreadable.Value ? "unreadable" : "none") : "";
            start.Environment["JOBS"] = ((YamlMappingNode)select["env"])["JOBS"].ToString();
            start.Environment["EVENT"] = eventName;
            start.Environment["DRAFT"] = "false";
            start.Environment["WHOLE_RING"] = wholeRing ? "true" : "false";
            start.Environment["BASE"] = anotherFile is null ? "HEAD^1" : "HEAD~2";
            start.Environment["BASE_KNOWN"] = "true";
            start.Environment["GITHUB_OUTPUT"] = output;
            start.Environment["RELEASE_TRAIN"] = train ? "true" : "";
            start.Environment["GITHUB_STEP_SUMMARY"] = Path.Combine(folder, "summary");
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                         """
                         $ErrorActionPreference = 'Stop'
                         if ($env:CI_PLAN_TEST_RUNS) {
                             function global:gh {
                                 $global:LASTEXITCODE = if ($env:CI_PLAN_TEST_RUNS -eq 'unreadable') { 1 } else { 0 }
                                 if ($env:CI_PLAN_TEST_RUNS -eq 'release-debt') {
                                     if ($args[1] -like '*head_sha=*') { }
                                     elseif ($args[1] -like '*actions/workflows/*') { "1`t$(git rev-parse HEAD^1)`t2026-11-01T00:00:00Z" }
                                     elseif ($args[1] -like '*/jobs?*' -or $args[1] -like '*/annotations?*') { }
                                     elseif ($args[1] -like '*releases?*') { 'v0.1.1' }
                                     else { throw "Unexpected offline gh call: $($args -join ' ')" }
                                 }
                             }
                             & ([scriptblock]::Create($env:CI_PLAN_TEST_WHOLE))
                             $whole = Get-Content $env:GITHUB_OUTPUT -Raw | ConvertFrom-StringData
                             $env:BASE = $whole['base']
                             $env:WHOLE_RING = $whole['whole-ring']
                             $env:BASE_KNOWN = $whole['base-known']
                             if ($env:CI_PLAN_TEST_RUNS -eq 'release-debt') {
                                 $want = if ($env:RELEASE_TRAIN -eq 'true') { git rev-parse HEAD^1 } else { git rev-parse v0.1.1 }
                                 if ($env:BASE -ne $want -or $env:BASE_KNOWN -ne 'true') { throw "Expected base $want (train '$env:RELEASE_TRAIN'), got $env:BASE: a green CI must not erase unpublished app changes off the train." }
                             } elseif ($env:BASE -ne 'HEAD^1' -or $env:WHOLE_RING -ne 'true') { throw 'Unknown base must run the whole ring over the tip fallback.' }
                             Clear-Content $env:GITHUB_OUTPUT
                         }
                         & ([scriptblock]::Create($env:CI_PLAN_TEST_RUN))
                         """ })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var error = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, (await error) + (await stdout));

            var outputs = File.ReadAllLines(output).Select(line => line.Split('=', 2))
                .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
            Assert.Equal(wholeRing ? "true" : "false", outputs["whole-solution"]);
            var expected = packages ? "true" : "false";
            Assert.Equal(expected, outputs["app-pack"]);
            Assert.Equal($"app={expected}\napp-installer={((installer ?? packages) ? "true" : "false")}",
                $"app={outputs["app"]}\napp-installer={outputs["app-installer"]}");
            foreach (var job in new[] { "product", "ha-integration" })
                Assert.Equal(job == "product" && docsOnly ? "false"
                    : job == "product" && eventName == "push" && changed.StartsWith("tests/", StringComparison.Ordinal)
                    && !wholeRing && anotherFile is null && !unpaidApp && changed != "tests/Example.Tests/Shared.cs" ? "false"
                    : wholeRing || unpaidApp && !train || changed != "docs/guide.md" ? "true" : "false", outputs[job]);
            Assert.Equal("true", outputs["light-pwa"]);
            // An unknown tier (app's post_merge) plans as blocking; only exact post-merge names are listed.
            Assert.Equal(new Dictionary<string, string> { ["app-pack"] = "blocking", ["app"] = "blocking", ["app-installer"] = "blocking", ["app-installer (win-arm64)"] = "post-merge" },
                JsonSerializer.Deserialize<Dictionary<string, string>>(outputs["tiers"])!.Where(t => t.Key.StartsWith("app", StringComparison.Ordinal)).ToDictionary());
            Assert.Contains("| app-installer | " + (outputs["app-installer"] == "true" ? "yes" : "skipped") + " | blocking; post-merge: `app-installer (win-arm64)` |",
                File.ReadAllText(Path.Combine(folder, "summary")), StringComparison.Ordinal);
            if (wholeRing)
                Assert.Contains("Validation plans (reporting only): native=4, ha-compatibility=1.",
                    File.ReadAllText(Path.Combine(folder, "summary")), StringComparison.Ordinal);
            if (outputs["product"] == "true")
            {
                // What the matrix reads: the whole ring's binding, or the native plan's list (#6331 R2: Arm64 on the schedule, not on push).
                var binding = ((YamlMappingNode)((YamlMappingNode)jobs["plan"])["outputs"])["product-os"].ToString().Trim()[3..^2];
                var productOs = wholeRing ? (string)MergeRuleTests.IfExpression.Value(binding, new Dictionary<string, string?>
                    { ["github.event_name"] = eventName, ["steps.whole-ring.outputs.whole-ring"] = "true" })! : outputs["product-os"];
                Assert.Equal(eventName is "pull_request" or "push"
                        ? new[] { "ubuntu-latest", "windows-latest" }
                        : new[] { "ubuntu-latest", "windows-latest", "windows-11-arm" },
                    JsonSerializer.Deserialize<string[]>(productOs));
            }
            Assert.Equal("!cancelled() && (needs.plan.outputs.app == 'true')", ((YamlMappingNode)jobs["app"])["if"].ToString());
            Assert.Equal("!cancelled() && github.event_name != 'pull_request' && (needs.plan.outputs.app-installer == 'true')",
                ((YamlMappingNode)jobs["app-installer"])["if"].ToString());
            Assert.Equal("${{ steps.whole-ring.outputs.base-known }}",
                ((YamlMappingNode)select["env"])["BASE_KNOWN"].ToString());
        }
        finally
        {
            Fixture.Delete(folder);
        }

        void Write(string path, string text)
        {
            var full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        void Commit(string message, params string[] paths)
        {
            ChangedFiles.Git(folder, ["add", "--", .. paths]);
            ChangedFiles.Git(folder, "-c", "user.name=quality", "-c", "user.email=quality@example.invalid",
                "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
        }
    }
}

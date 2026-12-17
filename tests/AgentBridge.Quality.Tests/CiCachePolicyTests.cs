using Xunit;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// ci.yml's cache rules (quality/README.md, "CI: speed, runners and what gates main", warm caches): only a push to main
// saves a cache, what ships never restores one, build output is never cached, and a job that can land on a reused
// ab-ci machine keeps NuGet's and MSBuild's state in RUNNER_TEMP for that job alone.
public sealed class CiCachePolicyTests
{
    const string MainPush = "github.event_name == 'push' && github.ref == 'refs/heads/main'";
    const string Restore = "actions/cache/restore@55cc8345863c7cc4c66a329aec7e433d2d1c52a9";
    const string Save = "actions/cache/save@55cc8345863c7cc4c66a329aec7e433d2d1c52a9";
    const string Guarded = "${{ vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository) && 'ab-ci' || matrix.os }}";
    const string PerJob = """
              - name: NuGet and MSBuild state for this job only
                shell: pwsh
                run: |
                  $t = $env:RUNNER_TEMP
                  "NUGET_PACKAGES=$t/nuget-packages", "NUGET_HTTP_CACHE_PATH=$t/nuget-http", "NUGET_PLUGINS_CACHE_PATH=$t/nuget-plugins", "DOTNET_CLI_HOME=$t/dotnet-home", "MSBUILDDISABLENODEREUSE=1" | Add-Content $env:GITHUB_ENV
                  git clean -ffdx
        """;
    const string Checkout = """
              - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1
                with:
                  persist-credentials: false
        """;
    const string Shutdown = """
              - name: Stop this job's build servers
                if: always()
                run: dotnet build-server shutdown
        """;

    static string Ci(string job, string steps, string runsOn = "windows-latest", string strategy = "") => $$"""
        name: CI
        on: [push, pull_request]
        jobs:
          {{job}}:
            {{strategy}}
            runs-on: {{runsOn}}
            steps:
        {{steps}}
        """;

    static string Cache(string uses, string path = "~/.nuget/packages", string condition = "") => $$"""
              - name: cache
                id: nuget
                {{(condition.Length > 0 ? $"if: {condition}" : "")}}
                uses: {{uses}}
                with:
                  path: {{path}}
                  key: nuget-key
        """;

    static IReadOnlyList<string> Check(string yaml, Dictionary<string, string>? actions = null)
        => CachePolicy.Violations(yaml, path => actions is not null && actions.TryGetValue(path, out var text) ? text : null);

    static string Composite(string steps) => "name: x\nruns:\n  using: composite\n  steps:\n" + steps.Replace("\n      ", "\n    ", StringComparison.Ordinal).Replace("      - ", "    - ", StringComparison.Ordinal);

    static string Planning(string? command = null)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var plan = (YamlMappingNode)((YamlMappingNode)root["jobs"])["plan"];
        root.Children[new YamlScalarNode("jobs")] = new YamlMappingNode { { "plan", plan } };
        if (command is not null) ((YamlSequenceNode)plan["steps"]).Add(new YamlMappingNode { { "run", command } });
        using var writer = new StringWriter();
        stream.Save(writer, false);
        return writer.ToString();
    }

    // #3831 on the fixed resolver (B421): a job is held to the reused-machine rules whenever its runner may be anything but
    // a known hosted label, including a part of the pool's label set or a label built from pieces.
    [Theory]
    [InlineData("[windows, x64]", true)]
    [InlineData("windows", true)]
    [InlineData("${{ format('ab-{0}', 'ci') }}", true)]
    [InlineData("windows-latest", false)]
    public void A_runner_the_fixed_resolver_cannot_prove_hosted_is_held_to_the_reused_machine_rules(string runsOn, bool held)
        => Assert.Equal(held, Check(Ci("product", Checkout, runsOn)).Any(v => v.Contains("reused ab-ci machine", StringComparison.Ordinal)));

    // Shapes only the B421 resolver reads: a built include parsed as JSON (OS = os), and a literal include row's OS key.
    [Theory]
    [InlineData("strategy: { matrix: { os: [ubuntu-latest], include: \"${{ fromJSON('[{\\\"OS\\\":\\\"ab-ci\\\"}]') }}\" } }")]
    [InlineData("strategy: { matrix: { os: [ubuntu-latest], include: [{ OS: ab-ci }] } }")]
    public void A_matrix_the_fixed_resolver_reads_as_the_pool_is_held_to_the_reused_machine_rules(string strategy)
        => Assert.Contains(Check(Ci("product", Checkout, "${{ matrix.os }}", strategy)), v => v.Contains("reused ab-ci machine", StringComparison.Ordinal));

    // R4zzB842 P3: a job that takes keys through a YAML merge key may take its runner that way: held to the reused-machine rules.
    [Fact]
    public void A_job_with_a_merge_key_is_held_to_the_reused_machine_rules()
        => Assert.Contains(Check("x-base: &base { runs-on: windows-latest }\n" + System.Text.RegularExpressions.Regex.Replace(Ci("product", Checkout), @"runs-on: windows-latest(?=\r?\n)", "<<: *base")),
            v => v.Contains("reused ab-ci machine", StringComparison.Ordinal));
    // R8b P2 (#4104): GitHub reads an action's owner and repository in any case, so every spelling is the same action.
    [Theory]
    [InlineData("product", "Actions/Cache@v4", "saves on every event")]
    [InlineData("product", "BUILDJET/CACHE@v4", "saves on every event")]
    [InlineData("product", "Actions/Cache/Save@v4", "saves a cache on more than a push to main")]
    [InlineData("app", "Actions/Cache/Restore@v4", "ships, so it restores from the package feeds")]
    public void A_cache_action_in_any_case_is_the_same_action(string job, string uses, string problem)
        => Assert.Contains(Check(Ci(job, Cache(uses))), v => v.Contains(problem, StringComparison.Ordinal));

    [Fact]
    public void Setup_docker_checkout_and_the_reused_machine_cache_rule_read_any_case()
    {
        Assert.Contains(Check(Ci("product", "      - uses: Actions/Setup-Node@v4\n        with:\n          cache: npm\n")), v => v.Contains("saves on every event", StringComparison.Ordinal));
        Assert.Contains(Check(Ci("product", "      - uses: Docker/Build-Push-Action@v6\n        with:\n          cache-to: type=gha\n")), v => v.Contains("more than a push to main", StringComparison.Ordinal));
        var dirty = "      - uses: Actions/Checkout@v4\n        with:\n          clean: false\n" + PerJob + "\n" + Shutdown;
        Assert.Contains(Check(Ci("product", dirty, "[windows, x64]")), v => v.Contains("starts from a clean workspace", StringComparison.Ordinal));
        var outside = string.Join("\n", Checkout, PerJob, Cache("Actions/Cache/Restore@v4"), Shutdown);
        Assert.Contains(Check(Ci("product", outside, "[windows, x64]")), v => v.Contains("caches only from", StringComparison.Ordinal));
    }
    // B221 P1-1: local composite actions are read and held to the same rules, with the two documented exceptions.
    [Fact]
    public void A_local_composite_action_is_followed_and_held_to_the_same_rules()
    {
        var uses = "      - uses: ./.github/actions/x\n";
        Assert.NotEmpty(Check(Ci("product", uses), new() { ["./.github/actions/x"] = Composite(Cache("actions/cache@v4")) }));
        Assert.NotEmpty(Check(Ci("app", uses), new() { ["./.github/actions/x"] = Composite(Cache(Restore)) }));
        Assert.Empty(Check(Ci("product", uses), new() { ["./.github/actions/x"] = Composite(Cache(Restore)) }));
        // Unreadable: fail closed.
        Assert.NotEmpty(Check(Ci("product", uses)));
    }

    [Fact]
    public void The_two_documented_exceptions_are_named_and_only_they_pass()
    {
        // install-trivy: its restore is hash-checked before use, so a shipping job may take it.
        Assert.Empty(Check(Ci("app", "      - uses: ./.github/actions/install-trivy\n"), new() { ["./.github/actions/install-trivy"] = Composite(Cache(Restore)) }));
        // playwright-system-packages-save: its debs are verified against live signed indexes, so the archives it saves are safe to take on always() (ci.yml gates the call).
        // The restore action beside it only restores: that passes, and a save put back into it is refused like any other action's.
        var apt = Composite(Cache(Save));
        Assert.Empty(Check(Ci("pwa-ui", "      - uses: ./.github/actions/playwright-system-packages-save\n"), new() { ["./.github/actions/playwright-system-packages-save"] = apt }));
        Assert.Empty(Check(Ci("pwa-ui", "      - uses: ./.github/actions/playwright-system-packages\n"), new() { ["./.github/actions/playwright-system-packages"] = Composite(Cache(Restore)) }));
        Assert.NotEmpty(Check(Ci("pwa-ui", "      - uses: ./.github/actions/playwright-system-packages\n"), new() { ["./.github/actions/playwright-system-packages"] = apt }));
        Assert.NotEmpty(Check(Ci("pwa-ui", "      - uses: ./.github/actions/other\n"), new() { ["./.github/actions/other"] = apt }));
    }

    [Fact]
    public void A_reusable_workflow_job_fails_closed() => Assert.NotEmpty(Check("""
        name: CI
        on: [push]
        jobs:
          build:
            uses: ./.github/workflows/build.yml
        """));

    // B221 P2: the other ways a step can save or restore a cache.
    [Theory]
    [InlineData("actions/setup-dotnet@v5", "cache: true")]
    [InlineData("actions/setup-node@v5", "cache: npm")]
    [InlineData("buildjet/cache@v4", "path: x")]
    [InlineData("docker/build-push-action@v6", "cache-to: type=gha,mode=max")]
    public void Setup_caches_buildjet_and_docker_cache_to_count_as_saves(string uses, string with)
        => Assert.NotEmpty(Check(Ci("product", $"      - uses: {uses}\n        with:\n          {with}\n")));

    [Fact]
    public void A_docker_cache_to_on_main_pushes_only_is_allowed_but_cache_from_never_ships()
    {
        Assert.Empty(Check(Ci("product", $"      - if: {MainPush}\n        uses: docker/build-push-action@v6\n        with:\n          cache-to: type=gha\n")));
        Assert.NotEmpty(Check(Ci("publish", "      - uses: docker/build-push-action@v6\n        with:\n          cache-from: type=gha\n")));
    }

    [Fact]
    public void A_step_that_never_runs_and_text_in_a_comment_do_not_count()
    {
        Assert.Empty(Check(Ci("product", Cache("actions/cache@v4", condition: "false"))));
        var commented = PerJob.Replace("git clean -ffdx", "# git clean -ffdx", StringComparison.Ordinal) + "\n" + Shutdown;
        Assert.NotEmpty(Check(Ci("product", commented, Guarded)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("name: CI\non: [push]\n")]
    [InlineData("name: CI\non: [push]\njobs: [a, b]\n")]
    public void An_empty_file_or_no_jobs_map_fails_closed(string yaml) => Assert.NotEmpty(Check(yaml));

    [Fact]
    public void The_build_server_shutdown_is_the_last_step()
        => Assert.NotEmpty(Check(Ci("product", PerJob + "\n" + Shutdown + "\n      - run: echo after\n", Guarded)));

    [Fact]
    public void Planning_can_disable_build_servers_without_stopping_colocated_jobs()
    {
        var yaml = Planning();
        Assert.Empty(Check(yaml));
        foreach (var command in new[] { "run --project tools/AgentBridge.QualityBootstrap -c Release", "build tools/AgentBridge.Quality -c Release --nologo -v q" })
            Assert.Contains(Check(yaml.Replace(command + " --disable-build-servers", command, StringComparison.Ordinal)),
                problem => problem.Contains("build servers", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("shell: pwsh", "shell: dotnet run {0}")]
    [InlineData("name: CI", "defaults: { run: { shell: 'dotnet run {0}' } }\nname: CI")]
    [InlineData("  plan:", "  plan:\n    defaults: { run: { shell: 'dotnet run {0}' } }")]
    public void Planning_scripts_cannot_change_shells(string before, string after)
        => Assert.Contains(Check(Planning().Replace(before, after, StringComparison.Ordinal)), problem => problem.Contains("build servers", StringComparison.Ordinal));

    [Theory]
    [InlineData("dotnet.exe build x")]
    [InlineData("DOTNET BUILD x")]
    [InlineData("DoTnEt TeSt x")]
    [InlineData("./dotnet build x")]
    [InlineData(@".\dotnet.exe build x")]
    [InlineData("& dotnet.exe build x")]
    [InlineData("& './dotnet' build x")]
    [InlineData("& \"C:\\Program Files\\dotnet\\dotnet.exe\" build x")]
    [InlineData("dotnet --diagnostics build x")]
    [InlineData("dotnet -d build x")]
    [InlineData("dotnet `\nbuild x")]
    [InlineData("dotnet \\\nbuild x")]
    [InlineData("dotnet`\nbuild x")]
    [InlineData("dotnet\\\nbuild x")]
    [InlineData("dotnet @buildArgs")]
    [InlineData("dotnet build @args --disable-build-servers")]
    [InlineData("dotnet run @args --disable-build-servers -- config")]
    [InlineData("dotnet $cmd")]
    [InlineData("dotnet $tool plan")]
    [InlineData("$d = 'dotnet'\n& $d build x")]
    [InlineData("& $env:SDK build x")]
    [InlineData("d=dotnet\n\"$d\" build x")]
    [InlineData("dotnet workload restore")]
    [InlineData("dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll plan; dotnet @buildArgs")]
    public void Every_planning_build_must_be_recognized_even_beside_a_flagged_command(string command)
    {
        Assert.Contains(Check(Planning(command)), problem => problem.Contains("build servers", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("dotnet build x # --disable-build-servers")]
    [InlineData("dotnet build x > --disable-build-servers")]
    [InlineData("dotnet build x >> --disable-build-servers")]
    [InlineData("dotnet build x 2> --disable-build-servers")]
    [InlineData("dotnet build x < --disable-build-servers")]
    [InlineData("dotnet run --project x -- --disable-build-servers")]
    [InlineData("dotnet build x; echo --disable-build-servers")]
    [InlineData("dotnet msbuild x --disable-build-servers")]
    [InlineData("dotnet run --project x --disable-build-servers -- config; dotnet build y")]
    [InlineData("dotnet run --project x --disable-build-servers -- config && dotnet build y")]
    [InlineData("dotnet run --project x --disable-build-servers -- config | dotnet build y")]
    [InlineData("dotnet run --project x --disable-build-servers -- $(dotnet build y)")]
    [InlineData("dotnet run --project x --disable-build-servers -- `dotnet build y`")]
    [InlineData("dotnet run --project x --disable-build-servers -- ${{ inputs.command }}")]
    [InlineData("dotnet run --project x --disable-build-servers -- $cfg.Invoke()")]
    [InlineData("dotnet run --project x --disable-build-servers -- config <(dotnet build y)")]
    [InlineData("dotnet run --project x --disable-build-servers -- config >(dotnet build y)")]
    public void A_comment_application_argument_or_another_command_cannot_disable_build_servers(string command)
    {
        Assert.Contains(Check(Planning(command)), problem => problem.Contains("build servers", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_artifact_uploads_may_follow_build_server_shutdown()
    {
        var upload = "\n      - uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9\n";
        Assert.Empty(Check(Ci("product", PerJob + "\n" + Shutdown + upload, Guarded)));
        Assert.NotEmpty(Check(Ci("product", PerJob + upload, Guarded)));
        Assert.NotEmpty(Check(Ci("product", PerJob + "\n" + Shutdown + "\n      - uses: actions/setup-dotnet@v5\n" + upload, Guarded)));
    }

    // B221 P1-2: a runner that doesn't resolve to hosted labels may be ab-ci, so the per-job rules apply.
    [Fact]
    public void A_runner_read_from_an_unresolved_matrix_gets_the_ab_ci_rules()
        => Assert.NotEmpty(Check(Ci("product", Cache(Restore), "${{ matrix.os }}")));

    [Fact]
    public void A_restore_and_a_save_gated_on_main_pushes_are_allowed()
        => Assert.Empty(Check(Ci("product", Cache(Restore) + "\n" + Cache(Save, condition: MainPush + " && steps.nuget.outputs.cache-hit != 'true'"))));

    [Theory]
    [InlineData("")]
    [InlineData("github.ref == 'refs/heads/main'")]
    [InlineData("github.event_name == 'push'")]
    [InlineData("github.event_name == 'push' && github.ref == 'refs/heads/main' || github.event_name == 'pull_request'")]
    [InlineData("always()")]
    public void A_save_that_a_pull_request_could_reach_is_a_violation(string condition)
    {
        var one = Assert.Single(Check(Ci("product", Cache(Save, condition: condition))));
        Assert.Contains("job product", one);
    }

    [Fact]
    public void The_combined_cache_action_is_a_violation_since_it_saves_on_every_event()
        => Assert.Single(Check(Ci("product", Cache("actions/cache@55cc8345863c7cc4c66a329aec7e433d2d1c52a9", condition: MainPush))));

    [Theory]
    [InlineData("app-pack")]
    [InlineData("app")]
    [InlineData("app-installer")]
    [InlineData("sign")]
    [InlineData("publish")]
    [InlineData("attest")]
    [InlineData("publish-gate")]
    public void What_ships_restores_from_the_feeds_never_from_a_cache(string job)
        => Assert.Contains(Check(Ci(job, Cache(Restore))), v => v.Contains($"job {job}", StringComparison.Ordinal));

    [Theory]
    [InlineData("src/AgentBridge.Host/obj")]
    [InlineData("|\n            ~/.nuget/packages\n            tests/x/bin/Release")]
    [InlineData("'**/bin'")]
    public void Build_output_is_never_cached(string path) => Assert.NotEmpty(Check(Ci("product", Cache(Restore, path: path))));

    [Fact]
    public void A_job_that_can_land_on_ab_ci_keeps_its_nuget_and_msbuild_state_in_runner_temp()
    {
        var good = PerJob + "\n" + Cache(Restore, path: "${{ runner.temp }}/nuget-packages") + "\n" + Shutdown;
        Assert.Empty(Check(Ci("product", good, Guarded)));

        Assert.Empty(Check(Ci("product", Checkout + "\n" + good, Guarded)));

        // No clean workspace: no git clean, or checkout's own clean turned off.
        Assert.NotEmpty(Check(Ci("product", good.Replace("git clean -ffdx", "", StringComparison.Ordinal), Guarded)));
        Assert.NotEmpty(Check(Ci("product", Checkout + "\n          clean: false\n" + good, Guarded)));
        // No tools' home under RUNNER_TEMP.
        Assert.NotEmpty(Check(Ci("product", good.Replace("\"DOTNET_CLI_HOME=$t/dotnet-home\", ", "", StringComparison.Ordinal), Guarded)));
        // No per-job folders, the machine's own folder cached, the folders set after the restore, or no shutdown.
        Assert.NotEmpty(Check(Ci("product", Cache(Restore, path: "${{ runner.temp }}/nuget-packages") + "\n" + Shutdown, Guarded)));
        Assert.NotEmpty(Check(Ci("product", PerJob + "\n" + Cache(Restore) + "\n" + Shutdown, Guarded)));
        Assert.NotEmpty(Check(Ci("product", Cache(Restore, path: "${{ runner.temp }}/nuget-packages") + "\n" + PerJob + "\n" + Shutdown, Guarded)));
        Assert.NotEmpty(Check(Ci("product", PerJob + "\n" + Cache(Restore, path: "${{ runner.temp }}/nuget-packages"), Guarded)));
    }

    [Fact]
    public void A_hosted_job_needs_no_per_job_folders() => Assert.Empty(Check(Ci("product", Cache(Restore))));

    // ci.yml coalesce may take the release pool with none of the reuse rules only while it is exactly its pinned script and no action:
    // an action before it, an edit to the script, another script, an env entry (BASH_ENV runs first) or another key brings every rule back.
    [Theory]
    [InlineData("none")]
    [InlineData("checkout")]
    [InlineData("edit")]
    [InlineData("extra")]
    [InlineData("env")]
    [InlineData("key")]
    [InlineData("jobenv")]
    public void The_coalesce_job_is_exempt_only_as_its_pinned_script(string change)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var coalesce = (YamlMappingNode)((YamlMappingNode)root["jobs"])["coalesce"];
        root.Children[new YamlScalarNode("jobs")] = new YamlMappingNode { { "coalesce", coalesce } };
        var steps = (YamlSequenceNode)coalesce["steps"];
        var script = (YamlMappingNode)steps.Children[^1];
        if (change == "checkout") steps.Children.Insert(0, new YamlMappingNode { { "uses", "actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1" } });
        if (change == "edit") script.Children[new YamlScalarNode("run")] = new YamlScalarNode(script["run"] + "dotnet build\n");
        if (change == "extra") steps.Add(new YamlMappingNode { { "shell", "bash" }, { "run", "dotnet build" } });
        if (change == "env") ((YamlMappingNode)script["env"]).Add("BASH_ENV", "evil.sh");
        if (change == "key") script.Add("working-directory", "src");
        if (change == "jobenv") coalesce.Add("env", new YamlMappingNode { { "BASH_ENV", "evil.sh" } });
        using var writer = new StringWriter();
        stream.Save(writer, false);
        var problems = Check(writer.ToString());
        if (change == "none") Assert.Empty(problems);
        else Assert.Contains(problems, p => p.StartsWith("ci.yml job coalesce can run on a reused ab-ci machine", StringComparison.Ordinal));
    }

    [Fact]
    public void The_repositorys_ci_yml_passes()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output."); }

        Assert.Empty(CachePolicy.Violations(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml")),
            path => File.Exists(Path.Combine(root, path, "action.yml")) ? File.ReadAllText(Path.Combine(root, path, "action.yml")) : null));
    }
}

using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class RelayDeployWorkflowTests
{
    [Fact]
    public void Recovery_target_is_validated_before_production_changes_and_kept_under_the_same_lock()
    {
        var production = Job("production");
        var steps = Steps(production);
        var previous = Step(steps, "previous");
        Assert.True(steps.IndexOf(previous) < steps.IndexOf(Step(steps, "roll")));
        Assert.Contains("properties.template.containers[0].image", previous["run"].ToString(), StringComparison.Ordinal);
        Assert.Contains("./infra/rollback-target.sh \"$digest\"", previous["run"].ToString(), StringComparison.Ordinal);
        Assert.Equal("relay-production", ((YamlMappingNode)production["concurrency"])["group"].ToString());
        var rollback = Step(steps, "recover");
        var env = (YamlMappingNode)rollback["env"];
        Assert.Equal("${{ steps.previous.outputs.image }}", env["IMAGE_REF"].ToString());
        Assert.Equal("${{ steps.previous.outputs.version }}", env["VERSION"].ToString());
        Assert.Contains("./infra/roll-production.sh \"$IMAGE_REF\" \"$VERSION\"", rollback["run"].ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("smoke")]
    [InlineData("smoke-domain")]
    public void Either_production_smoke_failure_restores_the_replaced_image_without_hiding_failure(string id)
    {
        var steps = Steps(Job("production"));
        var smoke = Step(steps, id);
        Assert.False(smoke.Children.ContainsKey("continue-on-error"));
        Assert.Contains("tools/AgentBridge.RelaySmoke", smoke["run"].ToString(), StringComparison.Ordinal);
        var recovery = Step(steps, "recover");
        Assert.Equal("failure() && steps.roll.outcome == 'success' && (steps.smoke.outcome == 'failure' || steps.smoke-domain.outcome == 'failure')",
            recovery["if"].ToString());
        Assert.True(steps.IndexOf(recovery) > steps.IndexOf(smoke));
        Assert.Contains("::error::", recovery["run"].ToString(), StringComparison.Ordinal);
        var verify = Step(steps, "verify-recovery");
        Assert.Equal("failure() && steps.recover.outcome == 'success'", verify["if"].ToString());
        Assert.Equal("${{ steps.previous.outputs.version }}", ((YamlMappingNode)verify["env"])["VERSION"].ToString());
        Assert.Equal("${{ steps.recover.outputs.url }}", ((YamlMappingNode)verify["env"])["RELAY_URL"].ToString());
        Assert.Contains("--expect-version \"$VERSION\"", verify["run"].ToString(), StringComparison.Ordinal);
        Assert.False(recovery.Children.ContainsKey("continue-on-error"));
        Assert.False(verify.Children.ContainsKey("continue-on-error"));
    }

    [Fact]
    public void Manual_digest_rollback_stays_available_and_validated()
    {
        var rollback = Job("rollback");
        Assert.Contains("inputs.rollback_to != ''", rollback["if"].ToString(), StringComparison.Ordinal);
        var target = Step(Steps(rollback), "target");
        Assert.Equal("${{ inputs.rollback_to }}", ((YamlMappingNode)target["env"])["DIGEST"].ToString());
        Assert.Equal("./infra/rollback-target.sh \"$DIGEST\"", target["run"].ToString());
    }

    [Theory]
    [InlineData("reg.azurecr.io/relay@sha256:", true)]
    [InlineData("reg.azurecr.io/relay:", false)]
    [InlineData("other.azurecr.io/relay@sha256:", false)]
    [Trait("Category", "Process")]
    public void Recovery_capture_accepts_only_the_current_production_digest(string prefix, bool valid)
    {
        var (code, output, _) = RunStep("previous", prefix + new string('a', 64));
        Assert.Equal(valid, code == 0);
        if (valid)
        {
            Assert.Contains($"image=reg.azurecr.io/relay@sha256:{new string('a', 64)}", output, StringComparison.Ordinal);
            Assert.Contains($"version={new string('1', 40)}", output, StringComparison.Ordinal);
        }
        else
            Assert.DoesNotContain("image=", output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void Recovery_captures_the_ready_revision_when_the_template_names_a_failed_candidate()
    {
        var serving = $"reg.azurecr.io/relay@sha256:{new string('a', 64)}";
        var failed = $"reg.azurecr.io/relay@sha256:{new string('b', 64)}";
        var (code, output, log) = RunStep("previous", failed, readyImage: serving);
        Assert.Equal(0, code);
        Assert.Contains($"image={serving}", output, StringComparison.Ordinal);
        Assert.DoesNotContain($"image={failed}", output, StringComparison.Ordinal);
        Assert.Contains("--revision rev-ready", log, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_missing_ready_revision_refuses_rollout_without_guessing_from_the_template()
    {
        var (code, output, _) = RunStep("previous", $"reg.azurecr.io/relay@sha256:{new string('a', 64)}", readyRevision: "");
        Assert.NotEqual(0, code);
        Assert.Contains("::error::", output, StringComparison.Ordinal);
        Assert.DoesNotContain("image=", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Process")]
    public void Enabled_custom_domain_recovery_smoke_checks_the_restored_version_and_detects_failure(bool smokeFails)
    {
        var step = Step(Steps(Job("production")), "verify-recovery-domain");
        Assert.Equal("failure() && steps.recover.outcome == 'success' && vars.RELAY_SLIPGATES_LIVE == 'true'", step["if"].ToString());
        Assert.Equal("${{ steps.previous.outputs.version }}", ((YamlMappingNode)step["env"])["VERSION"].ToString());
        Assert.False(step.Children.ContainsKey("continue-on-error"));
        var (code, _, log) = RunStep("verify-recovery-domain", "", updateFails: smokeFails);
        Assert.Equal(smokeFails ? 1 : 0, code);
        Assert.Contains($"--relay https://relay.slipgates.com --origin https://app.example --expect-version {new string('1', 40)}", log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Process")]
    public void Recovery_rolls_the_captured_image_and_version_and_reports_a_failed_restore(bool updateFails)
    {
        var image = $"reg.azurecr.io/relay@sha256:{new string('a', 64)}";
        var (code, output, log) = RunStep("recover", image, updateFails);
        Assert.Equal(updateFails ? 1 : 0, code);
        Assert.Contains($"--image {image} --set-env-vars Relay__Version={new string('1', 40)}", log, StringComparison.Ordinal);
        Assert.Contains("This run remains failed.", output, StringComparison.Ordinal);
        if (updateFails)
            Assert.Contains("Automatic production rollback FAILED; SRE intervention required.", output, StringComparison.Ordinal);
        else
            Assert.Contains("url=https://relay.example", output, StringComparison.Ordinal);
    }

    // Owner ruling Dec 12: each production rollout drops every connected host, so production follows
    // the 4-hour train or a dispatch, never a push, and only when a relay path changed.
    [Fact]
    public void Production_follows_the_train_or_a_dispatch_never_a_push()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "relay.yml"))));
        var on = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["on"];
        Assert.Equal("23 */4 * * *", ((YamlMappingNode)((YamlSequenceNode)on["schedule"]).Children.Single())["cron"].ToString());
        var production = Job("production");
        Assert.Contains("gate", ((YamlSequenceNode)production["needs"]).Children.Select(n => n.ToString()));
        Assert.EndsWith(" && needs.gate.outputs.deploy == 'true'", production["if"].ToString(), StringComparison.Ordinal);
        Assert.Contains("gate", ((YamlSequenceNode)Job("build")["needs"]).Children.Select(n => n.ToString()));
        Assert.Contains("(github.event_name != 'schedule' && github.event_name != 'workflow_dispatch' || needs.gate.outputs.deploy == 'true')",
            Job("build")["if"].ToString(), StringComparison.Ordinal);
        Assert.False(Job("gate").Children.ContainsKey("environment"));
        Assert.Equal("max", ((YamlMappingNode)Job("staging")["concurrency"])["queue"].ToString());
        var concurrency = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["concurrency"];
        Assert.Equal("${{ github.ref == 'refs/heads/main' && (github.event_name == 'schedule' || github.event_name == 'workflow_dispatch' && inputs.rollback_to == '') && 'relay-train' || format('relay-{0}', github.run_id) }}",
            concurrency["group"].ToString());
        Assert.Equal("false", concurrency["cancel-in-progress"].ToString());
    }

    // #10355: the relay publishes on its own green tests, not on the native train, so production and the image build
    // need the relay's full test suite, and a change to those tests runs the workflow. No filter: the relay's tests share
    // the AgentBridge.Transport.Tests namespace, so FullyQualifiedName~Relay kept only 509 of 1869 and skipped Registry,
    // Roster, AccountRecords, RoleSeatIngress and DurableMessage.
    [Fact]
    public void The_relay_publishes_only_after_its_own_full_tests_pass()
    {
        var tests = Job("relay-tests");
        var run = string.Join("\n", ((YamlSequenceNode)tests["steps"]).Children.Cast<YamlMappingNode>()
            .Where(s => s.Children.ContainsKey("run")).Select(s => s["run"].ToString()));
        Assert.Contains("dotnet test tests/AgentBridge.Transport.Tests", run, StringComparison.Ordinal);
        Assert.DoesNotContain("--filter", run, StringComparison.Ordinal);
        Assert.Contains("relay-tests", ((YamlSequenceNode)Job("build")["needs"]).Children.Select(n => n.ToString()));
        Assert.Contains("relay-tests", ((YamlSequenceNode)Job("production")["needs"]).Children.Select(n => n.ToString()));
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "relay.yml"))));
        var on = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["on"];
        foreach (var trigger in new[] { "push", "pull_request" })
            Assert.Contains("tests/AgentBridge.Transport.Tests/**",
                ((YamlSequenceNode)((YamlMappingNode)on[trigger])["paths"]).Children.Select(c => c.ToString()));
    }

    [Theory]
    [InlineData("push", true, 0, 0, "false", false)]
    [InlineData("pull_request", true, 0, 0, "false", false)]
    [InlineData("schedule", true, 0, 0, "false", true)]
    [InlineData("schedule", true, 0, 1, "true", true)]
    [InlineData("workflow_dispatch", true, 0, 1, "true", true)]
    [InlineData("schedule", false, 0, 0, "true", false)]
    [InlineData("schedule", true, 1, 0, "true", false)]
    [Trait("Category", "Process")]
    public void The_gate_deploys_only_a_relay_change_since_productions_commit_on_the_train(
        string trigger, bool healthy, int unknown, int changed, string deploy, bool diffed)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"relay-gate-{Guid.NewGuid():N}")).FullName;
        try
        {
            var running = new string('a', 40);
            var script = """
                curl() { [ "$HEALTHY" = True ] || return 22; printf '{"ok":true,"version":"%s","sockets":[]}\n' "$RUNNING"; }
                git() { echo "git $*" >> "$LOG"; case "$1" in cat-file) return "$UNKNOWN" ;; diff) return "$CHANGED" ;; esac; return 99; }
                """ + "\n" + Step(Steps(Job("gate")), "gate")["run"];
            var start = new ProcessStartInfo(OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe") : "/bin/bash", ["-c", script])
            { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var (key, value) in new[] { ("EVENT", trigger), ("HEALTHY", healthy.ToString()), ("RUNNING", running),
                ("UNKNOWN", unknown.ToString()), ("CHANGED", changed.ToString()), ("GITHUB_SHA", new string('b', 40)),
                ("HEALTHZ", "https://relay.example/healthz"), ("GITHUB_OUTPUT", Path.Combine(dir, "out")), ("LOG", Path.Combine(dir, "log")) })
                start.Environment[key] = value;
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, output);
            Assert.Equal($"deploy={deploy}", File.ReadAllText(Path.Combine(dir, "out")).Trim());
            var log = File.Exists(Path.Combine(dir, "log")) ? File.ReadAllText(Path.Combine(dir, "log")) : "";
            Assert.Equal(diffed, log.Contains($"git diff --quiet {running} {new string('b', 40)} -- src/AgentBridge.Relay src/AgentBridge.Transport", StringComparison.Ordinal));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static (int Code, string Output, string Log) RunStep(string id, string image, bool updateFails = false,
        string? readyImage = null, string readyRevision = "rev-ready")
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"relay-deploy-{Guid.NewGuid():N}")).FullName;
        try
        {
            var bash = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")
                : "/bin/bash";
            var script = """
                set -euo pipefail
                az() {
                  echo "$*" >> "$AZ_LOG"
                  case "$*" in
                    "config set"*) ;;
                    "containerapp revision list"*)
                      printf 'reg.azurecr.io/relay@sha256:%s\t%s\n' "$DIGEST_HEX" "$VERSION"
                      printf 'reg.azurecr.io/relay@sha256:%s\t%s\n' "$FAILED_DIGEST_HEX" "$FAILED_VERSION" ;;
                    "containerapp update"*) return "$UPDATE_EXIT" ;;
                    *"latestReadyRevisionName"*) echo "$READY_REVISION" ;;
                    "containerapp revision show"*) echo "$READY_IMAGE" ;;
                    *"tags."*) echo infra ;;
                    *"containers[0].image"*) echo "$CURRENT_IMAGE" ;;
                    *"Relay__Version"*) echo "$VERSION" ;;
                    *"ingress.fqdn"*) echo relay.example ;;
                    *) echo "Unexpected Azure call" >&2; return 99 ;;
                  esac
                }
                export -f az
                dotnet() { echo "$*" >> "$AZ_LOG"; return "$UPDATE_EXIT"; }
                """ + "\n" + Step(Steps(Job("production")), id)["run"];
            var start = new ProcessStartInfo(bash, ["-c", script])
            {
                WorkingDirectory = ChangedFiles.RepoRoot(AppContext.BaseDirectory),
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var (key, value) in new[] { ("RESOURCE_GROUP", "rg"), ("PRODUCTION_APP", "app"), ("REGISTRY", "reg"), ("IMAGE", "relay"),
                ("CURRENT_IMAGE", image), ("IMAGE_REF", image), ("VERSION", new string('1', 40)), ("DIGEST_HEX", new string('a', 64)),
                ("READY_IMAGE", readyImage ?? image), ("READY_REVISION", readyRevision), ("PWA_ORIGIN", "https://app.example"),
                ("FAILED_DIGEST_HEX", new string('b', 64)), ("FAILED_VERSION", new string('2', 40)),
                ("UPDATE_EXIT", updateFails ? "1" : "0"), ("GITHUB_OUTPUT", Path.Combine(dir, "out")),
                ("GITHUB_STEP_SUMMARY", Path.Combine(dir, "summary")), ("AZ_LOG", Path.Combine(dir, "az.log")) })
                start.Environment[key] = value;
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            var outFile = Path.Combine(dir, "out");
            return (process.ExitCode, output + (File.Exists(outFile) ? File.ReadAllText(outFile) : ""),
                File.ReadAllText(Path.Combine(dir, "az.log")));
        }
        finally { Directory.Delete(dir, true); }
    }

    // Every source the relay image builds from (the Dockerfile's COPY lines) must trigger relay.yml and count as a change
    // in the gate's diff against production: a Protocol or Roster change otherwise never reached the relay.
    [Fact]
    public void Every_path_the_relay_image_copies_triggers_the_workflow_and_the_production_gate()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var copied = new List<string>();
        foreach (var line in File.ReadAllLines(Path.Combine(root, "src", "AgentBridge.Relay", "Dockerfile")).Select(l => l.Trim()))
        {
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || !(words[0].Equals("COPY", StringComparison.OrdinalIgnoreCase) || words[0].Equals("ADD", StringComparison.OrdinalIgnoreCase)))
                continue;
            // Every build-context source counts; only a copy from another stage reads nothing from the context. A form this
            // cannot read (ADD, JSON array, heredoc, continuation) fails here rather than let an input go unwatched.
            Assert.True(words[0] == "COPY" && !line.EndsWith('\\') && !line.Contains('[') && !line.Contains("<<"), $"Unsupported Dockerfile line: {line}");
            var flags = words.Skip(1).TakeWhile(w => w.StartsWith("--")).ToList();
            if (flags.Any(f => f.StartsWith("--from=")))
                continue;
            var operands = words.Skip(1 + flags.Count).ToList();
            Assert.True(operands.Count >= 2, $"COPY without a source and destination: {line}");
            copied.AddRange(operands.SkipLast(1));
        }
        Assert.Contains("src/AgentBridge.Protocol", copied);
        Assert.Contains("src/AgentBridge.Roster", copied);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "relay.yml"))));
        var on = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["on"];
        var gate = Step(Steps(Job("gate")), "gate")["run"].ToString();
        var diff = System.Text.RegularExpressions.Regex.Match(gate, @"git diff --quiet ""\$running"" ""\$GITHUB_SHA"" -- ([^;]+);")
            .Groups[1].Value.Replace("\\", " ").Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var path in copied)
        {
            foreach (var trigger in new[] { "push", "pull_request" })
            {
                var paths = ((YamlSequenceNode)((YamlMappingNode)on[trigger])["paths"]).Children.Select(c => c.ToString());
                Assert.Contains(File.Exists(Path.Combine(root, path)) ? path : path + "/**", paths);
            }
            Assert.Contains(path, diff);
        }
    }

    private static YamlMappingNode Job(string name, string workflow = "relay.yml")
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", workflow))));
        return (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"])[name];
    }

    // infra-deploy.yml: a push or a staging-only run applies staging at once; a production run applies staging only after
    // production's approved apply succeeded. Each apply holds the lock relay.yml's rollouts of its app hold.
    [Theory]
    [InlineData("push", null, "skipped", true)]
    [InlineData("workflow_dispatch", "", "skipped", true)]
    [InlineData("workflow_dispatch", "true", "success", true)]
    [InlineData("workflow_dispatch", "true", "failure", false)]
    [InlineData("workflow_dispatch", "true", "skipped", false)]
    public void Infra_staging_follows_an_asked_for_production_apply_and_otherwise_runs_at_once(string evt, string? production, string result, bool runs)
    {
        var context = new Dictionary<string, string?>
        {
            ["github.ref"] = "refs/heads/main", ["vars.INFRA_DEPLOY_CLIENT_ID"] = "id", ["github.event_name"] = evt,
            ["inputs.production"] = production, ["needs.production.result"] = result,
        };
        var staging = Job("staging", "infra-deploy.yml");
        Assert.Equal(runs, MergeRuleTests.IfExpression.EvaluateJob(staging["if"].ToString(), context));
        Assert.Equal("production", staging["needs"].ToString());
        Assert.Equal("relay-staging", ((YamlMappingNode)staging["concurrency"])["group"].ToString());
        var apply = Job("production", "infra-deploy.yml");
        Assert.Equal("relay-production", ((YamlMappingNode)apply["concurrency"])["group"].ToString());
        Assert.Equal(production == "true" && evt == "workflow_dispatch", MergeRuleTests.IfExpression.Evaluate(apply["if"].ToString(), context));
        Assert.Equal("infra-production", apply["environment"].ToString());
    }

    private static List<YamlMappingNode> Steps(YamlMappingNode job) =>
        ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToList();

    private static YamlMappingNode Step(List<YamlMappingNode> steps, string id) =>
        Assert.Single(steps, step => step.Children.TryGetValue("id", out var value) && value.ToString() == id);
}

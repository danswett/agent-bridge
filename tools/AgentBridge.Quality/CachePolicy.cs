using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality;

/// <summary>
/// ci.yml's cache rules (quality/README.md, "CI: speed, runners and what gates main": warm caches and "a reused machine
/// must give the same answer as a fresh one"; #2454, Quality B221/B222). Only a push to main saves a cache, so a pull
/// request can't plant an entry a later job trusts: every save (<c>actions/cache/save</c>, docker <c>cache-to</c>) is
/// gated on exactly that, and what saves on every event (<c>actions/cache</c>, <c>buildjet/cache</c>, a
/// <c>setup-*</c> action's <c>cache:</c>) isn't used. What ships restores from the package feeds, never a cache, and
/// <c>obj</c>/<c>bin</c> are never cached. Local composite actions are read and held to the same rules, except the two
/// named in <see cref="Exceptions"/>; a reusable workflow or an action this can't read fails closed. A job whose runner
/// may be anything but a known hosted label (<see cref="RunnerRouting"/>, fail closed) may land on a reused ab-ci
/// machine: before it restores or builds it sets NuGet's folders, the .NET tools' home and MSBuild node reuse off under
/// <c>RUNNER_TEMP</c> (emptied for each job) and runs <c>git clean -ffdx</c>, it caches only from there, and its last
/// non-upload step stops its build servers (planning may disable servers on every build instead).
/// Comments and steps with <c>if: false</c> don't count.
/// </summary>
static partial class CachePolicy
{
    const string MainPush = "github.event_name == 'push' && github.ref == 'refs/heads/main'";
    static readonly HashSet<string> Ships = ["app-pack", "app", "app-installer", "sign", "publish", "attest", "publish-gate"];
    static readonly string[] PerJob = ["NUGET_PACKAGES=", "NUGET_HTTP_CACHE_PATH=", "NUGET_PLUGINS_CACHE_PATH=", "DOTNET_CLI_HOME=", "MSBUILDDISABLENODEREUSE=1", "RUNNER_TEMP"];
    // The two documented exceptions (B221), by local action, and the one rule each may break:
    static readonly Dictionary<string, string> Exceptions = new(StringComparer.Ordinal)
    {
        // Its trivy archive is SHA-256 checked against the pinned hash before use, so a shipping job may restore it.
        ["./.github/actions/install-trivy"] = "restore",
        // Its debs are verified against live signed apt indexes before install, so the archives it saves are safe to take on always() (ci.yml gates the call on them being ready).
        // The restore action beside it only restores and takes no exception: a save put back into it is refused like any other action's.
        ["./.github/actions/playwright-system-packages-save"] = "save",
    };

    [GeneratedRegex(@"(^|[/\\*])(obj|bin)([/\\]|$)", RegexOptions.Multiline)]
    private static partial Regex BuildOutput();
    // Pin shell + complete script, not a shell parser: an executable can come from a variable or environment.
    // ci.yml plan and gate (quality-gate, app-gate) changes must deliberately re-review this no-build-server contract before updating a fingerprint.
    static readonly HashSet<string> PlanningScripts = [
        "FEB16E24B6125FB814C793300F18C49D237947727DEEFE1059D5F0E920334632", // Git's bash (a release dispatch on ab-ci-release, a pull request on ab-ci-pr-light)
        "4DAC5D1A2326A1C595EFCE93BDD789FE68A2B8D7C9CD9A0A822431C9737D10AA", // Manual admission (bash; gh reads only, the train commit's compares and the daily ring's reads included; a Ring exits early)
        "6425924A4A446D86B183F99EE9811BDA9A06ACA7B96D2A8C34563E19D2742035", // One release at a time: a waited dispatch that is already out (gh reads only)
        "35EE2A0922839EBE43651863B657B19F1BF5F4702393FDC8C1F9370CB3D0D423", // PR tree equality (bash)
        "04CAAA104AA3E38D1B94033C76BFF204C5E06D39EED3850B156183FF8C9F0498", // Isolation
        "D707CE4D2557A4C8F8B6211A6B3CA3B33323E6E2CFBBA63C93984F7A4F41EBA1", // Mirror bootstrap
        "0994F7EA9E54B7E10DF73DDDB6940B69F0DF7E70420505F06F8EE37ECDAD2C14", // Whole-ring selection (records plan-ring; coalescing relies only on a started parent)
        "4841A1E2281A537EE0748105880D658F98B69ECC969A1CD6B40365EB194F78FC", // Selector build
        "7DD4EB9BFEC302F86DE8079E6496BBA4056615A9114605C48BA9DE2EF307FDA1", // Catalog
        "4B406AE2CCCACC3C0FEB3E7C5C3DBE44043C88884D1ADB85BE0C38474903AB18", // Merge rule's static rules (pwsh)
        "622874310AAFC6019142C58492C2979D3EF3C92FAB3C65454FF6A71AE8B08928", // Repository guards (runs the built tool only)
        "BBE3DAD9AF4EDE0C7F6174DB063201403C0B9AC89E6E114B43E16030C4728FD7", // Machine-name scan (runs the built tool only)
        "F56C534842E641C3B50DF26D47F3AB7FB1828F608825DC284AB14ACD58FC2D56", // Known flakes
        "D0ADEAA352021255F35B2B1EA85D416143C139262B5FA323E7E543831D16812B", // Main spill
        "1EC238768C343ED882BA68BB220CF33AE6817F8C8232B6E9BDC37D03DE71678E", // Main spill marker
        "12753C82FF99840C5206B7CCA83AC2B42E81BC750882CA76420C2B0831A60525", // Main coalesce
        "D69E5ED28C67149FEBBE941BF83B39C82CB416F557FFAA64A13F15D7D80EE9DB", // Release of main in flight (gh run data only)
        "A2C734A7B111B55CA9888EECCA78B6AA6F4D424AA080F3E23913F648D8C159F3", // Product-complete on the release pool (marker)
        "4355EC3D1AE6E11A5D579C9D96F5296F4D2C8020BE11ECC914307DA2356E910C", // Shadow PR-result reuse
        "A514E1F3142F8FC61E7A68F1C6AA16980B3D11AB720E7EBA442CC19FBF0C05DA", // Silent-revert
        "A7BA4AA82407096CF5E0334CA7B0D11254D36EF5E365DEF0EB495D4A44F9A36A", // Gate: within the size cap (reads the plan's output only, #10412)
        "A936E85188C6A4964565F465683609EEBBB988B70A0CAA27B78F61BF615350E8", // Release evidence (runs the built tool only)
        "ADC324601FA4D4555BAEC3C13B9354CBFAB101A340BDC9D522A4C3CC6E85F8A3", // Native plan
        "22B43367CC0022583CFEE4FFCCDF83E85A05609CE7924ADB459CA41C1CAA6F30", // Gate: waiver build
        "10C508449893FF86EA544720A1AACD017EA7DF792BB338D5A7C8E4D356B52B88", // Gate: win-arm64 waiver
        "56F68AE88620DEBCCEAA6B6A655D15A277D3CE424947F9A8BC6C7411A6E3331D", // Gate: app result
        "16A497D57C09998276B05CB3B93E02E5E79A7145F593B0595F4E19620072F3D1", // Gate: selected jobs passed (with the main-borrow pool advisory; product skipped by a release's R0 evidence)
        "83364AE2F983FD28FF133FDC21C55B070C5703615D8982C5250FED0917D6B595", // Gate: fast-ring notice (pwsh)
        "82005C0A99157940EF8E61BB98A306C2BF1AC7B844FE191944DBF7367112C1A6", // Review receipts on the head
        "9511E85E3D14DEC5F51D8FE64FA5276928541520C233F90EBD71EEC14C5BDE9A", // Fast ring until both review receipts land
        "6F80945B09CDF75951E6FB474036B13B1FAD3AA35929925F410CF351C457CDD8", // Light lane wait (AB_CI_PR_LIGHT)
    ];

    public static IReadOnlyList<string> Violations(string yaml, Func<string, string?>? readAction = null)
    {
        readAction ??= _ => null;
        YamlMappingNode? root;
        try { var stream = new YamlStream(); stream.Load(new StringReader(yaml)); root = stream.Documents.Count > 0 ? stream.Documents[0].RootNode as YamlMappingNode : null; }
        catch (Exception e) when (e is YamlException or ArgumentException) { return [$"ci.yml isn't YAML this check can read: {e.Message}"]; }
        if (root is null || Child(root, "jobs") is not YamlMappingNode jobs || jobs.Children.Count == 0) { return ["ci.yml has no map of jobs, so nothing here can be checked"]; }
        var problems = new List<string>();
        foreach (var (key, value) in jobs.Children)
        {
            if (key is not YamlScalarNode { Value: { } name } || value is not YamlMappingNode job) { problems.Add($"ci.yml job {key} isn't a map"); continue; }
            if (Scalar(job, "uses") is { } called) { problems.Add($"ci.yml job {name} calls {called}, which this check can't follow"); continue; }
            var top = Steps(job).Where(s => !Never(s)).ToList();
            var steps = new List<(YamlMappingNode Step, string? From)>();
            foreach (var step in top) { Expand(step, null, readAction, name, steps, problems, 0); }
            foreach (var (step, from) in steps)
            {
                var action = Action(step);
                var with = Child(step, "with") as YamlMappingNode;
                var (save, restore) = (action is "actions/cache/save" or "buildjet/cache/save", action is "actions/cache/restore" or "buildjet/cache/restore");
                if (action is "actions/cache" or "buildjet/cache") { problems.Add($"ci.yml job {name} uses {action}, which saves on every event: restore, then save on {MainPush} only"); }
                if (action.StartsWith("actions/setup-", StringComparison.Ordinal) && with is not null && Scalar(with, "cache") is { Length: > 0 } c && c != "false")
                {
                    problems.Add($"ci.yml job {name}: {action} with cache: {c} saves on every event");
                }
                if (action == "docker/build-push-action" && with is not null) { save |= Scalar(with, "cache-to") is not null; restore |= Scalar(with, "cache-from") is not null; }
                if (save && !MainOnly(Expression(Scalar(step, "if"))) && Exception(from) != "save") { problems.Add($"ci.yml job {name} saves a cache on more than a push to main: its if must be {MainPush}, optionally && more"); }
                if ((save || restore) && Ships.Contains(name) && Exception(from) != "restore") { problems.Add($"ci.yml job {name} ships, so it restores from the package feeds, never from a cache"); }
                if (with is not null && Scalar(with, "path") is { } path && BuildOutput().IsMatch(path)) { problems.Add($"ci.yml job {name} caches build output ({path.Trim()}): obj and bin are never cached"); }
            }
            if (!RunnerRouting.MayRunSelfHosted(job, name, "ci.yml")) { continue; }
            var caches = steps.Where(s => Action(s.Step).Contains("cache", StringComparison.Ordinal)).Select(s => s.Step).ToList();
            var first = top.FindIndex(s => caches.Contains(s) || Run(s).Contains("dotnet", StringComparison.Ordinal) || (Scalar(s, "uses") ?? "").StartsWith("./", StringComparison.Ordinal));
            var perJob = top.FindIndex(s => PerJob.All(p => Run(s).Contains(p, StringComparison.Ordinal)));
            var clean = top.FindIndex(s => Run(s).Contains("git clean -ffdx", StringComparison.Ordinal));
            var ab = $"ci.yml job {name} can run on a reused ab-ci machine (its runner doesn't resolve to hosted labels only), so";
            if (perJob < 0 || (first >= 0 && perJob > first)) { problems.Add($"{ab} it sets {string.Join(", ", PerJob[..^1])} under RUNNER_TEMP before it restores or builds"); }
            if (clean < 0 || (first >= 0 && clean > first) || top.Any(s => Action(s) == "actions/checkout" && Child(s, "with") is YamlMappingNode w && Scalar(w, "clean") == "false"))
            {
                problems.Add($"{ab} it starts from a clean workspace: checkout's clean on, then git clean -ffdx before it restores or builds");
            }
            if (caches.Any(s => !(Child(s, "with") is YamlMappingNode w && (Scalar(w, "path") ?? "").Trim().StartsWith("${{ runner.temp }}", StringComparison.Ordinal)))) { problems.Add($"{ab} it caches only from ${{{{ runner.temp }}}}"); }
            // Artifact uploads cannot start .NET build servers and may publish the cleanup result.
            var last = top.LastOrDefault(s => Action(s) != "actions/upload-artifact");
            // app-gate runs quality-gate's steps (ci.yml's check-gate-steps), so the same fingerprints hold it.
            if (!(name is "plan" or "quality-gate" or "app-gate" && Child(root, "defaults") is null && Child(job, "defaults") is null && DisablesBuildServers(steps.Select(s => s.Step)))
                && (last is null || Expression(Scalar(last, "if")) != "always()" || !Run(last).Contains("dotnet build-server shutdown", StringComparison.Ordinal)))
            {
                problems.Add($"{ab} its last non-upload step stops its build servers: if: always(), dotnet build-server shutdown; plan, quality-gate and app-gate may instead disable build servers on every build");
            }
        }
        return problems;
    }

    static bool DisablesBuildServers(IEnumerable<YamlMappingNode> steps)
    {
        var scripts = steps.Where(s => Scalar(s, "run") is not null).ToList();
        return scripts.Count > 0 && scripts.All(s => PlanningScripts.Contains(Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes((Scalar(s, "shell") ?? "") + "\n" + Scalar(s, "run")!.Replace("\r\n", "\n", StringComparison.Ordinal).Trim())))));
    }

    // A step, or a local composite action's steps in its place (they run in the job), each with the local action it came from.
    static void Expand(YamlMappingNode step, string? from, Func<string, string?> read, string job, List<(YamlMappingNode, string?)> into, List<string> problems, int depth)
    {
        var uses = Scalar(step, "uses") ?? "";
        if (!uses.StartsWith("./", StringComparison.Ordinal)) { into.Add((step, from)); return; }
        var path = uses.TrimEnd('/');
        YamlMappingNode? action = null;
        try { if (depth < 4 && read(path) is { } text) { var s = new YamlStream(); s.Load(new StringReader(text)); action = s.Documents.Count > 0 ? s.Documents[0].RootNode as YamlMappingNode : null; } }
        catch (Exception e) when (e is YamlException or ArgumentException) { action = null; }
        if (action is null || Child(action, "runs") is not YamlMappingNode runs) { problems.Add($"ci.yml job {job} uses {path}, which this check can't read"); return; }
        foreach (var inner in Steps(runs).Where(s => !Never(s))) { Expand(inner, from ?? path, read, job, into, problems, depth + 1); }
    }

    // A step's action without its ref. GitHub reads a remote action's owner and repository in any case (R8b P2, #4104),
    // so it is compared lower-cased; a local ./ path keeps its case.
    static string Action(YamlMappingNode step)
    {
        var action = (Scalar(step, "uses") ?? "").Split('@')[0];
        return action.StartsWith("./", StringComparison.Ordinal) ? action : action.ToLowerInvariant();
    }

    static string? Exception(string? from) => from is not null && Exceptions.TryGetValue(from, out var rule) ? rule : null;
    static bool MainOnly(string condition) => (condition == MainPush || condition.StartsWith(MainPush + " && ", StringComparison.Ordinal)) && !condition.Contains("||", StringComparison.Ordinal);
    static bool Never(YamlMappingNode step) => Expression(Scalar(step, "if")) == "false";
    static List<YamlMappingNode> Steps(YamlMappingNode node) => (Child(node, "steps") as YamlSequenceNode)?.Children.OfType<YamlMappingNode>().ToList() ?? [];
    // A step's script without its comment lines.
    static string Run(YamlMappingNode step) => string.Join('\n', (Scalar(step, "run") ?? "").Split('\n').Where(l => !l.TrimStart().StartsWith('#')));

    // An if's expression with its optional ${{ }} removed and its spacing normalized.
    static string Expression(string? text)
    {
        var t = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        if (t.StartsWith("${{", StringComparison.Ordinal) && t.EndsWith("}}", StringComparison.Ordinal)) { t = t[3..^2].Trim(); }
        return t;
    }

    static YamlNode? Child(YamlMappingNode node, string key) => node.Children.TryGetValue(new YamlScalarNode(key), out var child) ? child : null;
    static string? Scalar(YamlMappingNode node, string key) => (Child(node, key) as YamlScalarNode)?.Value;
}

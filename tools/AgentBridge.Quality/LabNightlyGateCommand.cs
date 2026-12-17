using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class LabNightlyGateCommand
{
    internal const string Usage = """
          lab-nightly-gate --root DIR --relay staging|ppe --event-name schedule|workflow_dispatch
                          --ref refs/heads/main --repository danswett/agent-bridge
                          --github-run-id ID --run-attempt 1 [--cut vMAJOR.MINOR.PATCH]
              Offline validation/refusal only: the lab remains HELD by source-owned prerequisites.
              Observes dependency file presence under the explicit root; executes nothing.
          lab-nightly-gate --verdict --results-dir DIR --run-id ID --cut-id TAG --sha SHA
                          --relay staging|ppe --ci-run ID --x64-digest DIGEST --arm64-digest DIGEST
              Offline verdict JSON; exit 0 only when both roles pass, 1 for fail/invalid, 2 for bad inputs.
        """;

    static readonly string[] Required = ["root", "relay", "event-name", "ref", "repository", "github-run-id", "run-attempt"];

    // All ten prerequisites remain unmet; no input is execution authority.
    static readonly string[] UnmetPrerequisites =
    [
        "contract-approval (owner, Quality): Owner approval of the #357 lab contract. The merged nonexecuting drafts (#849, #1115) are not execution approval.",
        "owner-authorization (owner): The owner authorizes this nightly's execution and spend. Approving the contract, this workflow or a separate manual proof authorizes neither.",
        "bootstrap (owner, SRE): The bootstrap receipt (#357 B2): rg-agent-bridge-lab and its network, an OIDC principal scoped to that group only and trusting only environment lab, and the lab environment limited to main, holding LAB_AZURE_CLIENT_ID, LAB_AZURE_TENANT_ID and LAB_SUBSCRIPTION_ID (the owner-approved subscription, never a default).",
        "s0-snapshot (owner): Each role's S0 snapshot, with the proof that a run restored from it has no previous identity, hooks, settings or processes.",
        "arm64-feasibility (SRE, owner): A receipt that native Windows 11 Arm64 runs in this subscription and region: image, size, Trusted Launch and licence billing (#357 B1). The nightly runs both roles or neither: x64 emulation and Linux are no substitute.",
        "run-registration (Engineering, SRE): provision.ps1 registers each run's exact resource names and expiry in the sweeper's trusted inventory, and checks the receipt, before its first create.",
        "expiry-sweeper (SRE): A durable sweeper, independent of this workflow, that deletes expired run-owned resources by exact name from that inventory. A cancelled run never reaches its own cleanup.",
        "cost-alerts (SRE): Lab cost and resource-age alerts against the owner's $75/month for both roles nightly (#357 B1), with the cost measured.",
        "owner-device-flow (owner, SRE): Owner-only Slipgates-lab-bot device flow on each role's fresh VM in every run within its original expiry, with credential, relay and device fences proved (#357 B3). No lab token, CI/vault secret or signed-in image.",
        "v1-scenario (Engineering): The shared runner's v1 scenario, nightly-v1 (#736): launch, reply, answer, stop and an explicit update pair, writing result.json schema version 1."
    ];

    [QualityCommand("lab-nightly-gate", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "-h" or "--help")
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            var verdict = args.Count > 0 && args[0] == "--verdict";
            var options = Parse(verdict ? args.Skip(1).ToArray() : args, verdict);
            if (verdict && options.Values.Any(string.IsNullOrEmpty))
                throw new ArgumentException("Verdict arguments must have nonempty values.");
            if (verdict) return LabNightlyVerdict.Run(options, output);
            var root = options["root"];
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                throw new ArgumentException("--root DIR must name an existing readable directory.");
            var refusals = new List<string>();
            if (options["repository"] != "danswett/agent-bridge")
                refusals.Add("runs only in danswett/agent-bridge");
            if (options["ref"] != "refs/heads/main")
                refusals.Add("runs only from refs/heads/main");
            if (options["event-name"] is not ("schedule" or "workflow_dispatch"))
                refusals.Add("runs only by its schedule or a dispatch");
            if (!Regex.IsMatch(options["github-run-id"], @"\A[1-9][0-9]{0,15}\z", RegexOptions.CultureInvariant))
                refusals.Add("the GitHub run id must be a number");
            if (options["run-attempt"] != "1")
                refusals.Add("re-runs are refused: they would reuse this run's resource names; retry a cut as a new run");
            if (options["relay"] is not ("staging" or "ppe"))
                refusals.Add("the relay must be staging or ppe, never production or a default");
            if (!Regex.IsMatch(options.GetValueOrDefault("cut") ?? "", @"\A(v[0-9]+\.[0-9]+\.[0-9]+)?\z", RegexOptions.CultureInvariant))
                refusals.Add("the cut must be empty (the newest main pre-release) or a release tag such as v0.1.600");
            foreach (var (file, from) in new[]
            {
                ("provision.ps1", "the sole nonexecuting provisioning draft, #849"),
                ("run.ps1", "the shared nonexecuting runner interface, #1115, part of #736")
            })
                if (!File.Exists(Path.Combine(root, "quality", "lab", file)))
                    refusals.Add($"quality/lab/{file} is missing: {from}");
            refusals.AddRange(UnmetPrerequisites);
            if (options["relay"] == "ppe")
                refusals.Add("ppe-relay (SRE, owner): PPE enrolled, keyed, in DNS and deployed (#590). Until then the relay is staging.");
            output.WriteLine("The lab nightly is refused before any sign-in, cut or Azure call:");
            foreach (var refusal in refusals) output.WriteLine("- " + refusal);
            return 1;
        }
        catch (ArgumentException e)
        {
            output.WriteLine("lab-nightly-gate: " + e.Message);
            return 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            output.WriteLine("lab-nightly-gate: cannot inspect the supplied --root directory.");
            return 2;
        }
    }

    static Dictionary<string, string> Parse(IReadOnlyList<string> args, bool verdict)
    {
        string[] required = verdict
            ? ["results-dir", "run-id", "cut-id", "sha", "relay", "ci-run", "x64-digest", "arm64-digest"]
            : Required;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : "";
            if (!(!verdict && name == "cut") && !required.Contains(name, StringComparer.Ordinal))
                throw new ArgumentException("Unexpected argument; see lab-nightly-gate --help.");
            if (i + 1 == args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"--{name} needs a value.");
            if (!options.TryAdd(name, args[++i]))
                throw new ArgumentException($"--{name} may be specified only once.");
        }
        foreach (var name in required)
            if (!options.ContainsKey(name))
                throw new ArgumentException($"lab-nightly-gate needs --{name}.");
        return options;
    }
}

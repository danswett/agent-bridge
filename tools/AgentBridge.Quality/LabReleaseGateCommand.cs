using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class LabReleaseGateCommand
{
    internal const string Usage = """
          lab-release-gate --root DIR --release vMAJOR.MINOR.PATCH --relay staging|ppe
                           --event-name workflow_dispatch --ref refs/heads/main
                           --repository danswett/agent-bridge --github-run-id ID --run-attempt 1
              Offline validation/refusal only: all four source-owned prerequisites remain unmet.
              Observes dependency file presence under the explicit root; the release lab stays HELD.
        """;

    static readonly string[] Required = ["root", "release", "relay", "event-name", "ref", "repository", "github-run-id", "run-attempt"];

    // Only a reviewed source change can deliver these prerequisites; inputs are not authority.
    static readonly string[] UnmetPrerequisites =
    [
        "contract-approval (owner, Quality): The #357 lab contract and its provisioning draft (#849) approved and merged.",
        "nightly-landed (Engineering, Quality): The lab nightly (#854) merged, and this workflow's call re-pointed from its pinned #854 commit to main's own ./.github/workflows/lab-nightly.yml, so the workflow and the scripts its jobs run come from one commit; with proof that a call still runs one lab run at a time.",
        "nightly-cleared (owner, Engineering, SRE): Every prerequisite of lab-nightly-gate met in reviewed source: the owner's authorization of execution and spend, the bootstrap, S0 snapshots, native Arm64 feasibility, run registration, the expiry sweeper, cost alerts, the lab token and the v1 scenario (#357 B1-B3, #736).",
        "release-consumer (SRE, owner): A reviewed consumer of the verification (SRE's #590 cut and promotion path, quality/README.md section 7): which channel, if any, a verified release may feed. Until then a verification has nowhere to go, and it is never a promotion, a channel move or a Beta 1 count."
    ];

    [QualityCommand("lab-release-gate", Usage, 12)]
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
            var options = Parse(args);
            var root = options["root"];
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                throw new ArgumentException("--root DIR must name an existing readable directory.");
            var refusals = new List<string>();
            if (options["repository"] != "danswett/agent-bridge")
                refusals.Add("runs only in danswett/agent-bridge");
            if (options["ref"] != "refs/heads/main")
                refusals.Add("runs only from refs/heads/main");
            if (options["event-name"] != "workflow_dispatch")
                refusals.Add("runs only by a dispatch naming its release");
            if (!Regex.IsMatch(options["github-run-id"], @"\A[1-9][0-9]{0,15}\z", RegexOptions.CultureInvariant))
                refusals.Add("the GitHub run id must be a positive number of at most 16 digits");
            if (options["run-attempt"] != "1")
                refusals.Add("re-runs are refused: a retry is a new run");
            if (!Regex.IsMatch(options["release"], @"\Av[0-9]+\.[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant))
                refusals.Add("the release must be a release tag such as v0.1.600, never empty or the newest by default");
            if (options["relay"] is not ("staging" or "ppe"))
                refusals.Add("the relay must be staging or ppe, never production or a default");
            foreach (var (path, from) in new[]
            {
                (".github/workflows/lab-nightly.yml", "the lab nightly, #854, not on main"),
                ("tools/AgentBridge.Quality/LabNightlyGateCommand.cs", "the native lab nightly gate"),
                ("tools/AgentBridge.Quality/LabNightlyVerdict.cs", "the native lab nightly verdict"),
                ("quality/lab/provision.ps1", "the provisioning draft, #849, not on main"),
                ("quality/lab/run.ps1", "the shared clean-VM runner, #736, unbuilt")
            })
            {
                var file = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
                var missing = false;
                try { missing = (File.GetAttributes(file) & FileAttributes.Directory) != 0; }
                catch (FileNotFoundException) { missing = true; }
                catch (DirectoryNotFoundException) { missing = true; }
                if (missing) refusals.Add($"{path} is missing: {from}");
            }
            refusals.AddRange(UnmetPrerequisites);
            output.WriteLine("The lab release verification is refused before the nightly is called:");
            foreach (var refusal in refusals) output.WriteLine("- " + refusal);
            return 1;
        }
        catch (ArgumentException e)
        {
            output.WriteLine("lab-release-gate: " + e.Message);
            return 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            output.WriteLine("lab-release-gate: cannot inspect the supplied --root directory or its dependencies.");
            return 2;
        }
    }

    static Dictionary<string, string> Parse(IReadOnlyList<string> args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : "";
            if (!Required.Contains(name, StringComparer.Ordinal))
                throw new ArgumentException("Unexpected argument; see lab-release-gate --help.");
            if (i + 1 == args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"--{name} needs a value.");
            if (!options.TryAdd(name, args[++i]))
                throw new ArgumentException($"--{name} may be specified only once.");
        }
        foreach (var name in Required)
            if (!options.ContainsKey(name))
                throw new ArgumentException($"lab-release-gate needs --{name}.");
        return options;
    }
}

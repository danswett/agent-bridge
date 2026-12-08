using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal static class PagesGateCommand
{
    internal const string Usage = """
          pages-gate --head SHA [--live SHA] [--status STATUS] [--main-status STATUS]
                     [--files [PATH ...]] [--rollback-status STATUS]
              Offline Pages decision: prints deploy or skip, then the existing reason.
              Exit 0 includes skips; invalid arguments exit 2. --help shows this help.
              No GitHub reads, deployment, child processes or catalog loading.

        """;
    const string InvalidArguments = "pages-gate: expected --head SHA and known, non-duplicate options (or --help).";
    const string LiveSha = "^[0-9a-f]{40}$";
    const string PagesPath = @"^(pwa/|design/fonts/|spikes/.*/web/|\.github/workflows/pages\.yml$)";

    [QualityCommand("pages-gate", Usage)]
    static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var key = args[i];
            if (key is not ("--head" or "--live" or "--status" or "--main-status" or "--files" or "--rollback-status") ||
                !seen.Add(key))
                return Refuse(output);
            if (key == "--files")
            {
                while (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    files.Add(args[++i]);
            }
            else
            {
                if (i + 1 == args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return Refuse(output);
                options.Add(key, args[++i]);
            }
        }
        if (!options.TryGetValue("--head", out var head) || head.Length == 0)
            return Refuse(output);

        string Get(string key) => options.GetValueOrDefault(key, "");
        var live = Get("--live");
        var status = Get("--status");
        var mainStatus = Get("--main-status");
        // PowerShell compares strings invariantly but runs case-insensitive regexes in the current culture.
        var reason = !Equal(mainStatus, "ahead") && !Equal(mainStatus, "identical") ? "main-ancestry-unproven"
            : !Equal(Get("--rollback-status"), "ahead") ? "rollback-held"
            : !Regex.IsMatch(live, LiveSha, RegexOptions.IgnoreCase) ? "live-sha-unavailable"
            : Equal(live, head) || Equal(status, "identical") ? "already-live"
            : !Equal(status, "ahead") ? "live-ancestry-unproven"
            : !files.Any(path => Regex.IsMatch(path, PagesPath, RegexOptions.IgnoreCase)) ? "no-pages-change"
            : "newer-tested-sha";
        output.WriteLine(reason == "newer-tested-sha" ? "deploy" : "skip");
        output.WriteLine(reason);
        return 0;
    }

    static bool Equal(string left, string right) => left.Equals(right, StringComparison.InvariantCultureIgnoreCase);

    static int Refuse(TextWriter output)
    {
        output.WriteLine(InvalidArguments);
        return 2;
    }
}

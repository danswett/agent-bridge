using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal static class AppAssetNameCommand
{
    internal const string Usage = """
          app-asset-name channel (--runtime win-x64|win-arm64 | --channel win|win-arm64)
          app-asset-name name --channel CHANNEL --type Full|Delta|Installer|Portable
                              [--version VERSION] [--product-name NAME]
          app-asset-name full-version --channel CHANNEL --file-name NAME
              Offline naming only. Full/Delta need a version; Installer/Portable need an
              explicit product name. Does not read project properties or rename files.
              full-version prints a three-component version or no-match (exit 1).
        """;

    [QualityCommand("app-asset-name", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            if (args.Count == 0) throw new ArgumentException("expected a query; use --help.");
            var allowed = args[0] switch
            {
                "channel" => new[] { "--runtime", "--channel" },
                "name" => ["--channel", "--type", "--version", "--product-name"],
                "full-version" => ["--channel", "--file-name"],
                _ => throw new ArgumentException("unknown query; use --help.")
            };
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 1; i < args.Count; i++)
            {
                var key = args[i];
                if (!allowed.Contains(key) || ++i == args.Count || args[i].StartsWith("--", StringComparison.Ordinal)
                    || string.IsNullOrWhiteSpace(args[i]) || args[i].Length > 512
                    || !options.TryAdd(key, args[i]))
                    throw new ArgumentException("expected unique query options with nonempty values.");
            }
            string Need(string key) => options.GetValueOrDefault(key)
                ?? throw new ArgumentException("missing required query option; use --help.");
            if (args[0] == "channel")
            {
                if (options.Count != 1) throw new ArgumentException("supply exactly one runtime or channel.");
                var channel = options.TryGetValue("--runtime", out var runtime) ? runtime switch
                {
                    "win-x64" => "win",
                    "win-arm64" => "win-arm64",
                    _ => throw new ArgumentException("unknown runtime.")
                } : Need("--channel");
                var machine = Machine(channel);
                output.WriteLine($"{(machine == "x64" ? "win-x64" : "win-arm64")} {channel} {machine}");
                return 0;
            }
            var selected = Need("--channel");
            _ = Machine(selected);
            if (args[0] == "full-version")
            {
                var name = Need("--file-name");
                ValidateFragment(name);
                // Match both known channel shapes before selecting one: ARM is never an x64 prerelease.
                var match = Regex.Match(name, @"\AAgentBridgeApp-([0-9]+\.[0-9]+\.[0-9]+)(-win-arm64)?-full\.nupkg\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!match.Success || (match.Groups[2].Success ? "win-arm64" : "win") != selected)
                {
                    output.WriteLine("no-match");
                    return 1;
                }
                if (!Version.TryParse(match.Groups[1].Value, out var version))
                    throw new ArgumentException("invalid full-package version.");
                output.WriteLine(version.ToString(3));
                return 0;
            }
            var type = Need("--type");
            string asset;
            switch (type.ToLowerInvariant())
            {
                case "full":
                case "delta":
                    var value = Need("--version");
                    if (!Regex.IsMatch(value, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
                            RegexOptions.CultureInvariant))
                        throw new ArgumentException("invalid package version.");
                    asset = $"AgentBridgeApp-{value}{(selected == "win" ? "" : "-win-arm64")}-{type.ToLowerInvariant()}.nupkg";
                    break;
                case "installer":
                case "portable":
                    var product = Need("--product-name");
                    ValidateFragment(product);
                    asset = $"{product}-{selected}-{(type.Equals("Installer", StringComparison.OrdinalIgnoreCase) ? "Setup.exe" : "Portable.zip")}";
                    break;
                default:
                    throw new ArgumentException("unknown asset type.");
            }
            output.WriteLine(asset);
            return 0;
        }
        catch (ArgumentException e)
        {
            output.WriteLine("app-asset-name: error: " + e.Message);
            return 2;
        }
    }

    static string Machine(string channel) => channel switch
    {
        "win" => "x64",
        "win-arm64" => "arm64",
        _ => throw new ArgumentException("unknown channel.")
    };

    static void ValidateFragment(string value)
    {
        if (value.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)))
            throw new ArgumentException("invalid name input.");
    }
}

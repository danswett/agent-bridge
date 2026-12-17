using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class BetaReleaseManifestCommand
{
    internal const string Usage = """
          beta-release-manifest --release-json FILE --repository OWNER/REPO --product-name NAME --out FILE
              Offline generation only from supplied metadata; requires an owned new output.
              No network or publication; validation does not authenticate the snapshot.

        """;

    [QualityCommand("beta-release-manifest", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        try
        {
            if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i];
                if (name is not ("--release-json" or "--repository" or "--product-name" or "--out") ||
                    ++i == args.Count || string.IsNullOrWhiteSpace(args[i]) ||
                    args[i].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(name, args[i]))
                    throw new FormatException("Invalid options; use --help.");
            }
            string Need(string name) => options.GetValueOrDefault(name) ??
                throw new FormatException("Requires --release-json, --repository, --product-name and --out.");
            var repository = Need("--repository");
            var product = Need("--product-name");
            if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9][A-Za-z0-9_.-]*\z") ||
                !Regex.IsMatch(product, @"\A[A-Za-z0-9][A-Za-z0-9_-]*\z"))
                throw new FormatException("Invalid repository or product name.");
            var path = Path.GetFullPath(Need("--out"));
            using var document = JsonDocument.Parse(File.ReadAllText(Need("--release-json")));
            var json = ReleaseManifestCommand.Generate(document.RootElement, repository, product);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.Write(json);
            output.WriteLine("beta-release-manifest: wrote new manifest.");
            return 0;
        }
        catch (FormatException e) { output.WriteLine($"beta-release-manifest: {e.Message}"); }
        catch (JsonException) { output.WriteLine("beta-release-manifest: Invalid snapshot JSON."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { output.WriteLine("beta-release-manifest: Cannot read snapshot or write new output; check paths and access."); }
        return 2;
    }
}

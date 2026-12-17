using System.Text;
using System.Xml;
using System.Xml.Linq;

#if QUALITY_BOOTSTRAP
namespace AgentBridge.QualityBootstrap;
#else
namespace AgentBridge.Quality;
#endif

static class NugetMirrorConfigCommand
{
    internal const string Usage = """
          nuget-mirror-config --out FILE [--mode generic|ab-ci] [--source-file FILE | --source-env AGENT_BRIDGE_NUGET_SOURCE]
              Offline XML generation only: source text comes verbatim from stdin or a fixture
              file or the named environment variable, never a URL argument. Requires an owned, new output file; applies no settings.
              Default generic mirrors packages AND audit. ab-ci also requires the pinned HTTPS
              host and nuget.org signatures, and clears fallback folders.
        """;
    const string Host = "packagefeedproxy.microsoft.io";
    static readonly string[] Certificates = [
        "1F4B311D9ACC115C8DC8018B5A49E00FCE6DA8E2855F9F014CA6F34570BC482D",
        "5A2901D6ADA3D18260B9C6DFE2133C95D74B9EEF6AE0E5DC334C8454D1477DF4",
        "0E5F38F57DC1BCC806D8494F4F90FBCEDD988B46760709CBEEC6F4219AA6157D"];

#if !QUALITY_BOOTSTRAP
    [QualityCommand("nuget-mirror-config", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);
#endif

    // A refusal names one of these fixed reasons and nothing else: source text and file names can carry secrets.
    sealed class Refusal(string reason) : ArgumentException(reason) { public string Reason { get; } = reason; }

    internal static int Run(IReadOnlyList<string> args, TextWriter output, TextReader? input = null,
        Func<string, string?>? environment = null)
    {
        var stage = "options";
        try
        {
            if (args.Count == 1 && args[0] is "--help" or "-h")
            {
                output.WriteLine(Usage);
                return 0;
            }
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i];
                if (name is not ("--out" or "--mode" or "--source-file" or "--source-env") ||
                    i + 1 == args.Count || string.IsNullOrWhiteSpace(args[i + 1]) ||
                    args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                    !options.TryAdd(name, args[++i]))
                    throw new Refusal("options");
            }
            if (!options.TryGetValue("--out", out var path))
                throw new Refusal("options");
            var mode = options.GetValueOrDefault("--mode") ?? "generic";
            if (mode is not ("generic" or "ab-ci"))
                throw new Refusal("options");
            var fromEnvironment = options.TryGetValue("--source-env", out var variable);
            if (fromEnvironment && (variable != "AGENT_BRIDGE_NUGET_SOURCE" || options.ContainsKey("--source-file")))
                throw new Refusal("options");
            stage = "input-unreadable";
            Func<string, string?> readEnvironment = environment ?? Environment.GetEnvironmentVariable;
            var source = fromEnvironment ? readEnvironment(variable!) ?? ""
                : options.TryGetValue("--source-file", out var file) ? File.ReadAllText(file)
                : (input ?? Console.In).ReadToEnd();
            // A runner without the variable (or an empty one) is the usual cause on a self-hosted runner: its .env lacks it.
            if (string.IsNullOrWhiteSpace(source))
                throw new Refusal(fromEnvironment ? "source-unset" : "source-empty");
            stage = "source-invalid";
            XmlConvert.VerifyXmlChars(source);
            if (!Uri.TryCreate(source, UriKind.Absolute, out var uri))
                throw new Refusal("source-invalid");
            if (mode == "ab-ci")
            {
                // Uri normalizes away :443; the original authority must also match exactly.
                var end = source.IndexOfAny(['/', '?', '#'], Math.Min(8, source.Length));
                var authority = source.Length >= 8 ? source[8..(end < 0 ? source.Length : end)] : "";
                if (!source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    !authority.Equals(Host, StringComparison.OrdinalIgnoreCase) ||
                    !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                    !uri.Host.Equals(Host, StringComparison.OrdinalIgnoreCase) ||
                    uri.UserInfo.Length != 0 || !uri.Authority.Equals(uri.Host, StringComparison.OrdinalIgnoreCase) ||
                    uri.Query.Length != 0 || uri.Fragment.Length != 0)
                    throw new Refusal("source-not-pinned-mirror");
                source = uri.AbsoluteUri;
            }
            var root = new XElement("configuration");
            if (mode == "ab-ci")
                root.Add(new XElement("config", Add("signatureValidationMode", "require")));
            foreach (var section in new[] { "packageSources", "auditSources" })
                root.Add(new XElement(section, new XElement("clear"), Add("mirror", source)));
            if (mode == "ab-ci")
                root.Add(new XElement("fallbackPackageFolders", new XElement("clear")),
                    new XElement("trustedSigners", new XElement("repository",
                        new XAttribute("name", "nuget.org"), new XAttribute("serviceIndex", "https://api.nuget.org/v3/index.json"),
                        Certificates.Select(c => new XElement("certificate", new XAttribute("fingerprint", c),
                            new XAttribute("hashAlgorithm", "SHA256"), new XAttribute("allowUntrustedRoot", "false"))))));
            stage = "output-unwritable";
            var fullPath = Path.GetFullPath(path);
            if (File.Exists(fullPath))
                throw new Refusal("output-exists");
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            using (var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) }))
                new XDocument(root).Save(writer);
            output.WriteLine("nuget-mirror-config: wrote config.");
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or XmlException or NotSupportedException)
        {
            // Exception messages can contain source text or secret-bearing file names: only a fixed reason is named.
            output.WriteLine($"nuget-mirror-config: refused ({(e is Refusal r ? r.Reason : stage)}); nothing written.");
            return 2;
        }
    }

    static XElement Add(string key, string value)
        => new("add", new XAttribute("key", key), new XAttribute("value", value));
}

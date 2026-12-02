using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class AppCiSbom
{
    const string Usage = "  app-ci-sbom --publish DIR --version VERSION --runtime RID --out DIR\n" +
        "      Scan the publish folder with Trivy and enrich its CycloneDX SBOM with verified distribution licences.";
    [QualityCommand("app-ci-sbom", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, int>? scan = null)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--publish" or "--version" or "--runtime" or "--out") ||
                i + 1 == args.Count || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException(Usage);
        if (options.Count != 4) throw new ArgumentException(Usage);
        var publish = options["--publish"];
        var version = options["--version"];
        var runtime = options["--runtime"];
        Directory.CreateDirectory(options["--out"]);
        var sbom = Path.Combine(options["--out"], $"agent-bridge-windows-{runtime}-{version}.cdx.json");
        var exit = (scan ?? Scan)(["fs", "--format", "cyclonedx", "--output", sbom, publish]);
        if (exit != 0) return exit;
        Enrich(publish, version, runtime, sbom, output);
        return 0;
    }

    static int Scan(IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo("trivy") { UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Trivy did not start.");
        process.WaitForExit();
        return process.ExitCode;
    }
    static string Text(JsonNode? node) => node?.GetValue<string>() ?? "";
    static bool Populated(JsonNode? node) => node is JsonArray array ? array.Count != 0 : node is not null;
    static JsonArray Array(JsonNode? node) => node?.AsArray() ?? [];
    static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { MaxDepth = 1024 })!.AsObject();
    static InvalidOperationException Fail(string message) => new(message);

    static string NoticePath(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative)) throw Fail($"not a relative notice path: {relative}");
        root = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var child = Path.GetRelativePath(root, path);
        if (child == ".." || child.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(child))
            throw Fail($"notice path escapes its folder: {relative}");
        if (!File.Exists(path)) throw Fail($"missing notice file: {path}");
        if (new FileInfo(path).Length == 0) throw Fail($"empty notice file: {path}");
        for (var current = path; ; current = Path.GetDirectoryName(current)!)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw Fail($"linked notice path: {current}");
            if (Path.GetRelativePath(root, current) == ".") break;
        }
        return path;
    }

    static void Enrich(string publish, string version, string runtime, string sbom, TextWriter output)
    {
        var manifest = Read(NoticePath(publish, "ThirdPartyNotices/manifest.json"));
        var files = Array(manifest["files"]);
        var packages = Array(manifest["packages"]);
        if (manifest["schemaVersion"]?.ToJsonString() != "1" || Text(manifest["version"]) != version ||
            Text(manifest["runtime"]) != runtime || !Regex.IsMatch(Text(manifest["commit"]), "^[0-9a-f]{40}$") ||
            files.Count == 0 || packages.Count == 0)
            throw Fail("distribution notice manifest has the wrong schema, build identity or inventory");
        var inventory = files.Select(file => Text(file!["path"])).ToHashSet(StringComparer.Ordinal);
        foreach (var required in new[] { "LICENSE.txt", "SOURCE.txt", "THIRD-PARTY-NOTICES.txt" })
            if (!inventory.Contains(required)) throw Fail($"distribution notice manifest omits {required}");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var relative = Text(file!["path"]);
            if (!seen.Add(relative)) throw Fail($"duplicate distribution notice path: {relative}");
            var path = NoticePath(publish, relative);
            var hash = Text(file["sha256"]);
            if (!Regex.IsMatch(hash, "^[0-9a-f]{64}$") || Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) != hash)
                throw Fail($"distribution notice hash mismatch: {relative}");
        }
        foreach (var package in packages)
        {
            if (!Populated(package!["files"])) throw Fail($"package has no bundled notices: {Text(package["id"])}/{Text(package["version"])}");
            foreach (var file in Array(package["files"]))
                if (!inventory.Contains(Text(file))) throw Fail($"package notice is not in the file inventory: {Text(file)}");
        }
        var identities = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages) identities[$"{Text(package!["id"])}/{Text(package["version"])}"] = package!;
        foreach (var project in Array(manifest["projects"])) projects.Add($"{Text(project!["id"])}/{Text(project["version"])}");
        var bom = Read(sbom);
        if (Text(bom["bomFormat"]) != "CycloneDX" || !Populated(bom["components"])) throw Fail("expected a populated CycloneDX SBOM");
        var matched = 0;
        foreach (var component in Array(bom["components"]))
        {
            var purl = Text(component!["purl"]);
            if (purl.Length != 0 && !purl.StartsWith("pkg:nuget/", StringComparison.Ordinal)) continue;
            var name = Regex.Replace(Text(component["name"]), "^runtimepack\\.", "", RegexOptions.IgnoreCase);
            var key = $"{name}/{Text(component["version"])}".ToLowerInvariant();
            if (projects.Contains(key))
            {
                matched++;
                if (!Populated(component["licenses"])) component["licenses"] = Licence(NoticePath(publish, "LICENSE.txt"), "Project licence (LICENSE.txt)");
                continue;
            }
            if (!identities.TryGetValue(key, out var package))
            {
                if (!Populated(component["licenses"])) output.WriteLine($"WARNING: SBOM licence remains UNKNOWN: {key}; no matching distribution identity");
                continue;
            }
            matched++;
            if (Populated(component["licenses"])) continue;
            var type = Text(package["licenseType"]);
            var value = Text(package["licenseValue"]);
            if (type.Equals("expression", StringComparison.OrdinalIgnoreCase) && value.Length != 0)
                component["licenses"] = new JsonArray(new JsonObject { ["expression"] = value });
            else if (type.Equals("file", StringComparison.OrdinalIgnoreCase))
            {
                var path = NoticePath(Path.Combine(publish, "ThirdPartyNotices", "packages", Text(package["id"]), Text(package["version"])), value);
                var file = Path.GetRelativePath(publish, path).Replace('\\', '/');
                if (!Array(package["files"]).Any(entry => Text(entry).Equals(file, StringComparison.OrdinalIgnoreCase)))
                    throw Fail($"declared licence file is not in this package's notice inventory: {file}");
                component["licenses"] = Licence(path, $"{Text(package["id"])} {Text(package["version"])} package licence");
            }
            else output.WriteLine($"WARNING: SBOM licence remains UNKNOWN: {key}; no licence expression or declared file");
        }
        if (matched == 0) throw Fail("no distribution identities matched the SBOM; licence enrichment is unverified");
        File.WriteAllText(sbom, bom.ToJsonString(new JsonSerializerOptions { WriteIndented = true, MaxDepth = 100 }) + Environment.NewLine);
    }

    static JsonArray Licence(string path, string name) => new(new JsonObject { ["license"] = new JsonObject {
        ["name"] = name, ["text"] = new JsonObject {
            ["contentType"] = Path.GetExtension(path).ToLowerInvariant() switch {
                "" or ".txt" => "text/plain", ".md" => "text/markdown", ".html" or ".htm" => "text/html",
                ".rtf" => "application/rtf", ".pdf" => "application/pdf", _ => "application/octet-stream" },
            ["encoding"] = "base64", ["content"] = Convert.ToBase64String(File.ReadAllBytes(path)) } } });
}

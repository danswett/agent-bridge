using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace AgentBridge.Quality;

static class CiCacheKeysCommand
{
    const string Usage = """
          ci-cache-keys --repo DIR --project PATH --sdk-version VERSION
              Offline content keys only; emits nugetKey and buildKey JSON.
              Does not restore, save a cache, run MSBuild or skip tests.
        """;
    static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "bin", "obj", "node_modules", "TestResults" };
    static readonly HashSet<string> FileItems = new(StringComparer.OrdinalIgnoreCase)
        { "Compile", "EmbeddedResource", "Content", "None", "AdditionalFiles", "Analyzer", "Resource", "Page", "ApplicationDefinition", "GlobalAnalyzerConfigFiles", "EditorConfigFiles" };
    static readonly HashSet<string> FileProperties = new(StringComparer.OrdinalIgnoreCase)
        { "ApplicationManifest", "AssemblyOriginatorKeyFile", "ApplicationIcon", "CodeAnalysisRuleSet", "HintPath" };
    static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".csproj", ".props", ".targets", ".json", ".config", ".xml", ".resx", ".xaml",
            ".razor", ".cshtml", ".txt", ".md", ".yml", ".yaml", ".rsp", ".manifest", ".ruleset" };
    static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    static readonly HashSet<string> InheritedNames = new(Paths)
        { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" };
    static readonly UTF8Encoding Utf8 = new(false, true);

    [QualityCommand("ci-cache-keys", Usage)]
    static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i];
                if (name is not ("--repo" or "--project" or "--sdk-version") || ++i == args.Count
                    || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal)
                    || !options.TryAdd(name, args[i]))
                    throw new ArgumentException("expected unique --repo, --project and --sdk-version values.");
            }
            if (options.Count != 3 || options["--sdk-version"].Any(char.IsControl))
                throw new ArgumentException("repo, project and SDK version are required.");
            output.WriteLine(JsonSerializer.Serialize(Compute(options["--repo"], options["--project"], options["--sdk-version"])));
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or XmlException)
        {
            output.WriteLine("ci-cache-keys: error: unsupported, missing or unreadable cache inputs; no keys emitted.");
            return 2;
        }
    }

    static object Compute(string directory, string project, string sdk)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var files = new SortedDictionary<string, string>(Paths);
        void Walk(string folder)
        {
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("linked input directory");
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                if (Excluded.Contains(Path.GetFileName(entry))) continue;
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("linked input");
                if ((attributes & FileAttributes.Directory) != 0) Walk(entry);
                else files.Add(Relative(entry), entry);
            }
        }
        string Relative(string full) => Path.GetRelativePath(root, full).Replace('\\', '/');
        string Resolve(string folder, string value)
        {
            if (value.Length == 0 || value.IndexOfAny(['$', '@', '%', ';', ':']) >= 0
                || Path.IsPathRooted(value.Replace('\\', '/'))) throw new ArgumentException("nonliteral input");
            var full = Path.GetFullPath(value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar), folder);
            var relative = Relative(full);
            if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal)) throw new ArgumentException("external input");
            return files.TryGetValue(relative, out var existing) ? Relative(existing) : relative;
        }
        Walk(root);
        var selected = Resolve(root, project);
        if (!selected.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || !files.ContainsKey(selected))
            throw new ArgumentException("missing project");
        var shared = files.Keys.Where(p => p.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(p).Equals("nuget.config", StringComparison.OrdinalIgnoreCase)
            || new[] { "global.json", "Directory.Build.rsp", ".editorconfig" }.Contains(Path.GetFileName(p), Paths)).ToArray();
        var restore = files.Keys.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || shared.Contains(p, StringComparer.Ordinal) || Paths.Equals(p, ".config/dotnet-tools.json")
            || Paths.Equals(Path.GetFileName(p), "packages.lock.json")).ToArray();
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        string Digest(string path)
        {
            if (digests.TryGetValue(path, out var cached)) return cached;
            var bytes = File.ReadAllBytes(files[path]);
            // Only declared text formats get checkout line-ending normalization.
            if ((TextExtensions.Contains(Path.GetExtension(path)) || Paths.Equals(Path.GetFileName(path), ".editorconfig"))
                && !bytes.Contains((byte)0))
            {
                try { bytes = Utf8.GetBytes(Utf8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal)); }
                catch (DecoderFallbackException) { /* Not UTF-8 text: hash the original binary bytes. */ }
            }
            return digests[path] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        string Hash(IEnumerable<string> paths, params string[] context)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var item in context) hash.AppendData(Utf8.GetBytes(item + "\0"));
            foreach (var path in paths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                hash.AppendData(Utf8.GetBytes(path + "\0" + Digest(path) + "\n"));
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        var build = new HashSet<string>(shared, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Visit(string path)
        {
            if (!files.ContainsKey(path)) throw new IOException("missing project reference");
            if (!visited.Add(path)) return;
            var folder = RepoPath.Folder(path);
            build.UnionWith(files.Keys.Where(p => folder.Length == 0 || p.StartsWith(folder + "/", StringComparison.Ordinal)));
            var inherited = shared.Where(p => InheritedNames.Contains(Path.GetFileName(p))
                && (RepoPath.Folder(p).Length == 0 || path.StartsWith(RepoPath.Folder(p) + "/", StringComparison.Ordinal)));
            foreach (var document in inherited.Prepend(path))
            {
                using var reader = XmlReader.Create(files[document], new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                var xml = XDocument.Load(reader);
                if (xml.Descendants().Any(e => e.Name.LocalName == "Import")) throw new ArgumentException("explicit imports need evaluated inputs");
                foreach (var element in xml.Descendants())
                {
                    var name = element.Name.LocalName;
                    var includes = element.Attributes().Where(a => FileProperties.Contains(a.Name.LocalName)).Select(a => a.Value).ToList();
                    if (FileProperties.Contains(name)) includes.Add(element.Value.Trim());
                    else if ((name.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase) || FileItems.Contains(name)) && element.Attribute("Include") is { } include)
                        includes.Add(include.Value);
                    foreach (var value in includes.SelectMany(v => v.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
                    {
                        var input = Resolve(Path.GetDirectoryName(files[path])!, value);
                        if (name.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase))
                        {
                            if (input.IndexOfAny(['*', '?']) >= 0 || !input.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                                throw new ArgumentException("nonliteral project reference");
                            Visit(input);
                        }
                        else if (input.IndexOfAny(['*', '?']) >= 0)
                            build.UnionWith(files.Keys.Where(new Glob(input, ignoreCase: OperatingSystem.IsWindows()).IsMatch));
                        else if (files.ContainsKey(input)) build.Add(input);
                        else throw new IOException("missing linked input");
                    }
                }
            }
        }
        Visit(selected);
        var nuget = "nuget-v1-" + Hash(restore);
        return new { nugetKey = nuget, buildKey = "build-v1-" + Hash(build, selected, nuget, sdk) };
    }
}

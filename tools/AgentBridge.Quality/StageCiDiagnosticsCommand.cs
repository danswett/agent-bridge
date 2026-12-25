using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace AgentBridge.Quality;

static class StageCiDiagnosticsCommand
{
    const string Usage = """
          stage-ci-diagnostics --kind coverage|selftest --results DIR --out DIR [--retry-results DIR]
              Rebuilds public diagnostics from allowlisted fields into a fresh directory.
              Never publishes original files, paths, names or free text, except the
              demo Launch gallery's PNGs under exact names (gallery-N/, #7717).
        """;
    static void Require(bool condition) { if (!condition) throw new InvalidDataException(); }

    [QualityCommand("stage-ci-diagnostics", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        string? staging = null;
        try
        {
            if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var key = args[i];
                Require(key is "--kind" or "--results" or "--out" or "--retry-results");
                Require(i + 1 < args.Count && !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith("--", StringComparison.Ordinal));
                Require(options.TryAdd(key, args[++i]));
            }
            Require(options.ContainsKey("--kind") && options.ContainsKey("--results") && options.ContainsKey("--out"));
            Require(options["--kind"] is "coverage" or "selftest");
            var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options["--out"]));
            Require(!Path.Exists(destination));
            AssertUnlinked(Path.GetDirectoryName(destination)!);
            AssertUnlinked(options["--results"]);
            var scratch = destination + ".stage-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(scratch);
            staging = scratch;
            if (options["--kind"] == "coverage") Coverage(options["--results"], staging, output);
            else Selftest(options["--results"], options.GetValueOrDefault("--retry-results"), staging);
            Directory.Move(staging, destination);
            staging = null;
            output.WriteLine("stage-ci-diagnostics: public diagnostics rebuilt; original files are not published.");
            return 0;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or XmlException or JsonException or InvalidOperationException)
        {
            output.WriteLine("stage-ci-diagnostics: input refused; nothing published.");
            return 1;
        }
        finally
        {
            if (staging is not null)
            {
                try { Directory.Delete(staging, true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { output.WriteLine("stage-ci-diagnostics: temporary staging cleanup failed; output was not published."); }
            }
        }
    }

    static void AssertUnlinked(string path)
    {
        for (var item = new DirectoryInfo(Path.GetFullPath(path)); item is not null; item = item.Parent)
            Require((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) == 0);
    }

    static IEnumerable<string> TrxFiles(string directory)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            AssertUnlinked(path);
            if (Directory.Exists(path))
            {
                foreach (var file in TrxFiles(path)) yield return file;
            }
            else if (Path.GetExtension(path).Equals(".trx", StringComparison.OrdinalIgnoreCase)) yield return path;
        }
    }

    static void Coverage(string results, string staging, TextWriter output)
    {
        var files = TrxFiles(results).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Require(files.Length > 0);
        var privateNames = new[] { Environment.GetEnvironmentVariable("COMPUTERNAME"), Environment.MachineName,
            Environment.GetEnvironmentVariable("RUNNER_NAME"), Environment.GetEnvironmentVariable("USERNAME"),
            Environment.GetEnvironmentVariable("USER"), Environment.UserName }.OfType<string>().Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(n => new[] { "--private-name", n }).ToArray();
        var trx = Directory.CreateDirectory(Path.Combine(staging, "trx")).FullName;
        var published = 0;
        for (var i = 0; i < files.Length; i++)
        {
            var folder = Regex.IsMatch(Path.GetRelativePath(results, files[i]), @"(?:\A|[\\/])retry-[^\\/]*[\\/]", RegexOptions.IgnoreCase)
                ? Directory.CreateDirectory(Path.Combine(trx, "retry-results")).FullName : trx;
            using var log = new StringWriter();
            var path = Path.Combine(folder, $"results-{i + 1}.trx");
            if (TrxSanitizeCommand.Run(["--input", files[i], "--out", path, .. privateNames], log) == 0) published++;
            else
            {
                if (File.Exists(path)) File.Delete(path);
                File.WriteAllText(Path.Combine(trx, $"not-published-{i + 1}.trx"), "<NotPublished />");
                output.WriteLine($"stage-ci-diagnostics: file {i + 1} refused.");
            }
        }
        Require(published > 0);
        var safe = new Dictionary<string, object> { ["available"] = false };
        var coverage = Path.Combine(results, "coverage.cobertura.xml");
        if (File.Exists(coverage))
        {
            AssertUnlinked(coverage);
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(coverage, settings);
            var document = new XmlDocument { XmlResolver = null };
            document.Load(reader);
            var root = document.DocumentElement;
            Require(root?.Name == "coverage");
            safe["available"] = true;
            foreach (var name in new[] { "line-rate", "branch-rate", "lines-covered", "lines-valid", "branches-covered", "branches-valid" })
            {
                Require(decimal.TryParse(root!.GetAttribute(name), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                    && value >= 0 && (name.EndsWith("-rate", StringComparison.Ordinal) ? value <= 1 : value == decimal.Truncate(value)));
                safe[name] = value;
            }
        }
        File.WriteAllText(Path.Combine(staging, "coverage-summary.json"), JsonSerializer.Serialize(safe));
    }

    static void Selftest(string results, string? retry, string staging)
    {
        var published = 0;
        var sources = new[] { results, retry };
        for (var i = 0; i < sources.Length; i++)
        {
            var source = sources[i];
            if (source is null || !Path.Exists(source)) continue;
            AssertUnlinked(source);
            var path = Path.Combine(source, "app-exit-cause.json");
            if (!File.Exists(path)) continue;
            AssertUnlinked(path);
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var cause = document.RootElement;
            Require(cause.TryGetProperty("failed", out var failed) && failed.ValueKind is JsonValueKind.True or JsonValueKind.False);
            Require(cause.TryGetProperty("failedChecks", out var checks) && checks.ValueKind == JsonValueKind.Array);
            Require(cause.TryGetProperty("exitCode", out var exit) && (exit.ValueKind == JsonValueKind.Null || exit.TryGetInt64(out _)));
            var safe = new { failed = failed.GetBoolean(), exitCode = exit.ValueKind == JsonValueKind.Null ? (long?)null : exit.GetInt64(),
                failedCheckCount = checks.GetArrayLength(), resultPresent = File.Exists(Path.Combine(source, "result.json")) };
            File.WriteAllText(Path.Combine(staging, $"attempt-{i + 1}.json"), JsonSerializer.Serialize(safe));
            Gallery(source, Path.Combine(staging, $"gallery-{i + 1}"));
            published++;
        }
        Require(published > 0);
    }

    // The self-test's Launch gallery (#7717) draws the demo host's second machine, so its pictures hold demo data only.
    // Only these exact names are copied, each a plain file under the cap that starts with the PNG signature.
    static readonly string[] GalleryNames = [.. from state in new[] { "more-closed", "more-open", "refused", "busy", "unconfirmed" }
        from theme in new[] { "light", "dark" } select $"result.launch-{state}.{theme}.png"];
    const int GalleryCap = 8 * 1024 * 1024;

    static void Gallery(string source, string destination)
    {
        foreach (var name in GalleryNames)
        {
            var path = Path.Combine(source, name);
            if (!Path.Exists(path)) continue;
            Require((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0);
            byte[] bytes;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Require(stream.Length is > 8 and <= GalleryCap);
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
            Require(bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
            Directory.CreateDirectory(destination);
            File.WriteAllBytes(Path.Combine(destination, name), bytes);
        }
    }
}

using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AgentBridge.Quality;

static class TestReport
{
    const string Usage = """
          test-report --results DIR [--coverage-summary FILE] [--title TEXT] [--slowest N] [--repo DIR]
              Writes coverage, test-project timings, slowest tests and watchdog evidence as Markdown.
        """;
    [QualityCommand("test-report", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is not ("--results" or "--coverage-summary" or "--title" or "--slowest" or "--repo"))
                throw new ArgumentException($"Unexpected argument '{name}'.");
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"{name} needs a value.");
            if (!options.TryAdd(name[2..], args[++i]))
                throw new ArgumentException($"{name} was supplied more than once.");
        }
        return Run(options, output, Console.Error);
    }
    record Suite(string Name, int Total, int Passed, int Failed, int Skipped, DateTimeOffset Start, DateTimeOffset Finish)
    {
        public double Seconds => (Finish - Start).TotalSeconds;
    }
    record Test(string Suite, string Name, string Outcome, double Seconds);
    static IEnumerable<XElement> Elements(XContainer node, string name) => node.Descendants().Where(x => x.Name.LocalName == name);
    static string Attr(XElement? node, string name) => (string?)node?.Attribute(name) ?? "";
    static string Seconds(double value) => value.ToString("F1", CultureInfo.InvariantCulture) + " s";
    static string Cell(string text) => text.Replace("|", "\\|").Replace('\r', ' ').Replace('\n', ' ');
    static IEnumerable<string> Files(string path, string pattern) => Directory.Exists(path)
        ? Directory.EnumerateFiles(path, pattern, SearchOption.AllDirectories) : [];
    public static int Run(Dictionary<string, string> options, TextWriter output, TextWriter errors)
    {
        var root = options.GetValueOrDefault("repo") ?? ChangedFiles.RepoRoot(Directory.GetCurrentDirectory());
        var results = options.GetValueOrDefault("results") ?? throw new ArgumentException("test-report needs --results.");
        var slowest = int.Parse(options.GetValueOrDefault("slowest") ?? "10", CultureInfo.InvariantCulture);
        if (slowest < 0) throw new ArgumentException("--slowest must not be negative.");
        var projects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Files(Path.Combine(root, "src"), "*.csproj").Concat(Files(Path.Combine(root, "tools"), "*.csproj")))
            projects[Elements(XDocument.Load(file), "AssemblyName").Select(x => x.Value).FirstOrDefault(x => x.Length > 0) ?? Path.GetFileNameWithoutExtension(file)] = Path.GetFileNameWithoutExtension(file);
        var testProjects = Files(Path.Combine(root, "tests"), "*.csproj").Select(Path.GetFileNameWithoutExtension)
            .ToDictionary(x => x!, x => x!, StringComparer.OrdinalIgnoreCase);
        var runs = new List<XDocument>();
        var suites = new List<Suite>();
        var tests = new List<Test>();
        var unreadable = new List<string>();
        foreach (var file in Files(results, "*.trx"))
        {
            try
            {
                var run = XDocument.Load(file); runs.Add(run);
                var storage = Attr(Elements(run, "UnitTest").FirstOrDefault(), "storage");
                var suite = storage.Length > 0 ? Path.GetFileNameWithoutExtension(storage) : Path.GetFileNameWithoutExtension(file);
                suite = testProjects.GetValueOrDefault(suite) ?? suite;
                var counters = Elements(run, "Counters").FirstOrDefault();
                int Count(string key) => int.Parse(Attr(counters, key) is { Length: > 0 } v ? v : "0", CultureInfo.InvariantCulture);
                var times = Elements(run, "Times").FirstOrDefault();
                var rows = Elements(run, "UnitTestResult").ToArray();
                suites.Add(new(suite, Count("total"), Count("passed"), Count("failed"), rows.Count(x => Attr(x, "outcome").Equals("NotExecuted", StringComparison.OrdinalIgnoreCase)),
                    DateTimeOffset.Parse(Attr(times, "start"), CultureInfo.InvariantCulture), DateTimeOffset.Parse(Attr(times, "finish"), CultureInfo.InvariantCulture)));
                foreach (var row in rows)
                    if (TimeSpan.TryParse(Attr(row, "duration"), CultureInfo.InvariantCulture, out var duration))
                        tests.Add(new(suite, Attr(row, "testName"), Attr(row, "outcome"), duration.TotalSeconds));
            }
            catch (Exception e) when (e is XmlException or IOException or FormatException or OverflowException) { unreadable.Add($"{Path.GetFileName(file)}: {e.Message}"); }
        }
        output.WriteLine($"## {options.GetValueOrDefault("title") ?? ".NET tests"}\n");
        var kills = Watchdog(runs, results).ToArray();
        if (kills.Length > 0)
        {
            output.WriteLine("### Killed by the inactivity watchdog\n");
            foreach (var line in kills)
            {
                output.WriteLine("- <code>" + WebUtility.HtmlEncode(line) + "</code>");
                errors.WriteLine("::error title=Inactivity watchdog::" + line.Replace("%", "%25"));
            }
            output.WriteLine();
        }
        output.WriteLine("### Coverage\n");
        var coverage = options.GetValueOrDefault("coverage-summary");
        if (File.Exists(coverage))
        {
            try
            {
                var json = JsonNode.Parse(File.ReadAllText(coverage)) ?? throw new System.Text.Json.JsonException("Expected a coverage object.");
                output.WriteLine("| Project | Assembly | Line % | Branch % | Lines covered |\n|---|---|---:|---:|---:|");
                string Project(JsonNode? a) => projects.GetValueOrDefault(a?["name"]?.ToString() ?? "") ?? a?["name"]?.ToString() ?? "";
                foreach (var a in (json["coverage"]?["assemblies"]?.AsArray() ?? []).OrderBy(Project, StringComparer.CurrentCultureIgnoreCase))
                    output.WriteLine($"| {Project(a)} | {a?["name"]} | {a?["coverage"]} | {a?["branchcoverage"]?.ToString() ?? "n/a"} | {a?["coveredlines"]} / {a?["coverablelines"]} |");
                var s = json["summary"];
                output.WriteLine($"| **All** | | **{s?["linecoverage"]}** | **{s?["branchcoverage"]?.ToString() ?? "n/a"}** | {s?["coveredlines"]} / {s?["coverablelines"]} |");
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or IOException) { output.WriteLine($"_The coverage summary could not be read: {e.Message}_"); }
        }
        else output.WriteLine("_No coverage summary: the tests did not get far enough to write one._");
        output.WriteLine("\n### Test projects\n");
        if (suites.Count > 0)
        {
            output.WriteLine("| Test project | Tests | Passed | Failed | Skipped | Time |\n|---|---:|---:|---:|---:|---:|");
            foreach (var s in suites.OrderByDescending(x => x.Seconds))
                output.WriteLine($"| {s.Name} | {s.Total} | {s.Passed} | {s.Failed} | {s.Skipped} | {Seconds(s.Seconds)} |");
            output.WriteLine($"| **All** | **{suites.Sum(x => x.Total)}** | **{suites.Sum(x => x.Passed)}** | **{suites.Sum(x => x.Failed)}** | **{suites.Sum(x => x.Skipped)}** | **{Seconds((suites.Max(x => x.Finish) - suites.Min(x => x.Start)).TotalSeconds)}** wall |");
        }
        else output.WriteLine("_No TRX files: the tests did not get far enough to write them._");
        foreach (var line in unreadable) output.WriteLine($"_Not read: {Cell(line)}_");
        output.WriteLine($"\n### The {slowest} slowest tests\n");
        if (tests.Count > 0)
        {
            output.WriteLine("| Time | Outcome | Test project | Test |\n|---:|---|---|---|");
            foreach (var t in tests.OrderByDescending(x => x.Seconds).Take(slowest))
                output.WriteLine($"| {Seconds(t.Seconds)} | {t.Outcome} | {t.Suite} | {Cell(t.Name)} |");
        }
        else output.WriteLine("_None recorded._");
        output.WriteLine();
        return 0;
    }
    internal static IEnumerable<string> Watchdog(List<XDocument> runs, string results, string console = "")
    {
        var pattern = new Regex(@"\AData collector 'Blame' message: The specified inactivity time of (?<time>[0-9]+(?:\.[0-9]+)? (?:minute|second)s?) has elapsed", RegexOptions.IgnoreCase);
        var kills = runs.Select(run => (Run: run, Match: Elements(run, "RunInfo").SelectMany(x => Elements(x, "Text")).Select(x => pattern.Match(x.Value)).FirstOrDefault(x => x.Success))).Where(x => x.Match is not null).ToArray();
        var printed = console.Split('\n').Select(line => pattern.Match(line.TrimEnd('\r'))).Where(m => m.Success).ToArray();
        if (kills.Length == 0 && printed.Length == 0) yield break;
        var stopped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var copies in Files(results, "*").Where(x => Regex.IsMatch(Path.GetFileName(x), @"\ASequence_.*\.xml\z", RegexOptions.IgnoreCase)).GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            foreach (var file in copies)
            {
                XDocument sequence;
                try { sequence = XDocument.Load(file); }
                catch (Exception e) when (e is XmlException or IOException) { continue; }
                var tests = Elements(sequence, "Test").Where(x => Attr(x, "Completed").Equals("False", StringComparison.OrdinalIgnoreCase)).ToArray();
                var names = tests.Select(x => Regex.Replace(Attr(x, "DisplayName") is { Length: > 0 } display ? display : Attr(x, "Name"), @"[\x00-\x1f]+", " ")).Select(x => x.Length > 300 ? x[..300] + "..." : x).Reverse().ToArray();
                if (names.Length > 0) stopped[copies.Key!] = $"{names[0]} [{Project(Attr(tests[0], "Source"))}]" + (names.Length > 1 ? "; also unfinished: " + string.Join(", ", names.Skip(1).Take(5)) + (names.Length > 6 ? $" and {names.Length - 6} more" : "") : "");
                break;
            }
        if (kills.Length == 0)
        {
            var says = $"killed by the inactivity watchdog after {printed[0].Groups["time"].Value}: last test running:";
            if (stopped.Count == 0) yield return $"{says} unknown (no blame sequence log names an unfinished test)";
            foreach (var name in stopped.Values)
                yield return $"{says} {name} (not paired: no results file shows which host the watchdog killed)";
        }
        foreach (var (run, match) in kills)
        {
            var says = $"killed by the inactivity watchdog after {match!.Groups["time"].Value}: last test running:";
            var logs = Elements(run, "A").Select(x => Attr(x, "href").Split('\\', '/')[^1]).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).Where(stopped.ContainsKey).ToArray();
            foreach (var log in logs) yield return $"{says} {stopped[log]}";
            var project = Project(Attr(Elements(run, "TestMethod").FirstOrDefault(), "codeBase"));
            if (logs.Length == 0) yield return $"{says} unknown{(project.Length > 0 ? $" [{project}]" : "")} (the killed host's results file lists no readable sequence log with an unfinished test)";
        }
        if (kills.Length > 0 && printed.Length > kills.Length)
            yield return $"killed by the inactivity watchdog: unknown ({printed.Length - kills.Length} more in the console log than in readable results files)";
    }
    static string Project(string path) => Regex.Replace(path.Split('\\', '/')[^1], @"\.dll\z", "", RegexOptions.IgnoreCase);
}

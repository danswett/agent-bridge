using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace AgentBridge.Quality;

static class TrxSanitizeCommand
{
    internal const string Usage = """
          trx-sanitize --input FILE --out FILE [--private-name NAME ...]
              Rebuilds one TRX from allowlisted fields into a new file, never overwriting.
              Private names are explicit inputs; no environment inspection or publication.
        """;
    const string Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
    const string Identifier = @"[\p{L}_][\p{L}\p{M}\p{Nd}_]*(?:`[0-9]+)?";
    static readonly string[] Outcomes = ["Passed", "Failed", "NotExecuted", "Error", "Timeout", "Aborted",
        "Inconclusive", "PassedButRunAborted", "NotRunnable", "Disconnected", "Warning", "Completed", "InProgress", "Pending"];
    static readonly string[] Counters = ["total", "executed", "passed", "failed", "error", "timeout", "aborted",
        "inconclusive", "passedButRunAborted", "notRunnable", "notExecuted", "disconnected", "warning", "completed", "inProgress", "pending"];
    sealed class Refusal(string code) : Exception(code);
    static void Require(bool ok, string code) { if (!ok) throw new Refusal(code); }

    [QualityCommand("trx-sanitize", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        try
        {
            if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            var privateNames = new List<string>();
            for (var i = 0; i < args.Count; i++)
            {
                var key = args[i];
                Require(key is "--input" or "--out" or "--private-name", "args");
                Require(i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal), "args");
                var value = args[++i];
                Require(value.Length > 0, "args");
                if (key == "--private-name") privateNames.Add(value);
                else Require(options.TryAdd(key, value), "args");
            }
            Require(options.ContainsKey("--input") && options.ContainsKey("--out"), "args");
            var target = Rebuild(options["--input"], privateNames);
            using (var file = new FileStream(options["--out"], FileMode.CreateNew, FileAccess.Write, FileShare.None))
                target.Save(file);
            output.WriteLine("trx-sanitize: file 1 rebuilt");
            return 0;
        }
        catch (Refusal e) { output.WriteLine($"trx-sanitize: file 1 code={e.Message}"); return 1; }
        catch (XmlException) { output.WriteLine("trx-sanitize: file 1 code=xml"); return 1; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { output.WriteLine("trx-sanitize: file 1 code=io"); return 1; }
    }

    static XmlDocument Rebuild(string input, IEnumerable<string> privateNames)
    {
        var source = new XmlDocument { XmlResolver = null };
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using (var file = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var reader = XmlReader.Create(file, settings)) source.Load(reader);
        var names = new XmlNamespaceManager(source.NameTable);
        names.AddNamespace("t", Ns);
        var run = source.DocumentElement;
        Require(run is { LocalName: "TestRun", NamespaceURI: Ns }, "root");
        var summary = run!.SelectSingleNode("t:ResultSummary", names) as XmlElement;
        var counts = summary?.SelectSingleNode("t:Counters", names) as XmlElement;
        var times = run.SelectSingleNode("t:Times", names) as XmlElement;
        Require(summary is not null && counts is not null && times is not null, "structure");
        var privatePatterns = privateNames.Where(n => !new[] { "runner", "runneradmin", "root", "system" }.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Select(n => @"(?<![\p{L}\p{Nd}])" + Regex.Escape(n) + @"(?![\p{L}\p{Nd}])")
            .Append(@"(?<![\p{L}\p{Nd}])vm[0-9]+(?![\p{L}\p{Nd}])").ToArray();
        string Private(string value)
        {
            Require(!privatePatterns.Any(p => Regex.IsMatch(value, p, RegexOptions.IgnoreCase)), "private");
            return value;
        }
        string Name(string value, string pattern)
        {
            Require(value.Length <= 600 && Regex.IsMatch(value, @"\A(?:" + pattern + @")\z"), "name");
            return Private(value);
        }
        var target = new XmlDocument { XmlResolver = null };
        XmlElement Add(XmlNode parent, string name, params (string Name, string Value)[] attributes)
        {
            var element = target.CreateElement(name, Ns);
            foreach (var (key, value) in attributes) element.SetAttribute(key, value);
            parent.AppendChild(element);
            return element;
        }
        var root = Add(target, "TestRun");
        Add(root, "Times", ("start", Time(times!, "start")), ("finish", Time(times!, "finish")));
        var results = Add(root, "Results");
        var definitions = Add(root, "TestDefinitions");
        var ids = new Dictionary<string, (string Id, string Name)>(StringComparer.OrdinalIgnoreCase);
        foreach (XmlElement unit in run.SelectNodes("t:TestDefinitions/t:UnitTest", names)!)
        {
            var old = unit.GetAttribute("id");
            var method = unit.SelectSingleNode("t:TestMethod", names) as XmlElement;
            Require(old.Length > 0 && !ids.ContainsKey(old) && method is not null, "definition");
            var className = Name(method!.GetAttribute("className"), Identifier + "(?:[.+]" + Identifier + ")*");
            var methodName = Name(method.GetAttribute("name"), Identifier);
            var library = Name(method.GetAttribute("codeBase").Split('\\', '/')[^1], @"[\p{L}\p{Nd}_.-]+\.dll");
            var id = new Guid(ids.Count + 1, 0, 0, new byte[8]).ToString();
            // A denied compound such as Cinder.Check passes each part alone, so check the joined name too.
            var testName = Private(className + "." + methodName);
            ids.Add(old, (id, testName));
            var definition = Add(definitions, "UnitTest", ("name", testName), ("storage", Private(library.ToLowerInvariant())), ("id", id));
            Add(definition, "TestMethod", ("codeBase", library), ("className", className), ("name", methodName));
        }
        foreach (XmlElement result in run.SelectNodes("t:Results/t:UnitTestResult", names)!)
        {
            Require(ids.TryGetValue(result.GetAttribute("testId"), out var test), "reference");
            var kept = Add(results, "UnitTestResult", ("testId", test.Id), ("testName", test.Name), ("outcome", Outcome(result)));
            if (result.HasAttribute("duration"))
            {
                Require(TimeSpan.TryParse(result.GetAttribute("duration"), CultureInfo.InvariantCulture, out var duration)
                    && duration >= TimeSpan.Zero, "duration");
                // hh alone drops whole days (25 hours became 1), so keep them when present.
                var format = duration.Days > 0 ? @"d\.hh\:mm\:ss\.fffffff" : @"hh\:mm\:ss\.fffffff";
                kept.SetAttribute("duration", duration.ToString(format, CultureInfo.InvariantCulture));
            }
            foreach (var attribute in new[] { "startTime", "endTime" })
                if (result.HasAttribute(attribute)) kept.SetAttribute(attribute, Time(result, attribute));
        }
        var end = Add(root, "ResultSummary", ("outcome", Outcome(summary!)));
        var counters = Add(end, "Counters");
        foreach (var counter in Counters)
        {
            Require(int.TryParse(counts!.GetAttribute(counter), NumberStyles.None, CultureInfo.InvariantCulture, out var value), "counter");
            counters.SetAttribute(counter, value.ToString(CultureInfo.InvariantCulture));
        }
        XmlElement? infos = null;
        foreach (XmlNode text in summary!.SelectNodes("t:RunInfos/t:RunInfo/t:Text", names)!)
        {
            var watchdog = Regex.Match(text.InnerText, @"\AData collector 'Blame' message: The specified inactivity time of (?<time>[0-9]+(?:\.[0-9]+)? (?:minute|second)s?) has elapsed", RegexOptions.IgnoreCase);
            var message = watchdog.Success
                ? $"Data collector 'Blame' message: The specified inactivity time of {watchdog.Groups["time"].Value} has elapsed"
                : string.Join(": ", new[]
                {
                    Regex.IsMatch(text.InnerText, @"\btest run (was )?aborted\b", RegexOptions.IgnoreCase) ? "The test run was aborted" : null,
                    Regex.IsMatch(text.InnerText, "Test host process crashed", RegexOptions.IgnoreCase) ? "Test host process crashed" : null
                }.OfType<string>());
            if (message.Length > 0)
            {
                infos ??= Add(end, "RunInfos");
                Add(Add(infos, "RunInfo"), "Text").InnerText = message;
            }
        }
        return target;
    }

    static string Outcome(XmlElement node)
    {
        var value = node.GetAttribute("outcome");
        Require(Outcomes.Contains(value, StringComparer.Ordinal), "outcome");
        return value;
    }
    static string Time(XmlElement node, string attribute)
    {
        var value = node.GetAttribute(attribute);
        Require(Regex.IsMatch(value, @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z"), "time");
        Require(DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time), "time");
        return time.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
    }
}

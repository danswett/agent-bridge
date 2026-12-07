using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace AgentBridge.Quality;

static class AdapterTrxFixtureCommand
{
    internal const string Usage = """
          adapter-trx-fixture --out-dir DIR --failed-name NAME [--passed N] [--skipped N]
              Writes synthetic adapter TRX, never real test or acceptance evidence.
        """;

    [QualityCommand("adapter-trx-fixture", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var key = args[i];
                if (key is not ("--out-dir" or "--failed-name" or "--passed" or "--skipped")
                    || i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    || !options.TryAdd(key, args[++i]))
                    throw new ArgumentException();
            }
            if (!options.TryGetValue("--out-dir", out var directory) || string.IsNullOrWhiteSpace(directory)
                || !options.TryGetValue("--failed-name", out var name) || string.IsNullOrWhiteSpace(name))
                throw new ArgumentException();
            Write(directory, name, Count("--passed", 1339), Count("--skipped", 2));
            output.WriteLine("Synthetic adapter fixture written; not test or acceptance evidence.");
            return 0;

            int Count(string key, int fallback)
            {
                if (!options.TryGetValue(key, out var value)) return fallback;
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                    throw new ArgumentException();
                return count;
            }
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException
            or NotSupportedException or OverflowException)
        {
            output.WriteLine("adapter-trx-fixture: invalid arguments or unwritable output; no fixture completion claimed.");
            return 2;
        }
    }

    internal static void Write(string directory, string failedName, int passed, int skipped)
    {
        var total = checked(1 + passed + skipped);
        var executed = checked(1 + passed);
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        const string list = "8c84fa94-04c1-424b-9868-57a2d4851a1d";
        XElement Element(string name, params object[] content) => new(ns + name, content);
        var results = Element("Results");
        var definitions = Element("TestDefinitions");
        var entries = Element("TestEntries");
        for (var i = 0; i < total; i++)
        {
            var id = Guid.NewGuid().ToString();
            var execution = Guid.NewGuid().ToString();
            var name = i == 0 ? failedName : $"Example.Tests.Case{i}";
            results.Add(Element("UnitTestResult",
                new XAttribute("executionId", execution), new XAttribute("testId", id), new XAttribute("testName", name),
                new XAttribute("computerName", "runner"), new XAttribute("duration", "00:00:00.001"),
                new XAttribute("startTime", "2026-11-18T21:25:00Z"), new XAttribute("endTime", "2026-11-18T21:25:01Z"),
                new XAttribute("testType", "13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b"),
                new XAttribute("outcome", i == 0 ? "Failed" : i >= executed ? "NotExecuted" : "Passed"),
                new XAttribute("testListId", list), new XAttribute("relativeResultsDirectory", execution), ""));
            if (i == 0)
                results.Elements().Last().Add(Element("Output", Element("ErrorInfo", Element("Message", "Assertion failed."))));
            definitions.Add(Element("UnitTest", new XAttribute("name", name), new XAttribute("storage", "Example.Tests.dll"),
                new XAttribute("id", id), Element("Execution", new XAttribute("id", execution)),
                Element("TestMethod", new XAttribute("codeBase", "Example.Tests.dll"),
                    new XAttribute("adapterTypeName", "executor://xunit/VsTestRunner3/netcore/"),
                    new XAttribute("className", "Example.Tests"), new XAttribute("name", i == 0 ? "Theory" : $"Case{i}"))));
            entries.Add(Element("TestEntry", new XAttribute("testId", id), new XAttribute("executionId", execution),
                new XAttribute("testListId", list)));
        }
        var counters = Element("Counters", new XAttribute("total", total), new XAttribute("executed", executed),
            new XAttribute("passed", passed), new XAttribute("failed", 1));
        foreach (var key in new[] { "error", "timeout", "aborted", "inconclusive", "passedButRunAborted",
            "notRunnable", "notExecuted", "disconnected", "warning", "completed", "inProgress", "pending" })
            counters.Add(new XAttribute(key, 0));
        var run = Element("TestRun", new XAttribute("id", Guid.NewGuid()), new XAttribute("name", "synthetic adapter run"),
            new XAttribute("runUser", "runner"),
            Element("Times", new XAttribute("creation", "2026-11-18T21:24:48Z"), new XAttribute("queuing", "2026-11-18T21:24:48Z"),
                new XAttribute("start", "2026-11-18T21:24:48Z"), new XAttribute("finish", "2026-11-18T21:28:05Z")),
            results, definitions, entries,
            Element("TestLists", Element("TestList", new XAttribute("name", "Results Not in a List"), new XAttribute("id", list))),
            Element("ResultSummary", new XAttribute("outcome", "Failed"), counters,
                Element("RunInfos",
                    Element("RunInfo", new XAttribute("computerName", "runner"), new XAttribute("outcome", "Error"),
                        new XAttribute("timestamp", "2026-11-18T21:28:00Z"),
                        Element("Text", $"[xUnit.net 00:03:16.68]     {failedName} [FAIL]")),
                    Element("RunInfo", new XAttribute("computerName", "runner"), new XAttribute("outcome", "Warning"),
                        new XAttribute("timestamp", "2026-11-18T21:28:04Z"),
                        Element("Text", "Data collector 'Blame' message: All tests finished running, Sequence file will not be generated.")))));
        Directory.CreateDirectory(directory);
        using var writer = new StreamWriter(Path.Combine(directory, "runner_net10.0[2].trx"), false, new UTF8Encoding(false));
        new XDocument(new XDeclaration("1.0", "utf-8", null), run).Save(writer);
    }
}

using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AgentBridge.Quality;

internal sealed record ProductTrxCase(string Assembly, string FullyQualifiedName = "", string Name = "",
    string Outcome = "", bool Empty = false);

internal static class ProductTrx
{
    static IEnumerable<XElement> Children(XElement? node, string name) =>
        node?.Elements().Where(x => Is(x.Name.LocalName, name)) ?? [];
    static XElement? Child(XElement? node, string name) => Children(node, name).FirstOrDefault();
    static string Attr(XElement? node, string name) =>
        node?.Attributes().FirstOrDefault(x => Is(x.Name.LocalName, name))?.Value ?? "";
    static bool Is(string value, string expected) => value.Equals(expected, StringComparison.OrdinalIgnoreCase);
    static bool Digits(string value) => Regex.IsMatch(value, @"^\d+$");

    public static IEnumerable<ProductTrxCase> Read(string directory, bool allowEmpty = false)
    {
        var files = Directory.GetFiles(directory, "*.trx", new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            IgnoreInaccessible = false
        });
        if (files.Length == 0) throw new InvalidDataException($"No TRX evidence in {directory}.");
        foreach (var file in files)
        {
            var run = XDocument.Load(file).Root;
            var summary = Child(Is(run?.Name.LocalName ?? "", "TestRun") ? run : null, "ResultSummary");
            var rows = Children(Child(run, "Results"), "UnitTestResult").ToArray();
            var counters = Child(summary, "Counters");
            string[] required = ["total", "executed", "passed", "failed", "error", "aborted", "timeout"];
            if (counters is null || required.Any(key => !Digits(Attr(counters, key))))
                throw new InvalidDataException("TRX counters are missing or malformed.");
            var failedNames = rows.Where(row => Is(Attr(row, "outcome"), "Failed") &&
                (Child(Child(Child(row, "Output"), "ErrorInfo"), "Message")?.Value.Length ?? 0) > 0)
                .Select(row => Attr(row, "testName")).ToHashSet(StringComparer.Ordinal);
            foreach (var info in Children(Child(summary, "RunInfos"), "RunInfo"))
            {
                if (!Is(Attr(info, "outcome"), "Error")) continue;
                // xUnit assertion errors are retryable only with exact, backed adapter diagnostics.
                var match = Regex.Match(Child(info, "Text")?.Value.Trim() ?? "",
                    @"\A\[xUnit\.net \d+:\d{2}:\d{2}\.\d+\][ \t]+(?<name>[^\r\n]+) \[FAIL\]\z");
                if (!match.Success || !failedNames.Contains(match.Groups["name"].Value))
                    throw new InvalidDataException($"Non-test run error in {Path.GetFileName(file)}; refusing recovery.");
            }
            var counts = required.ToDictionary(key => key, key => int.Parse(Attr(counters, key), CultureInfo.InvariantCulture));
            if (!new[] { "Completed", "Passed", "Failed" }.Any(value => Is(Attr(summary, "outcome"), value)) ||
                rows.Any(row => !new[] { "Passed", "Failed", "NotExecuted" }.Any(value => Is(Attr(row, "outcome"), value))) ||
                counts["total"] != rows.Length || counts["failed"] != rows.Count(row => Is(Attr(row, "outcome"), "Failed")) ||
                counts["passed"] != rows.Count(row => Is(Attr(row, "outcome"), "Passed")) ||
                counts["executed"] != counts["passed"] + counts["failed"] ||
                counts["error"] != 0 || counts["aborted"] != 0 || counts["timeout"] != 0)
                throw new InvalidDataException($"Incomplete or non-test failure in {Path.GetFileName(file)}; refusing recovery.");
            var definitions = new Dictionary<string, XElement?>(StringComparer.OrdinalIgnoreCase);
            foreach (var definition in Children(Child(run, "TestDefinitions"), "UnitTest"))
            {
                var id = Attr(definition, "id");
                if (id.Length == 0) throw new InvalidDataException("TRX definition is missing its test ID.");
                // Once duplicated, an ID stays ambiguous even if a third definition follows.
                if (!definitions.TryAdd(id, definition)) definitions[id] = null;
            }
            if (allowEmpty && rows.Length == 0)
            {
                if (definitions.Count != 0 || !new[] { "Completed", "Passed" }.Any(value => Is(Attr(summary, "outcome"), value)) ||
                    counters.Attributes().Any(a => !Digits(a.Value) || long.Parse(a.Value, CultureInfo.InvariantCulture) != 0))
                    throw new InvalidDataException("Invalid empty TRX.");
                yield return new("", Empty: true);
            }
            foreach (var row in rows)
            {
                var id = Attr(row, "testId");
                var definition = definitions.GetValueOrDefault(id);
                if (id.Length == 0 || definition is null)
                    throw new InvalidDataException($"Missing or ambiguous TRX definition for {Attr(row, "testName")}.");
                var method = Child(definition, "TestMethod");
                var className = Attr(method, "className");
                var methodName = Attr(method, "name");
                var name = Attr(row, "testName");
                var storage = Attr(definition, "storage");
                if (className.Length == 0 || methodName.Length == 0 || name.Length == 0 || storage.Length == 0)
                    throw new InvalidDataException("TRX does not identify a test case and its assembly.");
                yield return new(Path.GetFileNameWithoutExtension(storage), $"{className}.{methodName.Split('(', 2)[0]}",
                    name, Attr(row, "outcome"));
            }
        }
    }
}

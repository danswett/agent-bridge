using System.Xml;
using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

public sealed class ProductTrxTests : IDisposable
{
    readonly string root = Fixture.ScratchFolder();
    public void Dispose() => Fixture.Delete(root);
    const string FailedName = "Example.Tests.Theory(value: \"  unfinished (draft)|a&b  \")";
    static readonly XNamespace Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
    static XElement Adapter(int passed = 2, int skipped = 2)
    {
        var results = new XElement(Ns + "Results");
        var definitions = new XElement(Ns + "TestDefinitions");
        for (var i = 0; i < passed + skipped + 1; i++)
        {
            var name = i == 0 ? FailedName : $"Example.Tests.Case{i}";
            results.Add(new XElement(Ns + "UnitTestResult", new XAttribute("testId", $"id{i}"),
                new XAttribute("testName", name),
                new XAttribute("outcome", i == 0 ? "Failed" : i <= passed ? "Passed" : "NotExecuted"),
                i == 0 ? new XElement(Ns + "Output", new XElement(Ns + "ErrorInfo",
                    new XElement(Ns + "Message", "Assertion failed."))) : null));
            definitions.Add(new XElement(Ns + "UnitTest", new XAttribute("id", $"id{i}"),
                new XAttribute("storage", "Example.Tests.dll"), new XElement(Ns + "TestMethod",
                    new XAttribute("className", "Example.Tests"),
                    new XAttribute("name", i == 0 ? "Theory(value: 1)" : $"Case{i}"))));
        }
        return new XElement(Ns + "TestRun", results, definitions, new XElement(Ns + "ResultSummary",
            new XAttribute("outcome", "Failed"), new XElement(Ns + "Counters",
                new XAttribute("total", passed + skipped + 1), new XAttribute("executed", passed + 1),
                new XAttribute("passed", passed), new XAttribute("failed", 1), new XAttribute("error", 0),
                new XAttribute("aborted", 0), new XAttribute("timeout", 0), new XAttribute("notExecuted", 0)),
            new XElement(Ns + "RunInfos", new XElement(Ns + "RunInfo", new XAttribute("outcome", "Error"),
                new XElement(Ns + "Text", $"[xUnit.net 00:03:16.68]     {FailedName} [FAIL]")),
                new XElement(Ns + "RunInfo", new XAttribute("outcome", "Warning"),
                    new XElement(Ns + "Text", "Data collector 'Blame' message: All tests finished running.")))));
    }
    ProductTrxCase[] Read(XElement run, bool allowEmpty = false)
    {
        run.Save(Path.Combine(root, "runner_net10.0[2].trx"));
        return ProductTrx.Read(root, allowEmpty).ToArray();
    }
    static XElement Counter(XElement run) => run.Element(Ns + "ResultSummary")!.Element(Ns + "Counters")!;
    static XElement FirstResult(XElement run) => run.Element(Ns + "Results")!.Elements().First();
    static XElement Diagnostic(XElement run) => run.Descendants(Ns + "Text").First();

    [Theory]
    [InlineData(1339, 2)]
    [InlineData(3450, 0)]
    public void Adapter_counts_failed_diagnostic_skips_and_theory_identity_are_preserved(int passed, int skipped)
    {
        var rows = Read(Adapter(passed, skipped));
        Assert.Equal(passed + skipped + 1, rows.Length);
        Assert.Equal(passed, rows.Count(row => row.Outcome == "Passed"));
        Assert.Equal(skipped, rows.Count(row => row.Outcome == "NotExecuted"));
        Assert.Equal(new("Example.Tests", "Example.Tests.Theory", FailedName, "Failed"),
            Assert.Single(rows, row => row.Outcome == "Failed"));
    }
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("urn:synthetic-adapter", false)]
    [InlineData("urn:synthetic-adapter", true)]
    public void Namespace_independent_paths_and_case_insensitive_XML_names_and_outcomes_match_the_script(string ns, bool lowerNames)
    {
        var run = Adapter();
        foreach (var outcome in run.Descendants().Attributes("outcome")) outcome.Value = outcome.Value.ToLowerInvariant();
        foreach (var element in run.DescendantsAndSelf())
        {
            element.Name = XName.Get(lowerNames ? element.Name.LocalName.ToLowerInvariant() : element.Name.LocalName, ns);
            if (!lowerNames) continue;
            foreach (var attribute in element.Attributes().ToArray())
            {
                element.SetAttributeValue(attribute.Name.LocalName.ToUpperInvariant(), attribute.Value);
                attribute.Remove();
            }
        }
        var rows = Read(run);
        Assert.Equal(5, rows.Length);
        Assert.Equal("failed", rows[0].Outcome);
    }
    [Theory]
    [InlineData("Completed")]
    [InlineData("Passed")]
    [InlineData("Failed")]
    public void Complete_summary_outcomes_are_accepted_even_when_a_test_failed(string outcome)
    {
        var run = Adapter();
        run.Element(Ns + "ResultSummary")!.SetAttributeValue("outcome", outcome);
        Assert.Single(Read(run), row => row.Outcome == "Failed");
    }
    [Fact]
    public void Missing_counter_elements_and_overflow_cannot_be_classified_as_complete()
    {
        var run = Adapter();
        Counter(run).SetAttributeValue("total", "2147483648");
        Assert.Throws<OverflowException>(() => Read(run));
        Counter(run).Remove();
        Assert.Equal("TRX counters are missing or malformed.", Assert.Throws<InvalidDataException>(() => Read(run)).Message);
    }
    [Theory]
    [InlineData("total")]
    [InlineData("executed")]
    [InlineData("passed")]
    [InlineData("failed")]
    [InlineData("error")]
    [InlineData("aborted")]
    [InlineData("timeout")]
    public void Every_required_counter_must_exist_and_be_numeric(string name)
    {
        var run = Adapter();
        foreach (var value in new[] { "", "-1", "1.5", "invalid" })
        {
            Counter(run).SetAttributeValue(name, value);
            Assert.Equal("TRX counters are missing or malformed.", Assert.Throws<InvalidDataException>(() => Read(run)).Message);
        }
        Counter(run).Attribute(name)!.Remove();
        Assert.Throws<InvalidDataException>(() => Read(run));
    }
    [Theory]
    [InlineData("total")]
    [InlineData("executed")]
    [InlineData("passed")]
    [InlineData("failed")]
    [InlineData("error")]
    [InlineData("aborted")]
    [InlineData("timeout")]
    [InlineData("summary")]
    [InlineData("row")]
    public void Incomplete_counts_and_non_test_outcomes_refuse_recovery(string mutation)
    {
        var run = Adapter();
        if (mutation == "summary") run.Element(Ns + "ResultSummary")!.SetAttributeValue("outcome", "Aborted");
        else if (mutation == "row") run.Element(Ns + "Results")!.Elements().Last().SetAttributeValue("outcome", "Timeout");
        else Counter(run).SetAttributeValue(mutation, "9");
        Assert.StartsWith("Incomplete or non-test failure", Assert.Throws<InvalidDataException>(() => Read(run)).Message);
    }
    [Theory]
    [InlineData("missing-definition")]
    [InlineData("duplicate")]
    [InlineData("triple")]
    [InlineData("case-duplicate")]
    [InlineData("missing-id")]
    [InlineData("unknown-id")]
    [InlineData("definition-id")]
    [InlineData("className")]
    [InlineData("name")]
    [InlineData("storage")]
    [InlineData("testName")]
    public void Missing_or_ambiguous_test_and_assembly_identities_are_refused(string mutation)
    {
        var run = Adapter();
        var definitions = run.Element(Ns + "TestDefinitions")!;
        var definition = definitions.Elements().First();
        switch (mutation)
        {
            case "missing-definition": definition.Remove(); break;
            case "duplicate": definitions.Add(new XElement(definition)); break;
            case "triple": definitions.Add(new XElement(definition), new XElement(definition)); break;
            case "case-duplicate":
                var duplicate = new XElement(definition);
                duplicate.SetAttributeValue("id", "ID0");
                definitions.Add(duplicate);
                break;
            case "missing-id": FirstResult(run).Attribute("testId")!.Remove(); break;
            case "unknown-id": FirstResult(run).SetAttributeValue("testId", "unknown"); break;
            case "definition-id": definition.Attribute("id")!.Remove(); break;
            case "className":
            case "name": definition.Element(Ns + "TestMethod")!.Attribute(mutation)!.Remove(); break;
            case "storage": definition.Attribute("storage")!.Remove(); break;
            case "testName": run.Element(Ns + "Results")!.Elements().Last().Attribute("testName")!.Remove(); break;
        }
        var expected = mutation switch
        {
            "definition-id" => "TRX definition is missing its test ID.",
            "className" or "name" or "storage" or "testName" => "TRX does not identify a test case and its assembly.",
            _ => "Missing or ambiguous TRX definition"
        };
        Assert.StartsWith(expected, Assert.Throws<InvalidDataException>(() => Read(run)).Message);
    }
    [Theory]
    [InlineData("foreign")]
    [InlineData("unbacked")]
    [InlineData("passed")]
    [InlineData("case")]
    [InlineData("adapter-case")]
    [InlineData("missing-detail")]
    [InlineData("empty-detail")]
    [InlineData("extra")]
    [InlineData("multiline")]
    public void Only_the_exact_case_sensitive_failed_name_with_error_detail_backs_a_run_error(string mutation)
    {
        var run = Adapter();
        var text = Diagnostic(run);
        switch (mutation)
        {
            case "foreign": text.Value = "Data collector 'Blame' error: test host crashed."; break;
            case "unbacked": text.Value = "[xUnit.net 00:03:16.68]     Example.Tests.Other [FAIL]"; break;
            case "passed": text.Value = "[xUnit.net 00:03:16.68]     Example.Tests.Case1 [FAIL]"; break;
            case "case": text.Value = text.Value.Replace("Theory", "theory"); break;
            case "adapter-case": text.Value = text.Value.Replace("xUnit.net", "xunit.net"); break;
            case "missing-detail": FirstResult(run).Element(Ns + "Output")!.Remove(); break;
            case "empty-detail": run.Descendants(Ns + "Message").Single().Value = ""; break;
            case "extra":
                text.Parent!.Parent!.Add(new XElement(Ns + "RunInfo", new XAttribute("outcome", "Error"),
                    new XElement(Ns + "Text", "Coverage collection failed.")));
                break;
            case "multiline": text.Value += "\nTest host crashed."; break;
        }
        Assert.StartsWith("Non-test run error", Assert.Throws<InvalidDataException>(() => Read(run)).Message);
    }
    [Fact]
    public void Run_diagnostics_trim_outer_whitespace_and_accept_tabs_but_do_not_require_errors()
    {
        var run = Adapter();
        Diagnostic(run).Value = $"\r\n [xUnit.net 0:03:16.680]\t{FailedName} [FAIL] \r\n";
        Assert.Equal(5, Read(run).Length);
        run.Element(Ns + "ResultSummary")!.Element(Ns + "RunInfos")!.Remove();
        FirstResult(run).Element(Ns + "Output")!.Remove();
        FirstResult(run).SetAttributeValue("testId", "ID0");
        Assert.Equal(5, Read(run).Length);
    }
    [Theory]
    [InlineData("Completed")]
    [InlineData("Passed")]
    public void AllowEmpty_returns_a_marker_only_for_a_complete_zero_run(string outcome)
    {
        var run = Adapter();
        run.Element(Ns + "Results")!.RemoveNodes();
        run.Element(Ns + "TestDefinitions")!.RemoveNodes();
        var summary = run.Element(Ns + "ResultSummary")!;
        summary.SetAttributeValue("outcome", outcome);
        summary.Element(Ns + "RunInfos")!.Remove();
        foreach (var counter in Counter(run).Attributes()) counter.Value = "0";
        Assert.Empty(Read(run));
        Assert.Equal(new("", Empty: true), Assert.Single(Read(run, allowEmpty: true)));
        foreach (var value in new[] { "1", "invalid" })
        {
            Counter(run).SetAttributeValue("notExecuted", value);
            Assert.Equal("Invalid empty TRX.", Assert.Throws<InvalidDataException>(() => Read(run, true)).Message);
        }
        Counter(run).SetAttributeValue("notExecuted", "0");
        summary.SetAttributeValue("outcome", "Failed");
        Assert.Throws<InvalidDataException>(() => Read(run, true));
        summary.SetAttributeValue("outcome", outcome);
        run.Element(Ns + "TestDefinitions")!.Add(new XElement(Ns + "UnitTest", new XAttribute("id", "orphan")));
        Assert.Throws<InvalidDataException>(() => Read(run, true));
    }
    [Fact]
    public void Missing_or_malformed_evidence_is_never_an_empty_run_and_nested_results_are_not_read()
    {
        Directory.CreateDirectory(Path.Combine(root, "retry"));
        Adapter().Save(Path.Combine(root, "retry", "nested.trx"));
        Assert.Throws<InvalidDataException>(() => ProductTrx.Read(root, true).ToArray());
        File.WriteAllText(Path.Combine(root, "broken.trx"), "<broken>");
        Assert.Throws<XmlException>(() => ProductTrx.Read(root).ToArray());
        File.Delete(Path.Combine(root, "broken.trx"));
        Read(Adapter());
        Adapter(0, 0).Save(Path.Combine(root, "other.TRX"));
        Assert.Equal(6, ProductTrx.Read(root).Count());
    }
}

using System.Globalization;
using System.Xml.Linq;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class TrxSanitizeCommandTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "trx-sanitize-" + Guid.NewGuid().ToString("N"));
    static readonly XNamespace Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
    const string Secret = "Cinder-private-secret";
    internal static string Fixture => $$"""
        <TestRun xmlns="{{Ns}}" name="{{Secret}}" id="{{Secret}}">
          <Times start="2026-01-02T03:04:05+01:00" finish="2026-01-02T03:05:05Z" creation="{{Secret}}" />
          <TestDefinitions><UnitTest id="{{Secret}}" name="{{Secret}}" storage="{{Secret}}">
            <TestMethod className="Tests.Outer+Inner`1" name="Check" codeBase="C:\{{Secret}}\Tests.dll" adapterTypeName="{{Secret}}" />
          </UnitTest></TestDefinitions>
          <Results><UnitTestResult testId="{{Secret}}" testName="{{Secret}}" outcome="Passed" duration="00:00:01.25"
            startTime="2026-01-02T03:04:05Z" endTime="2026-01-02T03:04:06.25Z" computerName="{{Secret}}" executionId="{{Secret}}">
            <Output><StdOut>{{Secret}}</StdOut><ErrorInfo><Message>{{Secret}}</Message><StackTrace>{{Secret}}</StackTrace></ErrorInfo></Output>
            <ResultFiles><ResultFile path="{{Secret}}" /></ResultFiles><Arguments>{{Secret}}</Arguments>
          </UnitTestResult></Results>
          <ResultSummary outcome="Passed" private="{{Secret}}">
            <Counters total="1" executed="1" passed="1" failed="0" error="0" timeout="0" aborted="0" inconclusive="0"
              passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" secret="{{Secret}}" />
            <RunInfos>
              <RunInfo computerName="{{Secret}}"><Text>test run aborted: Test host process crashed {{Secret}}</Text></RunInfo>
              <RunInfo><Text>Data collector 'Blame' message: The specified inactivity time of 5.5 minutes has elapsed {{Secret}}</Text></RunInfo>
              <RunInfo><Text>{{Secret}}</Text></RunInfo>
            </RunInfos>
          </ResultSummary>
          <Unknown secret="{{Secret}}">{{Secret}}</Unknown>
          <Results xmlns="urn:private"><UnitTestResult testId="{{Secret}}" outcome="{{Secret}}" /></Results>
        </TestRun>
        """;

    public TrxSanitizeCommandTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, true);
    (int Code, string Text) Run(params string[] args)
    {
        using var output = new StringWriter();
        return (Program.Run(["trx-sanitize", .. args], output), output.ToString());
    }
    string Input(string text)
    {
        var path = Path.Combine(directory, "input.trx");
        File.WriteAllText(path, text);
        return path;
    }
    string Out => Path.Combine(directory, "sanitized.trx");

    [Fact]
    public void Rebuild_is_deterministic_allowlisted_and_keeps_only_fixed_messages()
    {
        var input = Input(Fixture);
        var result = Run("--input", input, "--out", Out, "--private-name", "Cinder");
        Assert.Equal(0, result.Code);
        var first = File.ReadAllBytes(Out);
        Assert.Equal(0, Run("--input", input, "--out", Out + ".second", "--private-name", "Cinder").Code);
        Assert.Equal(first, File.ReadAllBytes(Out + ".second"));
        Assert.Equal(Fixture, File.ReadAllText(input));
        var xml = XDocument.Load(Out);
        Assert.DoesNotContain(Secret, xml.ToString() + result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.All(xml.Descendants(), e => Assert.Equal(Ns, e.Name.Namespace));
        Assert.DoesNotContain(xml.Root!.Attributes(), a => !a.IsNamespaceDeclaration);
        Assert.Equal(new[] { "Times", "Results", "TestDefinitions", "ResultSummary" }, xml.Root.Elements().Select(e => e.Name.LocalName));
        var definition = xml.Descendants(Ns + "UnitTest").Single();
        Assert.Equal("00000001-0000-0000-0000-000000000000", (string?)definition.Attribute("id"));
        Assert.Equal("tests.dll", (string?)definition.Attribute("storage"));
        Assert.Equal("Tests.dll", (string?)definition.Element(Ns + "TestMethod")!.Attribute("codeBase"));
        var test = xml.Descendants(Ns + "UnitTestResult").Single();
        Assert.Equal((string?)definition.Attribute("id"), (string?)test.Attribute("testId"));
        Assert.Equal("Tests.Outer+Inner`1.Check", (string?)test.Attribute("testName"));
        Assert.Equal("00:00:01.2500000", (string?)test.Attribute("duration"));
        Assert.Equal("2026-01-02T02:04:05.0000000+00:00", (string?)xml.Descendants(Ns + "Times").Single().Attribute("start"));
        Assert.Equal(new[] { "The test run was aborted: Test host process crashed",
            "Data collector 'Blame' message: The specified inactivity time of 5.5 minutes has elapsed" },
            xml.Descendants(Ns + "Text").Select(t => t.Value));
        Assert.Equal(16, xml.Descendants(Ns + "Counters").Single().Attributes().Count());
        Assert.Empty(test.Elements());
    }

    [Theory]
    [InlineData("", "xml")]
    [InlineData("<TestRun>", "xml")]
    [InlineData("<!DOCTYPE TestRun [<!ENTITY private SYSTEM 'file:///private-secret'>]>", "xml")]
    [InlineData("<TestRun>&private;</TestRun>", "xml")]
    [InlineData("<TestRun xmlns='urn:wrong' />", "root")]
    [InlineData("<Other />", "root")]
    public void Unsafe_or_unreadable_xml_never_creates_output_or_echoes_source(string xml, string code)
    {
        var result = Run("--input", Input(xml), "--out", Out);
        Assert.Equal(1, result.Code);
        Assert.Equal($"trx-sanitize: file 1 code={code}{Environment.NewLine}", result.Text);
        Assert.False(File.Exists(Out));
    }

    [Fact]
    public void Even_a_valid_document_with_an_unused_DTD_is_refused()
    {
        var result = Run("--input", Input("<!DOCTYPE TestRun [<!ENTITY private 'private-secret'>]>" + Fixture), "--out", Out);
        Assert.Equal($"trx-sanitize: file 1 code=xml{Environment.NewLine}", result.Text);
        Assert.Equal(1, result.Code);
        Assert.False(File.Exists(Out));
    }

    [Theory]
    [InlineData("Times", "Missing", "structure")]
    [InlineData("Counters", "Missing", "structure")]
    [InlineData("TestMethod", "Missing", "definition")]
    [InlineData("testId=\"Cinder-private-secret\"", "testId=\"orphan\"", "reference")]
    [InlineData("name=\"Check\"", "name=\"Check(secret)\"", "name")]
    [InlineData("Tests.Outer+Inner`1", "C:\\private", "name")]
    [InlineData("Tests.dll", "Tests.exe", "name")]
    [InlineData("Tests.dll", "Tests.DLL", "name")]
    [InlineData("outcome=\"Passed\"", "outcome=\"secret\"", "outcome")]
    [InlineData("duration=\"00:00:01.25\"", "duration=\"secret\"", "duration")]
    [InlineData("duration=\"00:00:01.25\"", "duration=\"-00:00:01\"", "duration")]
    [InlineData("2026-01-02T03:04:05+01:00", "secret", "time")]
    [InlineData("2026-01-02T03:04:05+01:00", "2026-01-02T03:04:05", "time")]
    [InlineData("2026-01-02T03:04:05+01:00", "03:04:05", "time")]
    [InlineData("2026-01-02T03:04:05+01:00", "03:04:05Z", "time")]
    [InlineData("2026-01-02T03:04:05+01:00", "2026-01-02", "time")]
    [InlineData("2026-01-02T03:04:05+01:00", "2026-01-02Z", "time")]
    [InlineData("total=\"1\"", "total=\"-1\"", "counter")]
    [InlineData("total=\"1\"", "total=\"2147483648\"", "counter")]
    [InlineData("total=\"1\"", "total=\"secret\"", "counter")]
    [InlineData("total=\"1\"", "", "counter")]
    [InlineData("</TestDefinitions>", "<UnitTest id=\"Cinder-private-secret\" /></TestDefinitions>", "definition")]
    public void Invalid_kept_fields_fail_with_fixed_codes(string before, string after, string code)
    {
        var result = Run("--input", Input(Fixture.Replace(before, after, StringComparison.Ordinal)), "--out", Out);
        Assert.Equal(1, result.Code);
        Assert.Equal($"trx-sanitize: file 1 code={code}{Environment.NewLine}", result.Text);
        Assert.False(File.Exists(Out));
    }
    [Theory]
    [InlineData("Cinder", "cinder", 1)]
    [InlineData("Cinder", "XCinderX", 0)]
    [InlineData("a.b", "a.b", 1)]
    [InlineData("a.b", "axb", 0)]
    [InlineData("runner", "runner", 0)]
    [InlineData("runneradmin", "runneradmin", 0)]
    [InlineData("root", "root", 0)]
    [InlineData("system", "system", 0)]
    public void Explicit_private_names_use_escaped_word_boundaries_and_account_exemptions(string supplied, string name, int code)
    {
        var result = Run("--input", Input(Fixture.Replace("Tests.Outer+Inner`1", name, StringComparison.Ordinal)), "--out", Out, "--private-name", supplied);
        Assert.Equal(code, result.Code);
        if (code != 0) Assert.Equal($"trx-sanitize: file 1 code=private{Environment.NewLine}", result.Text);
    }

    [Theory]
    [InlineData("Cinder")]
    [InlineData("Tests.Cinder")]
    public void A_private_name_spanning_the_class_and_method_join_is_refused(string className)
    {
        var fixture = Fixture.Replace("Tests.Outer+Inner`1", className, StringComparison.Ordinal);
        var result = Run("--input", Input(fixture), "--out", Out, "--private-name", "Cinder.Check");
        Assert.Equal((1, $"trx-sanitize: file 1 code=private{Environment.NewLine}"), result);
        Assert.False(File.Exists(Out));
    }

    [Theory]
    [InlineData("Cinder", false)]
    [InlineData("C\u0131nder", false)]
    [InlineData("cinder", true)]
    public void Private_names_match_case_insensitively_under_a_turkish_culture(string name, bool assembly)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        try
        {
            var fixture = assembly
                ? Fixture.Replace("Tests.dll", "CINDER.dll", StringComparison.Ordinal)
                : Fixture.Replace("Tests.Outer+Inner`1", name.ToUpper(CultureInfo.CurrentCulture), StringComparison.Ordinal).Replace("\"Check\"", "\"CHECK\"", StringComparison.Ordinal);
            Assert.Equal((1, $"trx-sanitize: file 1 code=private{Environment.NewLine}"),
                Run("--input", Input(fixture), "--out", Out, "--private-name", assembly ? name : name + ".Check"));
            Assert.False(File.Exists(Out));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public void A_duration_of_a_day_or_more_keeps_its_days()
    {
        Assert.Equal(0, Run("--input", Input(Fixture.Replace("00:00:01.25", "1.01:00:00", StringComparison.Ordinal)), "--out", Out).Code);
        Assert.Equal("1.01:00:00.0000000", (string?)XDocument.Load(Out).Descendants(Ns + "UnitTestResult").Single().Attribute("duration"));
    }

    [Fact]
    public void Numbered_machine_words_and_private_methods_and_assemblies_are_rejected()
    {
        var fixtures = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "tests", "AgentBridge.Quality.Tests", "Fixtures");
        var words = System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(fixtures, "trx-sanitize-private.json")))!;
        foreach (var word in words)
        {
            var result = Run("--input", Input(Fixture.Replace("Tests.Outer+Inner`1", word, StringComparison.Ordinal)), "--out", Out);
            Assert.Equal(word.StartsWith('x') ? 0 : 1, result.Code);
        }
        File.Delete(Out);
        foreach (var (before, after) in new[] { ("name=\"Check\"", "name=\"Cinder\""), ("Tests.dll", "Cinder.dll") })
            Assert.Equal(1, Run("--input", Input(Fixture.Replace(before, after, StringComparison.Ordinal)),
                "--out", Out, "--private-name", "Cinder").Code);
    }

    [Theory]
    [InlineData(600, 0)]
    [InlineData(601, 1)]
    public void Identity_length_is_bounded_and_result_joins_ignore_case(int length, int code)
    {
        var fixture = Fixture.Replace("name=\"Check\"", $"name=\"{new string('a', length)}\"", StringComparison.Ordinal)
            .Replace("testId=\"Cinder-private-secret\"", "testId=\"CINDER-PRIVATE-SECRET\"", StringComparison.Ordinal);
        Assert.Equal(code, Run("--input", Input(fixture), "--out", Out).Code);
    }

    [Fact]
    public void Existing_output_missing_input_and_bad_arguments_fail_without_overwrite_or_raw_fallback()
    {
        var input = Input(Fixture);
        File.WriteAllText(Out, "existing");
        Assert.Equal(1, Run("--input", input, "--out", Out).Code);
        Assert.Equal("existing", File.ReadAllText(Out));
        Assert.Equal(1, Run("--input", input + ".missing", "--out", Out + ".missing").Code);
        Assert.False(File.Exists(Out + ".missing"));
        foreach (string[] args in new[] { Array.Empty<string>(), new[] { "--input" }, new[] { "--secret", Secret },
            new[] { "--input", input, "--input", input, "--out", Out }, new[] { "--input", "", "--out", Out } })
            Assert.Equal($"trx-sanitize: file 1 code=args{Environment.NewLine}", Run(args).Text);
    }
}

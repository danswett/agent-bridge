using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

// Cases from the retired quality/test-ci-diagnostics.ps1 that StageCiDiagnosticsCommandTests did not already cover.
public sealed class StageCiDiagnosticsRetiredCaseTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "stage-diagnostics-retired-" + Guid.NewGuid().ToString("N"));
    string Results => Path.Combine(root, "input");
    string Out => Path.Combine(root, "out");

    public StageCiDiagnosticsRetiredCaseTests() => Directory.CreateDirectory(Results);
    public void Dispose() => Directory.Delete(root, true);
    void Write(string name, string text) => File.WriteAllText(Path.Combine(Results, name), text);
    (int Code, string Text) Run(string kind, params string[] extra)
    {
        using var output = new StringWriter();
        return (Program.Run(["stage-ci-diagnostics", "--kind", kind, "--results", Results, "--out", Out, .. extra], output), output.ToString());
    }

    [Theory]
    [InlineData("coverage", """<coverage line-rate="private-canary" branch-rate="0.25" lines-covered="10" lines-valid="20" branches-covered="1" branches-valid="4" />""")]
    [InlineData("selftest", "{")]
    [InlineData("selftest", """{"failed":true,"exitCode":"C:\\private-canary","failedChecks":[]}""")]
    public void Unsafe_input_fails_closed_without_echoing_it(string kind, string text)
    {
        Write("ok.trx", TrxSanitizeCommandTests.Fixture);
        Write(kind == "coverage" ? "coverage.cobertura.xml" : "app-exit-cause.json", text);
        Assert.Equal((1, $"stage-ci-diagnostics: input refused; nothing published.{Environment.NewLine}"), Run(kind));
        Assert.False(Directory.Exists(Out));
    }

    [Fact]
    public void Selftest_failure_and_retry_keep_typed_counts_and_result_presence()
    {
        var retry = Directory.CreateDirectory(Path.Combine(root, "retry"));
        const string cause = """{"failed":true,"exitCode":1,"failedChecks":["private-canary","private-canary"],"stderr":"private-canary"}""";
        foreach (var directory in new[] { Results, retry.FullName })
        {
            File.WriteAllText(Path.Combine(directory, "app-exit-cause.json"), cause);
            File.WriteAllText(Path.Combine(directory, "result.json"), """{"path":"private-canary"}""");
        }
        var result = Run("selftest", "--retry-results", retry.FullName);
        Assert.Equal(0, result.Code);
        Assert.Equal(2, Directory.GetFiles(Out).Length);
        using var first = JsonDocument.Parse(File.ReadAllText(Path.Combine(Out, "attempt-1.json")));
        Assert.Equal(4, first.RootElement.EnumerateObject().Count());
        Assert.True(first.RootElement.GetProperty("failed").GetBoolean());
        Assert.Equal(1, first.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal(2, first.RootElement.GetProperty("failedCheckCount").GetInt32());
        Assert.True(first.RootElement.GetProperty("resultPresent").GetBoolean());
        Assert.DoesNotContain("private-canary", string.Join("", Directory.GetFiles(Out).Select(File.ReadAllText)) + result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"failed":false,"exitCode":0,"failedChecks":[]}""", false, "0")]
    [InlineData("""{"failed":true,"exitCode":null,"failedChecks":[]}""", true, "null")]
    public void Success_and_timeout_evidence_with_no_failed_checks_is_published_unchanged(string cause, bool failed, string exit)
    {
        Write("app-exit-cause.json", cause);
        Assert.Equal(0, Run("selftest").Code);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(Out, "attempt-1.json")));
        Assert.Equal(failed, summary.RootElement.GetProperty("failed").GetBoolean());
        Assert.Equal(exit, summary.RootElement.GetProperty("exitCode").GetRawText());
        Assert.Equal(0, summary.RootElement.GetProperty("failedCheckCount").GetInt32());
    }
}

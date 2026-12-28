using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class StageCiDiagnosticsCommandTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "stage-diagnostics-" + Guid.NewGuid().ToString("N"));
    string Results => Path.Combine(root, "input");
    string Out => Path.Combine(root, "out");
    const string Coverage = """
        <coverage line-rate="0.5" branch-rate="0.25" lines-covered="10" lines-valid="20" branches-covered="1" branches-valid="4">
          <sources><source>C:\private-canary</source></sources><packages secret="private-canary" />
        </coverage>
        """;
    const string Cause = """{"failed":true,"exitCode":1,"failedChecks":["private-canary"],"stderr":"private-canary"}""";

    public StageCiDiagnosticsCommandTests() => Directory.CreateDirectory(Results);
    public void Dispose() => Directory.Delete(root, true);
    void Write(string name, string text) => File.WriteAllText(Path.Combine(Results, name), text);
    (int Code, string Text) Run(string kind, params string[] extra)
    {
        using var output = new StringWriter();
        return (Program.Run(["stage-ci-diagnostics", "--kind", kind, "--results", Results, "--out", Out, .. extra], output), output.ToString());
    }

    [Theory]
    [InlineData("coverage", false)]
    [InlineData("coverage", true)]
    [InlineData("selftest", false)]
    [InlineData("selftest", true)]
    public void Fresh_output_with_a_trailing_separator_is_published(string kind, bool alternate)
    {
        Write("ok.trx", TrxSanitizeCommandTests.Fixture);
        Write("app-exit-cause.json", Cause);
        var separator = alternate ? Path.AltDirectorySeparatorChar : Path.DirectorySeparatorChar;
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["stage-ci-diagnostics", "--kind", kind, "--results", Results,
            "--out", Out + separator], output));
        Assert.True(File.Exists(Path.Combine(Out, kind == "coverage" ? "coverage-summary.json" : "attempt-1.json")));
        Assert.Empty(Directory.GetDirectories(root, "*.stage-*"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Coverage_rebuilds_TRX_with_retry_markers_and_only_numeric_summary(bool coverage)
    {
        Write("private-canary.trx", TrxSanitizeCommandTests.Fixture);
        Write("bad.trx", "<private-canary");
        var retry = Directory.CreateDirectory(Path.Combine(Results, "retry-private-canary"));
        File.WriteAllText(Path.Combine(retry.FullName, "private-canary.trx"), TrxSanitizeCommandTests.Fixture);
        if (coverage) Write("coverage.cobertura.xml", Coverage);
        var result = Run("coverage");
        Assert.Equal(0, result.Code);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(Out, "trx"), "*.trx", SearchOption.AllDirectories).Length);
        Assert.Single(Directory.GetFiles(Path.Combine(Out, "trx", "retry-results"), "*.trx"));
        Assert.Contains("<NotPublished />", File.ReadAllText(Path.Combine(Out, "trx", "not-published-1.trx")), StringComparison.Ordinal);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(Out, "coverage-summary.json")));
        Assert.Equal(coverage, summary.RootElement.GetProperty("available").GetBoolean());
        Assert.Equal(coverage ? 7 : 1, summary.RootElement.EnumerateObject().Count());
        if (coverage) Assert.Equal(10, summary.RootElement.GetProperty("lines-covered").GetInt32());
        Assert.DoesNotContain("private-canary", string.Join("", Directory.GetFiles(Out, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetFileName(p) + File.ReadAllText(p))) + result.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("true", "1")]
    [InlineData("false", "0")]
    [InlineData("true", "null")]
    public void Selftest_preserves_typed_attempts_and_missing_primary_does_not_renumber_retry(string failed, string exit)
    {
        var retry = Directory.CreateDirectory(Path.Combine(root, "retry"));
        var cause = $$"""{"failed":{{failed}},"exitCode":{{exit}},"failedChecks":["private-canary"],"unknown":"private-canary"}""";
        File.WriteAllText(Path.Combine(retry.FullName, "app-exit-cause.json"), cause);
        var result = Run("selftest", "--retry-results", retry.FullName);
        Assert.Equal(0, result.Code);
        Assert.False(File.Exists(Path.Combine(Out, "attempt-1.json")));
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(Out, "attempt-2.json")));
        Assert.Equal(4, summary.RootElement.EnumerateObject().Count());
        Assert.Equal(failed == "true", summary.RootElement.GetProperty("failed").GetBoolean());
        Assert.Equal(exit, summary.RootElement.GetProperty("exitCode").GetRawText());
        Assert.Equal(1, summary.RootElement.GetProperty("failedCheckCount").GetInt32());
        Assert.False(summary.RootElement.GetProperty("resultPresent").GetBoolean());
        Directory.Delete(Out, true);
        Write("app-exit-cause.json", cause);
        Write("result.json", "private-canary");
        Assert.Equal(0, Run("selftest", "--retry-results", retry.FullName).Code);
        Assert.Equal(2, Directory.GetFiles(Out).Length);
        Assert.DoesNotContain("private-canary", File.ReadAllText(Path.Combine(Out, "attempt-1.json")) + result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("coverage", "<coverage")]
    [InlineData("coverage", "<!DOCTYPE coverage [<!ENTITY x 'private-canary'>]><coverage />")]
    [InlineData("coverage", "<coverage line-rate='NaN' />")]
    [InlineData("selftest", "{}")]
    [InlineData("selftest", """{"failed":"private-canary","exitCode":1,"failedChecks":[]}""")]
    [InlineData("selftest", """{"failed":true,"exitCode":1.5,"failedChecks":[]}""")]
    [InlineData("selftest", """{"failed":true,"exitCode":1,"failedChecks":{}}""")]
    public void Malformed_diagnostics_remove_all_staging_without_echoing_input(string kind, string text)
    {
        Write("ok.trx", TrxSanitizeCommandTests.Fixture);
        Write(kind == "coverage" ? "coverage.cobertura.xml" : "app-exit-cause.json", text);
        var result = Run(kind);
        Assert.Equal((1, $"stage-ci-diagnostics: input refused; nothing published.{Environment.NewLine}"), result);
        Assert.False(Directory.Exists(Out));
        Assert.Single(Directory.GetDirectories(root));
    }

    [Fact]
    public void Missing_evidence_and_existing_output_fail_closed_without_overwriting()
    {
        Assert.Equal(1, Run("coverage").Code);
        Assert.Equal(1, Run("selftest").Code);
        Write("bad.trx", "<private-canary");
        Assert.Equal(1, Run("coverage").Code);
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "sentinel"), "keep");
        Write("app-exit-cause.json", Cause);
        Assert.Equal(1, Run("selftest").Code);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Out, "sentinel")));
        Assert.Equal(1, Run("unknown").Code);
    }

    [Theory]
    [InlineData("0.5", "1.5")]
    [InlineData("0.5", "-0.5")]
    [InlineData("lines-covered=\"10\"", "lines-covered=\"1.5\"")]
    [InlineData("lines-covered=\"10\"", "lines-covered=\"-1\"")]
    public void Coverage_rates_and_counts_are_range_checked(string before, string after)
    {
        Write("ok.trx", TrxSanitizeCommandTests.Fixture);
        Write("coverage.cobertura.xml", Coverage.Replace(before, after, StringComparison.Ordinal));
        Assert.Equal(1, Run("coverage").Code);
        Assert.False(Directory.Exists(Out));
    }

    static byte[] Png(int size)
    {
        var bytes = new byte[size];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        Random.Shared.NextBytes(bytes.AsSpan(8));
        return bytes;
    }

    [Fact]
    public void Selftest_publishes_only_the_allowlisted_launch_gallery_pictures_byte_for_byte()
    {
        var retry = Directory.CreateDirectory(Path.Combine(root, "retry"));
        Write("app-exit-cause.json", Cause);
        File.WriteAllText(Path.Combine(retry.FullName, "app-exit-cause.json"), Cause);
        var busy = Png(4096);
        var open = Png(100);
        File.WriteAllBytes(Path.Combine(Results, "result.launch-busy.dark.png"), busy);
        File.WriteAllBytes(Path.Combine(retry.FullName, "result.launch-more-open.light.png"), open);
        foreach (var other in new[] { "result.launch.png", "result.launched.png", "result.launch-other.dark.png",
            "result.launch-busy.dark.jpg", "result.launch-busy.dark.png.png", "private-canary.png" })
            File.WriteAllBytes(Path.Combine(Results, other), Png(64));
        Assert.Equal(0, Run("selftest", "--retry-results", retry.FullName).Code);
        Assert.Equal(busy, File.ReadAllBytes(Path.Combine(Out, "gallery-1", "result.launch-busy.dark.png")));
        Assert.Equal(open, File.ReadAllBytes(Path.Combine(Out, "gallery-2", "result.launch-more-open.light.png")));
        Assert.Equal(4, Directory.GetFiles(Out, "*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("large")]
    [InlineData("folder")]
    [InlineData("junction")]
    public void A_gallery_name_that_is_not_a_small_plain_png_fails_closed(string kind)
    {
        Write("app-exit-cause.json", Cause);
        var path = Path.Combine(Results, "result.launch-refused.light.png");
        var target = Directory.CreateDirectory(Path.Combine(root, "target"));
        switch (kind)
        {
            case "signature": File.WriteAllText(path, "private-canary"); break;
            case "large": File.WriteAllBytes(path, Png(8 * 1024 * 1024 + 1)); break;
            case "folder": Directory.CreateDirectory(path); break;
            default:
                if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(path, target.FullName); break; }
                using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                    ["/c", "mklink", "/J", path, target.FullName]) { CreateNoWindow = true })!)
                { process.WaitForExit(); Assert.Equal(0, process.ExitCode); }
                break;
        }
        var result = Run("selftest");
        Assert.Equal(1, result.Code);
        Assert.False(Directory.Exists(Out));
        Assert.DoesNotContain("private-canary", result.Text, StringComparison.Ordinal);
        if (kind == "junction") Directory.Delete(path);
    }

    [Fact, Trait("Category", "Process")]
    public void Linked_inputs_are_refused_and_their_targets_are_left_untouched()
    {
        var target = Directory.CreateDirectory(Path.Combine(root, "target"));
        File.WriteAllText(Path.Combine(target.FullName, "private.trx"), TrxSanitizeCommandTests.Fixture);
        var link = Path.Combine(Results, "linked");
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                ["/c", "mklink", "/J", link, target.FullName]) { CreateNoWindow = true })!;
            process.WaitForExit(); Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, target.FullName);
        try
        {
            Assert.Equal(1, Run("coverage").Code);
            Assert.False(Directory.Exists(Out));
            Assert.Equal(TrxSanitizeCommandTests.Fixture, File.ReadAllText(Path.Combine(target.FullName, "private.trx")));
        }
        finally { Directory.Delete(link); }
    }
}

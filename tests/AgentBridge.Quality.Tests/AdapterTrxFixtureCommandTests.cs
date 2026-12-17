using System.Diagnostics;
using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

public sealed class AdapterTrxFixtureCommandTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("adapter-trx-").FullName;
    const string FileName = "runner_net10.0[2].trx";

    static (int Code, string Text) Run(params string[] args)
    {
        using var output = new StringWriter();
        var code = Program.Run(["adapter-trx-fixture", .. args], output);
        return (code, output.ToString());
    }

    [Theory]
    [InlineData(0, 0, "Example.Tests.Theory")]
    [InlineData(2, 1, "Example.Tests.Theory(value: \"<&'quoted'>\")")]
    [Trait("Category", "Process")]
    public async Task The_native_fixture_matches_the_script_including_adapter_diagnostics_and_id_relationships(
        int passed, int skipped, string name)
    {
        var scriptDirectory = Path.Combine(root, "script");
        var nativeDirectory = Path.Combine(root, "native");
        var script = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
            "quality", "fixtures", "product-retry-trx.ps1");
        var start = new ProcessStartInfo("pwsh", ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
            ". $env:FIXTURE_SCRIPT; Write-AdapterTrx -Directory $env:FIXTURE_DIRECTORY -FailedName $env:FIXTURE_NAME " +
            "-Passed ([int]$env:FIXTURE_PASSED) -Skipped ([int]$env:FIXTURE_SKIPPED)"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.Environment["FIXTURE_SCRIPT"] = script;
        start.Environment["FIXTURE_DIRECTORY"] = scriptDirectory;
        start.Environment["FIXTURE_NAME"] = name;
        start.Environment["FIXTURE_PASSED"] = passed.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["FIXTURE_SKIPPED"] = skipped.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await WaitForFixtureExitAsync(process, timeout.Token);
        Assert.Equal(0, process.ExitCode);
        Assert.Empty(await stdout);
        Assert.Empty(await stderr);
        Assert.Equal(0, Run("--out-dir", nativeDirectory, "--failed-name", name,
            "--passed", passed.ToString(), "--skipped", skipped.ToString()).Code);
        Assert.Equal(Normalize(Path.Combine(scriptDirectory, FileName)), Normalize(Path.Combine(nativeDirectory, FileName)));
        Assert.Equal(ProductTrx.Read(scriptDirectory).ToArray(), ProductTrx.Read(nativeDirectory).ToArray());
    }

    static async Task WaitForFixtureExitAsync(Process process, CancellationToken cancellationToken)
    {
        try { await process.WaitForExitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task A_timed_out_fixture_process_and_its_child_exit_before_cleanup()
    {
        var start = new ProcessStartInfo("pwsh", ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
            "$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe')); " +
            "if (-not $IsWindows) { $start.FileName = Join-Path $PSHOME 'pwsh' }; " +
            "$start.UseShellExecute = $false; $start.CreateNoWindow = $true; " +
            "foreach ($arg in @('-NoLogo', '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 10')) " +
            "{ $start.ArgumentList.Add($arg) }; " +
            "$child = [Diagnostics.Process]::Start($start); [Console]::WriteLine($child.Id); $child.WaitForExit()"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
        var stderr = process.StandardError.ReadToEndAsync();
        Process? child = null;
        try
        {
            var id = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(120));
            Assert.NotNull(id);
            child = Process.GetProcessById(int.Parse(id, System.Globalization.CultureInfo.InvariantCulture));
            using var timeout = new CancellationTokenSource();
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WaitForFixtureExitAsync(process, timeout.Token));
            Assert.True(process.HasExited, "The timed-out fixture process is still running.");
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await process.WaitForExitAsync();
            if (child is not null)
            {
                await child.WaitForExitAsync();
                child.Dispose();
            }
        }
        Assert.Empty(await stderr);
    }

    static string Normalize(string path)
    {
        var document = XDocument.Load(path);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var attribute in document.Root!.DescendantsAndSelf().Attributes())
        {
            if (attribute.Name.LocalName is not ("id" or "testId" or "executionId" or "relativeResultsDirectory")
                || attribute.Value == "8c84fa94-04c1-424b-9868-57a2d4851a1d")
                continue;
            Assert.True(Guid.TryParse(attribute.Value, out _));
            if (!ids.TryGetValue(attribute.Value, out var id))
                ids.Add(attribute.Value, id = $"id-{ids.Count}");
            attribute.Value = id;
        }
        return document.ToString();
    }

    [Fact]
    public void Defaults_preserve_one_failure_passed_and_skipped_counts_and_overwrite_the_fixed_fixture()
    {
        Assert.Equal(0, Run("--out-dir", root, "--failed-name", "Example.Tests.Theory").Code);
        var cases = ProductTrx.Read(root).ToArray();
        Assert.Equal(1342, cases.Length);
        Assert.Equal(1339, cases.Count(c => c.Outcome == "Passed"));
        Assert.Equal(2, cases.Count(c => c.Outcome == "NotExecuted"));
        Assert.Equal("Example.Tests.Theory", Assert.Single(cases, c => c.Outcome == "Failed").Name);
        Assert.Equal(0, Run("--out-dir", root, "--failed-name", "Replacement.Theory", "--passed", "0", "--skipped", "0").Code);
        Assert.Equal("Replacement.Theory", Assert.Single(ProductTrx.Read(root)).Name);
    }

    [Theory]
    [InlineData("missing-directory")]
    [InlineData("missing-name")]
    [InlineData("duplicate")]
    [InlineData("negative")]
    [InlineData("overflow")]
    [InlineData("unknown")]
    [InlineData("valueless")]
    [InlineData("option-as-value")]
    [InlineData("empty-name")]
    [InlineData("invalid-count")]
    public void Invalid_options_fail_before_creating_a_fixture_and_never_echo_input(string scenario)
    {
        var directory = Path.Combine(root, "not-created");
        string[] valid = ["--out-dir", directory, "--failed-name", "secret-sentinel"];
        string[] args = scenario switch
        {
            "missing-directory" => ["--failed-name", "secret-sentinel"],
            "missing-name" => ["--out-dir", directory],
            "duplicate" => [.. valid, "--out-dir", directory],
            "negative" => [.. valid, "--passed", "-1"],
            "overflow" => [.. valid, "--passed", int.MaxValue.ToString()],
            "unknown" => [.. valid, "--secret-sentinel", "x"],
            "option-as-value" => [.. valid, "--skipped", "--help"],
            "empty-name" => ["--out-dir", directory, "--failed-name", ""],
            "invalid-count" => [.. valid, "--skipped", "1.5"],
            _ => [.. valid, "--skipped"]
        };
        var result = Run(args);
        Assert.Equal(2, result.Code);
        Assert.Contains("no fixture completion claimed", result.Text);
        Assert.DoesNotContain("secret-sentinel", result.Text);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void Unwritable_output_is_a_visible_failure_and_help_does_not_write()
    {
        var file = Path.Combine(root, "secret-sentinel");
        File.WriteAllText(file, "keep");
        var result = Run("--out-dir", file, "--failed-name", "Example.Tests.Theory");
        Assert.Equal(2, result.Code);
        Assert.DoesNotContain("secret-sentinel", result.Text);
        Assert.Equal("keep", File.ReadAllText(file));
        Assert.Equal(0, Run("--help").Code);
        Assert.Contains("never real test or acceptance evidence", Run("--help").Text);
        Assert.Single(Directory.GetFiles(root));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}

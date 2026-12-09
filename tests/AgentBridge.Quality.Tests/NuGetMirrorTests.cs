using System.Diagnostics;
using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

public class NuGetMirrorTests
{
    const string Mirror = "https://mirror.example/nuget/v3/index.json?feed=a&b";

    [Fact]
    public void The_local_runner_bootstraps_native_mirror_generation_before_restoring_the_selector()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var runner = File.ReadAllText(Path.Combine(root, "quality", "run.ps1"));
        Assert.False(File.Exists(Path.Combine(root, "quality", "nuget-mirror.ps1")));
        Assert.DoesNotContain("New-NuGetMirrorConfig", runner);
        Assert.Contains("dotnet run --project $bootstrap -c Release -- nuget-mirror-config --source-env AGENT_BRIDGE_NUGET_SOURCE --out $mirrorConfig", runner);
        var generate = runner.IndexOf("dotnet run --project $bootstrap", StringComparison.Ordinal);
        var failure = runner.IndexOf("if ($LASTEXITCODE -ne 0)", generate, StringComparison.Ordinal);
        var build = runner.IndexOf("$build = dotnet build", StringComparison.Ordinal);
        Assert.True(generate < failure && failure < build, "A native refusal must stop before selector restore/build.");
        Assert.Contains("throw \"Generating the NuGet mirror config failed.\"", runner[generate..build]);
        Assert.Contains("[guid]::NewGuid()", runner[..generate]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [Trait("Category", "Process")]
    public async Task The_local_runner_preserves_native_diagnostics_and_cleans_up_its_config(int nativeExit)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var calls = Path.Combine(folder, "calls");
            var script = Path.Combine(folder, "quality", "run.ps1");
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            File.Copy(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "run.ps1"), script);
            var start = new ProcessStartInfo("pwsh")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            };
            start.Environment["MIRROR_TEST_SCRIPT"] = script;
            start.Environment["MIRROR_TEST_CALLS"] = calls;
            start.Environment["MIRROR_TEST_EXIT"] = nativeExit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["AGENT_BRIDGE_NUGET_SOURCE"] = "https://synthetic:secret@mirror.example/feed";
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", """
                function dotnet {
                    Add-Content -LiteralPath $env:MIRROR_TEST_CALLS -Value ($args -join '|')
                    $global:LASTEXITCODE = 0
                    if ($args[0] -eq 'run') {
                        [IO.Directory]::CreateDirectory((Split-Path -Parent $args[-1])) > $null
                        [IO.File]::WriteAllText($args[-1], 'synthetic config')
                        $global:LASTEXITCODE = [int]$env:MIRROR_TEST_EXIT
                        'native mirror diagnostic'
                    } elseif ($args[0] -ne 'build') { '{"suites":[]}' }
                }
                & $env:MIRROR_TEST_SCRIPT -Json
                """ })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var stdout = await output;
            var diagnostics = stdout + await error;
            var invoked = File.ReadAllLines(calls);
            if (nativeExit == 0)
            {
                Assert.Equal(0, process.ExitCode);
                Assert.Equal("{\"suites\":[]}", stdout.Trim());
                Assert.Equal(3, invoked.Length);
                Assert.Contains("|-p:RestoreConfigFile=", invoked[1]);
            }
            else
            {
                Assert.NotEqual(0, process.ExitCode);
                Assert.Contains("Generating the NuGet mirror config failed.", diagnostics);
                Assert.Contains("native mirror diagnostic", diagnostics);
                Assert.Single(invoked);
            }
            Assert.StartsWith("run|--project|", invoked[0]);
            Assert.Contains("|--source-env|AGENT_BRIDGE_NUGET_SOURCE|--out|", invoked[0]);
            Assert.DoesNotContain("synthetic", diagnostics + string.Concat(invoked));
            Assert.DoesNotContain("secret", diagnostics + string.Concat(invoked));
            Assert.Empty(Directory.GetFiles(folder, "*.config", SearchOption.AllDirectories));
        }
        finally { Fixture.Delete(folder); }
    }

    [Theory]
    [InlineData("generic", Mirror)]
    [InlineData("ab-ci", "https://packagefeedproxy.microsoft.io/nuget/v3/index.json")]
    [InlineData("ab-ci", "HTTPS://PACKAGEFEEDPROXY.MICROSOFT.IO/a/../nuget/v3/index.json")]
    [InlineData("ab-ci", "https://packagefeedproxy.microsoft.io")]
    [InlineData("ab-ci", "https://packagefeedproxy.microsoft.io/feed/\u00e9/index.json")]
    public void Quality_and_package_free_bootstrap_write_byte_identical_configurations(string mode, string source)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var native = Path.Combine(folder, "native.config");
            var (exit, error) = Generate(source, native, mode);
            Assert.True(exit == 0, error);
            var bootstrap = Path.Combine(folder, "bootstrap.config");
            Assert.Equal(0, AgentBridge.QualityBootstrap.BootstrapProgram.RunCommand(
                ["nuget-mirror-config", "--mode", mode, "--source-env", "AGENT_BRIDGE_NUGET_SOURCE", "--out", bootstrap],
                new StringWriter(), new StringReader("unused"), _ => source));
            Assert.Equal(File.ReadAllBytes(native), File.ReadAllBytes(bootstrap));
        }
        finally
        {
            Fixture.Delete(folder);
        }
    }

    [Fact]
    public void The_mirror_config_makes_the_mirror_the_only_package_source_and_the_only_audit_source()
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var path = Path.Combine(folder, "nested", "nuget.mirror.config");
            var (exit, error) = Generate(Mirror, path);

            Assert.True(exit == 0, error);
            var configuration = XDocument.Load(path).Root!;
            // Audit falls back to nuget.config's sources unless it has its own, which is what
            // failed with NU1900 when only the package sources were overridden.
            foreach (var section in new[] { "packageSources", "auditSources" })
            {
                var entries = configuration.Element(section)!.Elements().ToList();
                Assert.Equal(["clear", "add"], entries.Select(e => e.Name.LocalName));
                Assert.Equal(Mirror, entries[1].Attribute("value")!.Value);
            }
        }
        finally
        {
            Fixture.Delete(folder);
        }
    }

    [Fact]
    public void A_feed_name_instead_of_a_url_is_refused_before_restore_sees_it()
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var path = Path.Combine(folder, "nuget.mirror.config");
            var (exit, error) = Generate("azure-default", path);

            Assert.NotEqual(0, exit);
            Assert.StartsWith("nuget-mirror-config:", error);
            Assert.False(File.Exists(path));
        }
        finally
        {
            Fixture.Delete(folder);
        }
    }

    // The ab-ci legs' config (ci.yml product, self-hosted only; #4218): the pinned host, and nuget.org-signed packages only.
    [Fact]
    public void The_ab_ci_config_pins_the_mirror_and_requires_a_nuget_org_repository_signature()
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var path = Path.Combine(folder, "mirror.nuget.config");
            var (exit, error) = Generate("https://packagefeedproxy.microsoft.io/nuget/v3/index.json", path, "ab-ci");

            Assert.True(exit == 0, error);
            var configuration = XDocument.Load(path).Root!;
            Assert.Equal("require", configuration.Element("config")!.Elements("add").Single(e => e.Attribute("key")!.Value == "signatureValidationMode").Attribute("value")!.Value);
            foreach (var section in new[] { "packageSources", "auditSources" })
            {
                var entries = configuration.Element(section)!.Elements().ToList();
                Assert.Equal(["clear", "add"], entries.Select(e => e.Name.LocalName));
                Assert.Equal("https://packagefeedproxy.microsoft.io/nuget/v3/index.json", entries[1].Attribute("value")!.Value);
            }
            Assert.Equal(["clear"], configuration.Element("fallbackPackageFolders")!.Elements().Select(e => e.Name.LocalName));
            var repository = configuration.Element("trustedSigners")!.Elements("repository").Single();
            Assert.Equal("nuget.org", repository.Attribute("name")!.Value);
            // nuget.org's current and two earlier repository certificates: packages signed under each are still served.
            Assert.Equal(["1F4B311D9ACC115C8DC8018B5A49E00FCE6DA8E2855F9F014CA6F34570BC482D", "5A2901D6ADA3D18260B9C6DFE2133C95D74B9EEF6AE0E5DC334C8454D1477DF4", "0E5F38F57DC1BCC806D8494F4F90FBCEDD988B46760709CBEEC6F4219AA6157D"],
                repository.Elements("certificate").Select(c => c.Attribute("fingerprint")!.Value));
            Assert.All(repository.Elements("certificate"), c => Assert.Equal("false", c.Attribute("allowUntrustedRoot")!.Value));
        }
        finally
        {
            Fixture.Delete(folder);
        }
    }

    [Theory]
    [InlineData("https://evil.example/nuget/v3/index.json")]
    [InlineData("https://packagefeedproxy.microsoft.io.evil.example/nuget/v3/index.json")]
    [InlineData("https://evil.example/packagefeedproxy.microsoft.io/nuget/v3/index.json")]
    [InlineData("https://user:pw@packagefeedproxy.microsoft.io/nuget/v3/index.json")]
    [InlineData("https://packagefeedproxy.microsoft.io@evil.example/nuget/v3/index.json")]
    [InlineData("https://packagefeedproxy.microsoft.io:8443/nuget/v3/index.json")]
    [InlineData("https://packagefeedproxy.microsoft.io:443/nuget/v3/index.json")]
    [InlineData("http://packagefeedproxy.microsoft.io/nuget/v3/index.json")]
    [InlineData("https://packagefeedproxy.microsoft.io/nuget/v3/index.json?feed=x")]
    [InlineData("https://packagefeedproxy.microsoft.io/nuget/v3/index.json#x")]
    [InlineData("")]
    public void The_ab_ci_config_refuses_any_other_mirror_and_never_echoes_it(string source)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var path = Path.Combine(folder, "mirror.nuget.config");
            var (exit, error) = Generate(source, path, "ab-ci");

            Assert.NotEqual(0, exit);
            Assert.StartsWith("nuget-mirror-config:", error);
            Assert.False(File.Exists(path));
            if (source.Length > 0) { Assert.DoesNotContain(source, error); }
        }
        finally
        {
            Fixture.Delete(folder);
        }
    }

    static (int Exit, string Error) Generate(string source, string path, string mode = "generic")
    {
        using var output = new StringWriter();
        var exit = NugetMirrorConfigCommand.Run(["--mode", mode, "--source-env", "AGENT_BRIDGE_NUGET_SOURCE", "--out", path],
            output, new StringReader("unused"), _ => source);
        return (exit, output.ToString());
    }
}

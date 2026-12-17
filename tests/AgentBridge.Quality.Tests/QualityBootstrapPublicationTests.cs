using System.Diagnostics;
using System.Security.Cryptography;
using AgentBridge.QualityBootstrap;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class QualityBootstrapPublicationTests
{
    static string Root => ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    static YamlMappingNode Workflow()
    {
        var yaml = new YamlStream();
        using var reader = File.OpenText(Path.Combine(Root, ".github", "workflows", "quality-tool.yml"));
        yaml.Load(reader);
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    [Fact]
    public void Bootstrap_publication_builds_without_signing_authority_and_uploads_only_after_verification()
    {
        var jobs = (YamlMappingNode)Workflow()["jobs"];
        var build = (YamlMappingNode)jobs["build"];
        Assert.False(build.Children.ContainsKey("environment"));
        Assert.False(build.Children.ContainsKey("permissions"));
        var buildSteps = ((YamlSequenceNode)build["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var publish = Assert.Single(buildSteps, s => s.Children.TryGetValue("run", out var run) &&
            run.ToString().Contains("dotnet publish tools/AgentBridge.QualityBootstrap ", StringComparison.Ordinal));
        Assert.Contains("--self-contained false", publish["run"].ToString(), StringComparison.Ordinal);
        Assert.Contains("InformationalVersion=0.1.0+$env:GITHUB_SHA", publish["run"].ToString(), StringComparison.Ordinal);
        var sign = (YamlMappingNode)jobs["sign"];
        Assert.Equal("signing", sign["environment"].ToString());
        var steps = ((YamlSequenceNode)sign["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        var signing = Assert.Single(steps, s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("azure/artifact-signing-action@", StringComparison.Ordinal));
        Assert.Equal("${{ github.workspace }}/out", ((YamlMappingNode)signing["with"])["files-folder"].ToString());
        Assert.Equal("true", ((YamlMappingNode)signing["with"])["files-folder-recurse"].ToString());
        var upload = Assert.Single(steps, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "bootstrap");
        Assert.Equal("quality-bootstrap-win-x64-${{ github.sha }}", ((YamlMappingNode)upload["with"])["name"].ToString());
        Assert.Equal("out/bootstrap", ((YamlMappingNode)upload["with"])["path"].ToString());
        Assert.Equal("error", ((YamlMappingNode)upload["with"])["if-no-files-found"].ToString());
        var verify = Assert.Single(steps, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "bootstrap-pin");
        Assert.True(Array.IndexOf(steps, verify) < Array.IndexOf(steps, upload));
        Assert.Contains("Get-AppSignatureProblem", verify["run"].ToString(), StringComparison.Ordinal);
        Assert.Contains("ProductVersion", verify["run"].ToString(), StringComparison.Ordinal);
        Assert.Contains("Get-FileHash", verify["run"].ToString(), StringComparison.Ordinal);
        Assert.Contains("GITHUB_SHA", verify["run"].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_unprovisioned_pin_is_refused_and_has_a_review_owner()
    {
        var path = Path.Combine(Root, ".github", "actions", "quality-tool", "bootstrap-pin.json");
        Assert.Equal("pin-missing", Assert.Throws<BootstrapRefusal>(() => BootstrapArtifactPin.Load(path)).Cause);
        Assert.Contains("/.github/actions/quality-tool/bootstrap-pin.json @danswett",
            File.ReadAllText(Path.Combine(Root, ".github", "CODEOWNERS")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("signature")]
    [InlineData("timestamp")]
    [InlineData("publisher")]
    [InlineData("commit")]
    [Trait("Category", "Process")]
    public async Task Published_pin_evidence_is_emitted_only_for_verified_signed_commit_bytes(string scenario)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "out", "bootstrap"));
            byte[] image = [1, 2, 3];
            File.WriteAllBytes(Path.Combine(folder, "out", "bootstrap", "agent-bridge-quality-bootstrap.exe"), image);
            var sign = (YamlMappingNode)((YamlMappingNode)Workflow()["jobs"])["sign"];
            var run = ((YamlSequenceNode)sign["steps"]).Children.Cast<YamlMappingNode>()
                .Single(s => s.Children.TryGetValue("id", out var id) && id.ToString() == "bootstrap-pin")["run"].ToString();
            var script = """
                $oids = [Security.Cryptography.OidCollection]::new()
                foreach ($oid in @($env:SIGNER_EKU, '1.3.6.1.4.1.311.97.1.0', '1.3.6.1.5.5.7.3.3')) {
                  [void]$oids.Add([Security.Cryptography.Oid]::new($oid))
                }
                $extension = [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($oids, $false)
                function Get-AuthenticodeSignature {
                  @{ Status = $(if ($env:CASE -eq 'signature') { 'HashMismatch' } else { 'Valid' });
                     SignerCertificate = @{ Extensions = $(if ($env:CASE -eq 'publisher') { @() } else { @($extension) }); Subject = 'fake' };
                     TimeStamperCertificate = $(if ($env:CASE -ne 'timestamp') { @{} }) }
                }
                function Get-Item {
                  @{ VersionInfo = @{ ProductVersion = $(if ($env:CASE -eq 'commit') { 'wrong' } else { "0.1.0+$env:GITHUB_SHA" }) } }
                }
                """ + Environment.NewLine + run.Replace(". ./build/app-signing.ps1",
                    ". (Join-Path $env:REPO 'build/app-signing.ps1')", StringComparison.Ordinal);
            var outputPath = Path.Combine(folder, "output");
            var start = new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", script])
            {
                WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true,
                Environment = { ["REPO"] = Root, ["CASE"] = scenario, ["GITHUB_SHA"] = new string('a', 40),
                    ["SIGNER_EKU"] = "1.3.6.1.4.1.311.97.1.2.3.4", ["GITHUB_OUTPUT"] = outputPath }
            };
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var pinPath = Path.Combine(folder, "out", "bootstrap", "bootstrap-pin.json");
            Assert.Equal(scenario == "valid", process.ExitCode == 0);
            Assert.Equal(scenario == "valid", File.Exists(pinPath));
            Assert.Equal(scenario == "valid", File.Exists(outputPath));
            if (scenario == "valid")
            {
                var pin = BootstrapArtifactPin.Load(pinPath);
                Assert.Equal(new string('a', 40), pin.Commit);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(image)), pin.Sha256);
                Assert.Contains("sha256=" + pin.Sha256, File.ReadAllText(outputPath), StringComparison.Ordinal);
            }
            else Assert.NotEmpty(await output + await error);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}

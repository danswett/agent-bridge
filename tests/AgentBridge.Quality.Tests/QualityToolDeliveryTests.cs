using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class QualityToolDeliveryTests
{
    static string Root => ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    static YamlMappingNode Read(string path)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(Root, path))));
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    [Fact]
    public void Delivery_builds_every_main_push_without_signing_authority_and_smokes_without_a_build()
    {
        var workflow = Read(".github/workflows/quality-tool.yml");
        var push = (YamlMappingNode)((YamlMappingNode)workflow["on"])["push"];
        Assert.Equal("main", Assert.Single(((YamlSequenceNode)push["branches"]).Children).ToString());
        Assert.False(push.Children.ContainsKey("paths"));
        var jobs = (YamlMappingNode)workflow["jobs"];
        var build = (YamlMappingNode)jobs["build"];
        Assert.False(build.Children.ContainsKey("environment"));
        Assert.False(build.Children.ContainsKey("permissions"));
        Assert.Equal("signing", ((YamlMappingNode)jobs["sign"])["environment"].ToString());
        Assert.Equal("build", ((YamlMappingNode)jobs["sign"])["needs"].ToString());
        var smoke = (YamlMappingNode)jobs["no-build"];
        Assert.Equal("sign", smoke["needs"].ToString());
        var action = ((YamlSequenceNode)smoke["steps"]).Children.Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("uses", out var uses) && uses.ToString() == "./.github/actions/quality-tool");
        Assert.Equal("false", ((YamlMappingNode)action["with"])["allow-build"].ToString());
        var fallback = (YamlSequenceNode)((YamlMappingNode)Read(".github/actions/quality-tool/action.yml")["runs"])["steps"];
        Assert.All(fallback.Children.Cast<YamlMappingNode>().Skip(1),
            step => Assert.Equal("steps.download.outputs.directory == ''", step["if"].ToString()));
    }

    [Fact]
    public void Delivery_preserves_shared_framework_resolution_and_smokes_the_published_scanner()
    {
        var steps = ((YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)Read(".github/workflows/quality-tool.yml")["jobs"])["build"])["steps"])
            .Children.Cast<YamlMappingNode>().Where(s => s.Children.ContainsKey("run")).Select(s => s["run"].ToString()).ToArray();
        Assert.Contains("--self-contained false", steps.Single(s => s.Contains("dotnet publish tools/AgentBridge.Quality ", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains(steps, s => s.Contains("out/quality/agent-bridge-quality.exe shard-verify", StringComparison.Ordinal) && s.Contains("AgentBridge.Quality.Tests.dll", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("hash")]
    [InlineData("publisher")]
    [InlineData("commit")]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("fallback")]
    [InlineData("strict")]
    [InlineData("native-fallback")]
    [InlineData("delivery")]
    [InlineData("workflow")]
    [InlineData("event")]
    [InlineData("sha")]
    [Trait("Category", "Process")]
    public async Task Delivery_verifies_before_exposing_a_tool_and_missing_delivery_respects_the_build_policy(string scenario)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var script = """
                $ErrorActionPreference = 'Stop'
                . (Join-Path $env:REPO '.github/actions/quality-tool/download.ps1')
                $commit = 'a' * 40
                $pin = '1.3.6.1.4.1.311.97.1.2.3.4'
                $env:RUNNER_OS = 'Windows'; $env:RUNNER_ARCH = 'X64'; $env:RUNNER_TEMP = $env:SCRATCH
                $env:GITHUB_OUTPUT = Join-Path $env:SCRATCH 'output'
                $env:GITHUB_PATH = Join-Path $env:SCRATCH 'path'
                function gh { '{"artifacts":[]}' }
                if ($env:CASE -eq 'native-fallback') {
                    function gh { $global:LASTEXITCODE = 1; throw 'HTTP failure' }
                    $env:QUALITY_ACTION = Join-Path $env:REPO '.github/actions/quality-tool'
                    $env:GITHUB_REPOSITORY = 'owner/repo'; $env:QUALITY_COMMIT = $commit
                    $env:QUALITY_EKU = $pin; $env:QUALITY_ALLOW_BUILD = 'true'
                    Invoke-Expression $env:ACTION_RUN
                    if (Test-Path variable:\LASTEXITCODE) { exit $LASTEXITCODE }
                }
                if ($env:CASE -in @('fallback', 'strict')) {
                    $caught = $false
                    try { Get-QualityTool 'owner/repo' $commit $pin $(if ($env:CASE -eq 'strict') { 'false' } else { 'true' }) } catch { $caught = $true }
                    if ($caught -ne ($env:CASE -eq 'strict') -or (Test-Path $env:GITHUB_PATH) -or (Test-Path $env:GITHUB_OUTPUT)) { throw 'Incorrect fallback policy.' }
                    exit 0
                }
                $oids = [Security.Cryptography.OidCollection]::new()
                foreach ($oid in @($pin, $AppSigningPublicTrustEku, $AppSigningCodeSigningEku)) { [void]$oids.Add([Security.Cryptography.Oid]::new($oid)) }
                $extension = [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($oids, $false)
                function Get-AuthenticodeSignature {
                    @{ Status = 'Valid'; SignerCertificate = @{ Extensions = $(if ($env:CASE -eq 'publisher') { @() } else { @($extension) }); Subject = 'test' }; TimeStamperCertificate = @{} }
                }
                function Get-Item { @{ VersionInfo = @{ ProductVersion = $(if ($env:CASE -eq 'commit') { 'old' } else { "0.1.0+$commit" }) } } }
                $payload = Join-Path $env:SCRATCH 'payload'
                [void](New-Item -ItemType Directory $payload)
                $exe = Join-Path $payload 'agent-bridge-quality.exe'
                Set-Content $exe 'not executable; signatures and version resources are mocked'
                (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant() | Set-Content (Join-Path $payload 'SHA256')
                switch ($env:CASE) {
                    hash { Add-Content $exe 'tampered' }
                    extra { Set-Content (Join-Path $payload 'evil.dll') 'unexpected' }
                    missing { Remove-Item -LiteralPath $exe }
                }
                if ($env:CASE -in @('delivery', 'workflow', 'event', 'sha')) {
                    $script:calls = [Collections.Generic.List[string]]::new()
                    function gh {
                        $script:calls.Add($args[1])
                        switch -Wildcard ($args[1]) {
                            '*artifacts[?]*' { @{ artifacts = @(@{ id = 7; name = "quality-win-x64-$commit"; expired = $false; workflow_run = @{ id = 8; head_sha = $commit; head_branch = 'main' } }) } | ConvertTo-Json -Depth 5 }
                            '*runs/8' { @{ path = $(if ($env:CASE -eq 'workflow') { 'wrong.yml' } else { '.github/workflows/quality-tool.yml' }); event = $(if ($env:CASE -eq 'event') { 'pull_request' } else { 'push' }); head_sha = $(if ($env:CASE -eq 'sha') { 'b' * 40 } else { $commit }) } | ConvertTo-Json }
                            '*artifacts/7/zip' { 'downloaded archive' }
                            default { throw 'Unexpected API request.' }
                        }
                    }
                    function Expand-Archive($LiteralPath, $DestinationPath) {
                        if ((Get-Content $LiteralPath -Raw).Trim() -ne 'downloaded archive') { throw 'No archive downloaded.' }
                        Copy-Item (Join-Path $env:SCRATCH 'payload') $DestinationPath -Recurse
                    }
                    $caught = $false
                    try { Get-QualityTool 'owner/repo' $commit $pin 'false' } catch { $caught = $true }
                    $valid = $env:CASE -eq 'delivery'
                    if ($caught -eq $valid -or (Test-Path $env:GITHUB_PATH) -ne $valid -or (Test-Path $env:GITHUB_OUTPUT) -ne $valid) { throw 'Incorrect provenance result.' }
                    if ($script:calls.Count -ne $(if ($valid) { 3 } else { 2 })) { throw 'Rejected provenance reached download.' }
                    if ($valid -and !(Test-Path (Join-Path (Get-Content $env:GITHUB_PATH) 'agent-bridge-quality.exe'))) { throw 'Verified tool not exposed.' }
                    exit 0
                }
                $caught = $false
                try { Assert-QualityTool $payload $commit $pin } catch { $caught = $true }
                if ($caught -ne ($env:CASE -ne 'valid')) { throw "Incorrect verification result: $env:CASE" }
                """;
            var start = new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", script])
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                Environment = { ["REPO"] = Root, ["SCRATCH"] = folder, ["CASE"] = scenario,
                    ["ACTION_RUN"] = ((YamlMappingNode)((YamlSequenceNode)((YamlMappingNode)Read(".github/actions/quality-tool/action.yml")["runs"])["steps"]).Children[0])["run"].ToString() }
            };
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, await output + await error);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}

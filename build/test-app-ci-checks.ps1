# Offline fixtures: copied helpers run only fake self-test, Trivy and licence commands.
#Requires -Version 7
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scratch = Join-Path ([IO.Path]::GetTempPath()) "app-ci-checks-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $scratch | Out-Null
function Assert($Condition, [string]$Message) {
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
}
try {
    foreach ($name in 'app-ci-self-test.ps1', 'app-ci-sbom.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $scratch
    }
    @'
param($Exe, $Result, $TimeoutSeconds)
@{ exe = $Exe; result = $Result; timeout = $TimeoutSeconds } |
    ConvertTo-Json | Set-Content (Join-Path $PSScriptRoot 'selftest-call.json')
exit ([int](Get-Content (Join-Path $PSScriptRoot 'selftest-exit.txt')))
'@ | Set-Content (Join-Path $scratch 'app-self-test.ps1')
    @'
function Add-AppSbomLicences($Publish, $Version, $Runtime, $Sbom) {
    if (Test-Path (Join-Path $PSScriptRoot 'licence-fail')) { throw 'fixture licence failure' }
    @{ publish = $Publish; version = $Version; runtime = $Runtime; sbom = $Sbom } |
        ConvertTo-Json | Set-Content (Join-Path $PSScriptRoot 'licence-call.json')
}
'@ | Set-Content (Join-Path $scratch 'app-notices.ps1')
    @'
$args | ConvertTo-Json | Set-Content (Join-Path $PSScriptRoot 'trivy-call.json')
exit ([int](Get-Content (Join-Path $PSScriptRoot 'trivy-exit.txt')))
'@ | Set-Content (Join-Path $scratch 'trivy.ps1')
    # Resolve Trivy only inside these fixtures; never install or run the real scanner.
    Set-Alias -Name trivy -Value (Join-Path $scratch 'trivy.ps1')
    $publish = Join-Path $scratch 'publish with spaces'
    $result = Join-Path $scratch 'selftest/result.json'
    $selftest = Join-Path $scratch 'app-ci-self-test.ps1'
    foreach ($exitCode in 0, 23) {
        $exitCode | Set-Content (Join-Path $scratch 'selftest-exit.txt')
        & $selftest -Publish $publish -Result $result
        Assert ($LASTEXITCODE -eq $exitCode) 'self-test exit status must be unchanged'
        $call = Get-Content (Join-Path $scratch 'selftest-call.json') -Raw | ConvertFrom-Json
        Assert ($call.exe -eq (Join-Path $publish 'AgentBridge.exe')) 'test the supplied published app'
        Assert ($call.result -eq $result -and $call.timeout -eq 720) 'preserve result path and timeout'
    }
    0 | Set-Content (Join-Path $scratch 'selftest-exit.txt')
    $retryResult = Join-Path $scratch 'selftest-retry/result.json'
    $retry = & $selftest -Publish $publish -Result $retryResult -Arm64Retry
    Assert ($LASTEXITCODE -eq 0) 'retry exit status must be unchanged'
    Assert (($retry -join "`n") -like '*::warning title=app (win-arm64)::*#2026*') 'record Arm64 retry'
    $call = Get-Content (Join-Path $scratch 'selftest-call.json') -Raw | ConvertFrom-Json
    Assert ($call.result -eq $retryResult) 'keep retry evidence separate'

    $sbom = Join-Path $scratch 'app-ci-sbom.ps1'
    $out = Join-Path $scratch 'sbom'
    foreach ($runtime in 'win-x64', 'win-arm64') {
        0 | Set-Content (Join-Path $scratch 'trivy-exit.txt')
        & $sbom -Publish $publish -Version '0.1.123' -Runtime $runtime -Out $out
        Assert ($LASTEXITCODE -eq 0) 'successful scan and licence enrichment must pass'
        $file = Join-Path $out "agent-bridge-windows-$runtime-0.1.123.cdx.json"
        $scan = @(Get-Content (Join-Path $scratch 'trivy-call.json') -Raw | ConvertFrom-Json)
        Assert (($scan -join '|') -eq (@('fs', '--format', 'cyclonedx', '--output', $file, $publish) -join '|')) 'scan the exact publish folder as CycloneDX'
        $call = Get-Content (Join-Path $scratch 'licence-call.json') -Raw | ConvertFrom-Json
        Assert ($call.publish -eq $publish -and $call.version -eq '0.1.123' -and
            $call.runtime -eq $runtime -and $call.sbom -eq $file) 'enrich the matching runtime/version SBOM'
    }
    Remove-Item -LiteralPath (Join-Path $scratch 'licence-call.json')
    19 | Set-Content (Join-Path $scratch 'trivy-exit.txt')
    & $sbom -Publish $publish -Version '0.1.123' -Runtime win-x64 -Out $out
    Assert ($LASTEXITCODE -eq 19) 'scanner failure must fail the step'
    Assert (-not (Test-Path (Join-Path $scratch 'licence-call.json'))) 'never enrich a failed scan'
    0 | Set-Content (Join-Path $scratch 'trivy-exit.txt')
    New-Item -ItemType File -Path (Join-Path $scratch 'licence-fail') | Out-Null
    $failed = $false
    try { & $sbom -Publish $publish -Version '0.1.123' -Runtime win-x64 -Out $out }
    catch { $failed = $_.Exception.Message -like '*fixture licence failure*' }
    Assert $failed 'licence failure must fail the step'
    Write-Output 'PASS: self-test success/failure/retry; both SBOM runtimes; scanner and licence failures'
} finally {
    Remove-Item -LiteralPath $scratch -Recurse
}

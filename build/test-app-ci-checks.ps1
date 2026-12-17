# Offline fixtures for the self-test cut; native SBOM fixtures are AppCiSbomTests.
#Requires -Version 7
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scratch = Join-Path ([IO.Path]::GetTempPath()) "app-ci-checks-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $scratch | Out-Null
function Assert($Condition, [string]$Message) {
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
}
try {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'app-ci-self-test.ps1') -Destination $scratch
    @'
param($Exe, $Result, $TimeoutSeconds)
@{ exe = $Exe; result = $Result; timeout = $TimeoutSeconds } |
    ConvertTo-Json | Set-Content (Join-Path $PSScriptRoot 'selftest-call.json')
exit ([int](Get-Content (Join-Path $PSScriptRoot 'selftest-exit.txt')))
'@ | Set-Content (Join-Path $scratch 'app-self-test.ps1')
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

    Write-Output 'PASS: self-test success/failure/retry'
} finally {
    Remove-Item -LiteralPath $scratch -Recurse
}

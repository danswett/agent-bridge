# One published-app attempt; CI owns retry selection, waiver reporting and artifact uploads.
#Requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Publish,
    [Parameter(Mandatory)][string]$Result,
    [switch]$Arm64Retry
)
$ErrorActionPreference = 'Stop'
if ($Arm64Retry) {
    Write-Output "::warning title=app (win-arm64)::the self-test failed once; retrying it once (#2026)"
}
& (Join-Path $PSScriptRoot 'app-self-test.ps1') -Exe (Join-Path $Publish 'AgentBridge.exe') -Result $Result -TimeoutSeconds 720
exit $LASTEXITCODE

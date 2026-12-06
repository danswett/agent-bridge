# Offline graph contracts; never installs, signs, builds or contacts Azure.
#Requires -Version 7
[CmdletBinding()]
param([string]$Workflow = (Join-Path $PSScriptRoot '..\.github\workflows\app-full.yml'))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Assert($Condition, [string]$Message) {
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
}
$text = Get-Content -LiteralPath $Workflow -Raw
function Job([string]$Name) {
    $match = [regex]::Match($text, "(?ms)^  ${Name}:\r?`n.*?(?=^  [a-z][a-z-]*:|\z)")
    Assert $match.Success "$Name exists"
    $match.Value
}
$app = Job 'app'
$installer = Job 'app-installer'
$sign = Job 'sign'
Assert ($text -notmatch '(?m)^  (push|pull_request|workflow_run|workflow_dispatch):') 'still uncalled preparation'
Assert ($text -notmatch 'contents: write|attestations: write|publish-prerelease.ps1|actions/attest@') 'no publication authority'
foreach ($job in $installer, $sign) {
    Assert ($job -match 'needs: \[verify, app\]') 'requires verified, successful app'
    Assert ($job -match 'ref: \$\{\{ needs.verify.outputs.tested \}\}') 'checks out tested SHA'
    Assert ($job -match 'APP_VERSION: \$\{\{ needs.verify.outputs.version \}\}') 'uses FAST version'
    Assert ($job -notmatch 'github\.(sha|run_number)|continue-on-error:') 'no caller SHA, FULL counter or waived failure'
}
Assert ($app -match 'Write-AppInstallerInput .*?-Commit \$env:TESTED -RunId \$env:GITHUB_RUN_ID') 'producer binds tested bytes and FULL run'
Assert ($app -match 'name: full-installer-input-win-x64-\$\{\{ env.APP_VERSION \}\}') 'uploads distinct installer identity'
Assert ($app.IndexOf('name: full-app-publish-win-x64-') -lt $app.IndexOf('./build/app-ci-self-test.ps1')) 'snapshot signing bytes before executing the app'
Assert ($app.IndexOf('Write-AppInstallerInput ') -lt $app.IndexOf('./build/app-ci-self-test.ps1')) 'snapshot installer identity before executing the app'
Assert ($installer -match 'name: full-app-win-x64-\$\{\{ env.APP_VERSION \}\}') 'installs same-run unsigned package'
Assert ($installer -match 'name: full-installer-input-win-x64-\$\{\{ env.APP_VERSION \}\}') 'downloads matching identity'
$verify = $installer.IndexOf('Assert-AppInstallerInput ')
$execute = $installer.IndexOf('Start-Process $setup')
Assert ($verify -ge 0 -and $execute -gt $verify) 'verifies provenance before execution'
foreach ($required in '-Commit $env:TESTED -RunId $env:GITHUB_RUN_ID', 'Get-PeMachine',
    'Write-AppDistributionEvidence', 'app-self-test.ps1', 'app-self-test-cause --evidence',
    'Binary diagnostic input refused', 'ReparsePoint', 'public-installed-selftest') {
    Assert ($installer.Contains($required)) "preserves installer check: $required"
}
Assert (-not $installer.Contains('test-app-self-test-cause.ps1')) 'does not call the retired installed-process evidence script'
$build = $installer.IndexOf('run: dotnet build tools/AgentBridge.Quality -c Release')
$judge = $installer.IndexOf(' app-self-test-cause --evidence ')
Assert ($build -ge 0 -and $judge -gt $build) 'builds the native installed-process evidence judge before using it'
Assert ($installer -notmatch 'id-token: write|environment: signing|azure/login@') 'installer cannot sign'
Assert ($sign -match "vars.APP_SIGNING == 'true'") 'signing explicitly enabled'
Assert ($sign -match 'environment: signing' -and $sign -match 'id-token: write') 'only signer holds signing identity'
Assert ($sign -match 'name: full-app-publish-win-x64-\$\{\{ env.APP_VERSION \}\}') 'signs same-run published bytes'
Assert ($sign -match '-PackOnly .*?-RequireSignature -SignerEku') 'never rebuilds; signatures fail closed'
Assert ($sign -notmatch 'dotnet (build|publish)|app-self-test.ps1|Start-Process') 'signer never runs app'
Assert ($sign -match 'if: always\(\)' -and $sign -match 'az logout' -and $sign -match 'az account clear') 'always drops Azure session'
Assert ($sign -match 'name: full-app-signed-win-x64-\$\{\{ env.APP_VERSION \}\}') 'signed output cannot replace unsigned input'
Write-Output 'PASS: FULL installer provenance, strict x64 checks, isolated opt-in signer; no publication'

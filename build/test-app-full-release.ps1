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
    'public-installed-selftest') {
    Assert ($installer.Contains($required)) "preserves installer check: $required"
}
$stage = [regex]::Match($installer, '(?ms)^        id: installed-selftest-text\r?\n.*?(?=^      -|\z)').Value
$command = [regex]::Match($stage, '(?m)^        run: (?<command>[^\r\n]+)').Groups['command'].Value
if ($command -eq '|') {
    $command = [regex]::Match($stage, '(?ms)^        run: \|\r?\n(?<command>.*)').Groups['command'].Value -replace '(?m)^          ', ''
}
Assert (-not [string]::IsNullOrWhiteSpace($command)) 'installed diagnostic staging exists'
$scratch = Join-Path ([IO.Path]::GetTempPath()) "app-full-diagnostics-$([guid]::NewGuid().ToString('N'))"
$savedTemp = $env:RUNNER_TEMP
New-Item -ItemType Directory -Path "$scratch/selftest/installed" -Force | Out-Null
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $env:RUNNER_TEMP = $scratch
    '{"failed":true,"exitCode":1,"failedChecks":["PRIVATE-DIAGNOSTIC"],"stderr":"PRIVATE-DIAGNOSTIC"}' |
        Set-Content -LiteralPath "$scratch/selftest/installed/app-exit-cause.json"
    foreach ($name in 'result.json', 'distribution-evidence.json') {
        '{"message":"PRIVATE-DIAGNOSTIC"}' | Set-Content -LiteralPath "$scratch/selftest/installed/$name"
    }
    foreach ($name in 'app.stderr.log', 'app.log', 'setup.log', 'app-crash-analysis.txt') {
        'PRIVATE-DIAGNOSTIC' | Set-Content -LiteralPath "$scratch/selftest/installed/$name"
    }
    '{"path":"PRIVATE-DIAGNOSTIC"}' | Set-Content -LiteralPath "$scratch/selftest/installer-input.json"
    $global:LASTEXITCODE = 0
    $said = @(& ([scriptblock]::Create($command)) 6>&1) -join "`n"
    Assert ($LASTEXITCODE -eq 0) 'valid installed evidence stages successfully'
    $files = @(Get-ChildItem -LiteralPath "$scratch/public-installed-selftest" -File -Recurse)
    $public = @($files | ForEach-Object { $_.Name; Get-Content -LiteralPath $_.FullName -Raw }) -join "`n"
    Assert ("$public`n$said" -notmatch 'PRIVATE-DIAGNOSTIC') 'public installed diagnostics never expose raw JSON or logs'
    Assert ($files.Count -eq 1 -and $files[0].Name -eq 'attempt-1.json') 'only rebuilt installed evidence is published'
    $summary = Get-Content -LiteralPath $files[0].FullName -Raw | ConvertFrom-Json -AsHashtable
    Assert ($summary.Count -eq 4 -and $summary.failed -eq $true -and $summary.exitCode -eq 1 -and
        $summary.failedCheckCount -eq 1 -and $summary.resultPresent -eq $true) 'retains typed installed failure evidence'
} finally {
    $env:RUNNER_TEMP = $savedTemp
    Pop-Location
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
Assert ($installer.Contains('./quality/stage-ci-diagnostics.ps1 -Kind selftest -Results "$env:RUNNER_TEMP/selftest/installed" -Out "$env:RUNNER_TEMP/public-installed-selftest"')) 'uses shared installed diagnostic sanitizer'
Assert ($installer.Contains("if: always() && runner.environment == 'github-hosted' && steps.installed-selftest-text.outcome == 'success'")) 'publishes only successful hosted diagnostic staging'
Assert (-not $installer.Contains('test-app-self-test-cause.ps1')) 'does not call the retired installed-process evidence script'
$build = $installer.IndexOf('run: dotnet build tools/AgentBridge.Quality -c Release')
$judge = $installer.IndexOf(' app-self-test-cause --evidence ')
Assert ($build -ge 0 -and $judge -gt $build) 'builds the native installed-process evidence judge before using it'
Assert ($installer -notmatch 'id-token: write|environment: signing|azure/login@') 'installer cannot sign'
Assert ($sign -match "vars.APP_SIGNING == 'true'") 'signing explicitly enabled'
Assert ($sign -match 'environment: signing' -and $sign -match 'id-token: write') 'only signer holds signing identity'
Assert ($sign -match 'name: full-app-publish-win-x64-\$\{\{ env.APP_VERSION \}\}') 'signs same-run published bytes'
Assert ($sign -match '-PackOnly .*?-RequireSignature -SignerEku') 'never rebuilds; signatures fail closed'
$signWithoutNotesBuild = $sign -replace '(?m)^        run: dotnet build tools/AgentBridge\.Quality -c Release\r?$', ''
Assert ($signWithoutNotesBuild -notmatch 'dotnet (build|publish)|app-self-test.ps1|Start-Process') 'signer builds only the notes tool, never runs app'
Assert ($sign -match 'if: always\(\)' -and $sign -match 'az logout' -and $sign -match 'az account clear') 'always drops Azure session'
Assert ($sign -match 'name: full-app-signed-win-x64-\$\{\{ env.APP_VERSION \}\}') 'signed output cannot replace unsigned input'
$readme = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\quality\README.md') -Raw
$caller = [regex]::Match($readme, '(?s)Its caller must grant(?<permissions>.*?)\.')
Assert $caller.Success 'FULL caller permission contract exists'
foreach ($permission in [regex]::Matches($text, '(?m)^      (?<scope>[a-z-]+): (?<level>read|write)\r?$')) {
    $scope = $permission.Groups['scope'].Value
    $level = $permission.Groups['level'].Value
    $allowed = if ($level -eq 'read') { 'read|write' } else { 'write' }
    Assert ($caller.Groups['permissions'].Value -match ('`' + [regex]::Escape($scope) + ': (' + $allowed + ')`')) "documented FULL caller grants $scope at least $level"
}
Write-Output 'PASS: FULL installer provenance, strict x64 checks, isolated opt-in signer; no publication'

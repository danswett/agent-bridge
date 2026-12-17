# Offline contract fixtures; only the metadata guard runs, with a fake gh.
#Requires -Version 7
[CmdletBinding()]
param([string]$Workflow = (Join-Path $PSScriptRoot '..\.github\workflows\app-full.yml'))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Assert($Condition, [string]$Message) {
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
}
$text = Get-Content -LiteralPath $Workflow -Raw
Assert ($text -match '(?m)^  workflow_call:') 'preparation is callable only'
Assert ($text -notmatch '(?m)^  (push|pull_request|workflow_run|workflow_dispatch):') 'no independent trigger'
$app = [regex]::Match($text, '(?ms)^  app:\r?\n.*?(?=^  [a-z][a-z-]*:|\z)').Value
Assert ($text -notmatch '(?m)^\s+(contents|attestations): write') 'no release authority'
Assert ($app -notmatch 'id-token: write|environment: signing') 'app has no signing identity'
Assert ($text -match 'ref: \$\{\{ needs.verify.outputs.tested \}\}') 'checkout uses verified source'
Assert ($text -match 'APP_VERSION: \$\{\{ needs.verify.outputs.version \}\}') 'version uses verified FAST counter'
Assert ($text -notmatch 'github\.(sha|run_number)') 'never substitute caller source or FULL counter'
foreach ($command in 'pack-app.ps1', 'app-ci-self-test.ps1') {
    Assert ($text.Contains("./build/$command")) "calls $command"
}
Assert ($text.Contains('dotnet run --project tools/AgentBridge.Quality -c Release -- app-ci-sbom --publish')) 'calls native app-ci-sbom'
Assert (-not $text.Contains('./build/app-ci-sbom.ps1')) 'does not call the retired SBOM script'
Assert ($text -notmatch 'continue-on-error:') 'x64 self-test and SBOM failures are strict'
Assert ($text -notmatch 'publish-prerelease.ps1|actions/attest@') 'no release activation'
Assert ($text -match 'if-no-files-found: error') 'missing output fails closed'
$snapshot = $text.IndexOf('name: Published bytes for later signing integration')
$selftest = $text.IndexOf('name: Published x64 self-test')
Assert ($snapshot -ge 0 -and $selftest -ge 0 -and $snapshot -lt $selftest) 'snapshot signing input before running the app'
$root = Split-Path $PSScriptRoot -Parent
$catalog = Get-Content -LiteralPath (Join-Path $root 'quality\catalog.yml') -Raw
$covered = @{}
foreach ($where in [regex]::Matches($catalog, '(?m)^    where: (?<value>[^\r\n]+)')) {
    $file = ''
    foreach ($item in $where.Groups['value'].Value -split '[,;]') {
        $entry = $item.Trim()
        if ($entry -match '^(?<file>\S+\.ya?ml)(?: (?<job>.*))?$') {
            $file = $Matches.file
            $entry = $Matches['job']
        }
        if ($file -eq 'app-full.yml') { $covered[$entry] = $true }
    }
}
foreach ($job in [regex]::Matches($text, '(?m)^  (?<job>verify|app|app-installer|sign):')) {
    Assert ($covered.ContainsKey($job.Groups['job'].Value)) 'catalog covers each preparatory workflow job'
}
$inventory = Get-Content -LiteralPath (Join-Path $root 'tests\AgentBridge.Quality.Tests\MergeRuleTests.cs') -Raw
$excluded = [regex]::Match($inventory, '(?s)string\[\] OnlyOnTheDefaultBranchOrByHand\s*=\s*\[(?<names>.*?)\];')
Assert ($excluded.Groups['names'].Value.Contains('"FULL app preparation"')) 'callable definition is excluded from PR workflow inventory'
$match = [regex]::Match($text, '(?ms)        run: \|\r?\n(?<script>(?:          [^\r\n]*(?:\r?\n|$))+)')
Assert $match.Success 'metadata guard exists'
$guard = [scriptblock]::Create(($match.Groups['script'].Value -replace '(?m)^          ', ''))
$scratch = Join-Path ([IO.Path]::GetTempPath()) "app-full-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $scratch | Out-Null
$saved = @{}
foreach ($key in 'FAST_RUN_ID', 'EXPECTED_SHA', 'REPOSITORY', 'GITHUB_OUTPUT') {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
}
try {
    $env:FAST_RUN_ID = '4242'
    $env:EXPECTED_SHA = 'a' * 40
    $env:REPOSITORY = 'fixture/repository'
    $env:GITHUB_OUTPUT = Join-Path $scratch 'output'
    $script:metadata = @{
        id = 4242; run_number = 9876; head_sha = $env:EXPECTED_SHA
        head_branch = 'main'; event = 'push'; conclusion = 'success'; status = 'completed'
        path = '.github/workflows/ci.yml'; head_repository = @{ full_name = $env:REPOSITORY }
    }
    $script:ghFails = $false
    function gh {
        Assert (($args -join ' ') -eq 'api repos/fixture/repository/actions/runs/4242') 'read only the supplied FAST run'
        $global:LASTEXITCODE = if ($script:ghFails) { 1 } else { 0 }
        $script:metadata | ConvertTo-Json -Depth 3
    }
    function Run-Guard([bool]$Pass) {
        if (Test-Path -LiteralPath $env:GITHUB_OUTPUT) { Remove-Item -LiteralPath $env:GITHUB_OUTPUT }
        $failure = $null
        try { & $guard } catch { $failure = $_ }
        if ($Pass) {
            if ($failure) { throw $failure }
            $output = Get-Content -LiteralPath $env:GITHUB_OUTPUT -Raw
            Assert ($output.Contains("tested=$env:EXPECTED_SHA") -and $output.Contains('version=0.1.9876')) 'bind source and version'
        } else {
            Assert ($null -ne $failure) 'invalid FAST evidence fails'
            Assert (-not (Test-Path -LiteralPath $env:GITHUB_OUTPUT)) 'failure emits no trusted outputs'
        }
    }
    Run-Guard $true
    foreach ($case in @(
        @('id', 4243), @('run_number', 0), @('run_number', 'invalid'),
        @('head_sha', ('b' * 40)), @('head_branch', 'topic'), @('event', 'pull_request'),
        @('conclusion', 'failure'), @('status', 'in_progress'),
        @('path', '.github/workflows/full.yml'), @('head_repository', @{ full_name = 'foreign/repository' })
    )) {
        $old = $script:metadata[$case[0]]
        $script:metadata[$case[0]] = $case[1]
        Run-Guard $false
        $script:metadata[$case[0]] = $old
    }
    $script:ghFails = $true
    Run-Guard $false
    $script:ghFails = $false
    $env:FAST_RUN_ID = 'not-a-run'
    Run-Guard $false
    $env:FAST_RUN_ID = '4242'
    $env:EXPECTED_SHA = 'main'
    Run-Guard $false
    Write-Output 'PASS: callable graph; strict helpers; exact FAST source/version; 13 invalid evidence cases'
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key], 'Process') }
    Remove-Item -LiteralPath $scratch -Recurse
}

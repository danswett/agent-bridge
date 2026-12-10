#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$workflow = Get-Content -Raw (Join-Path $root '.github' 'workflows' 'ci.yml')
function Require([bool]$ok, [string]$message) { if (-not $ok) { throw $message } }
$worker = Get-Content -Raw (Join-Path $PSScriptRoot 'product-test-shards.ps1')
$step = [regex]::Match($worker, '(?m)^\s*(\$command = dotnet \$QualityDll dotnet-test-command .+)$')
Require ($step.Success -and $workflow.Contains('agent-bridge-quality.dll product-test-shards --target')) 'The workflow must use the native product shard executor.'
$QualityDll = Join-Path $root 'tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll'
$target = $env:DOTNET_TARGET
$filter = $env:TEST_FILTER
Push-Location $root
try {
    $env:DOTNET_TARGET = 'selected.slnf'
    $env:TEST_FILTER = 'Category!=Process&Category!=Network'
    $job = @{ Target = $env:DOTNET_TARGET; Filter = $env:TEST_FILTER; Results = 'TestResults' }
    $argument = " --filter `"$env:TEST_FILTER`""
    . ([scriptblock]::Create($step.Groups[1].Value))
    Require ($LASTEXITCODE -eq 0) 'The native crash command builder must succeed.'
    $command = $command | ConvertFrom-Json
    Require ($command -match '(?:^|\s)--blame-crash(?:\s|$)') 'Product crashes must record the active test with --blame-crash.'
    Require ($command -match '--blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none') 'The existing hang watchdog must stay unchanged, with hang dumps off.'
    Require ($command.Contains('--filter "Category!=Process&Category!=Network"')) 'Crash diagnostics must preserve the test filter.'
    Require ($command.Contains('dotnet test "selected.slnf" -c Release --no-build')) 'Crash diagnostics must preserve the selected target and build mode.'
    $env:DOTNET_TARGET = 'AgentBridge.slnx'
    $env:TEST_FILTER = ''
    $job.Target = $env:DOTNET_TARGET
    $argument = ''
    . ([scriptblock]::Create($step.Groups[1].Value))
    Require ($LASTEXITCODE -eq 0) 'The native crash command builder must succeed without a filter.'
    $command = $command | ConvertFrom-Json
    Require ($command -match '^dotnet test "AgentBridge.slnx" .* --blame-crash$') 'The unfiltered whole solution must also record crashes.'
    Require (-not $command.Contains('--filter')) 'Whole-solution runs must not gain a test filter.'
    $hang = [regex]::Match($workflow, '(?ms)^      - name: Keep public hang outcomes, never raw sequences or dumps\r?\n.*?(?=^      - name:)')
    Require $hang.Success 'The public hang diagnostics upload must exist.'
    Require ($hang.Value.Contains("failure() && steps.public-results.outcome == 'success'")) 'Public hang diagnostics require successfully rebuilt results.'
    Require ($hang.Value -match '(?m)^          path: \$\{\{ runner.temp \}\}/public-product-results/trx/\r?$') 'Public hang diagnostics must use rebuilt TRX only.'
    $runner = Get-Content -Raw (Join-Path $PSScriptRoot 'run.ps1')
    Require ($runner.Contains('$command = dotnet $tool dotnet-test-command $s.runCommand')) 'The local quality runner must use the shared crash command builder.'
    Write-Host 'PASS: product and local quality crash diagnostics preserve test selection and hang settings.'
}
finally {
    $env:DOTNET_TARGET = $target
    $env:TEST_FILTER = $filter
    Pop-Location
}

#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$workflow = Get-Content -Raw (Join-Path $root '.github' 'workflows' 'ci.yml')
function Require([bool]$ok, [string]$message) { if (-not $ok) { throw $message } }
Push-Location $root
try {
    $hang = [regex]::Match($workflow, '(?ms)^      - name: Keep public hang outcomes, never raw sequences or dumps\r?\n.*?(?=^      - name:)')
    Require $hang.Success 'The public hang diagnostics upload must exist.'
    Require ($hang.Value.Contains("failure() && steps.public-results.outcome == 'success'")) 'Public hang diagnostics require successfully rebuilt results.'
    Require ($hang.Value -match '(?m)^          path: \$\{\{ runner.temp \}\}/public-product-results/trx/\r?$') 'Public hang diagnostics must use rebuilt TRX only.'
    $runner = Get-Content -Raw (Join-Path $PSScriptRoot 'run.ps1')
    Require ($runner.Contains('$command = dotnet $tool dotnet-test-command $s.runCommand')) 'The local quality runner must use the shared crash command builder.'
    Write-Host 'PASS: product and local quality crash diagnostics preserve test selection and hang settings.'
}
finally {
    Pop-Location
}

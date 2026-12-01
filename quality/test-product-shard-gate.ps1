#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) "ab-shard-gate-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $root | Out-Null
$names = 'PLAN_RESULT', 'PRODUCT_SELECTED', 'WHOLE_RING', 'PRODUCT_OS', 'PRODUCT_RESULT', 'GITHUB_SHA', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT'
$saved = @{}
foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    $env:PLAN_RESULT = 'success'; $env:PRODUCT_SELECTED = 'true'; $env:WHOLE_RING = 'false'
    $env:GITHUB_SHA = 'a' * 40; $env:GITHUB_RUN_ID = '123'; $env:GITHUB_RUN_ATTEMPT = '2'
    foreach ($case in 'complete', 'linux-only', 'missing-os', 'missing-shard', 'duplicate', 'failed', 'cancelled', 'foreign-run', 'foreign-sha', 'future-attempt', 'arm-failure', 'arm-cancelled', 'unselected', 'selected-skip') {
        $dir = New-Item -ItemType Directory (Join-Path $root $case)
        $env:PRODUCT_OS = $case -eq 'linux-only' ? '["ubuntu-latest"]' : '["ubuntu-latest","windows-latest","windows-11-arm"]'
        $env:PRODUCT_RESULT = $case -eq 'arm-failure' ? 'failure' : 'success'
        $env:PRODUCT_SELECTED = $case -eq 'unselected' ? 'false' : 'true'
        if ($case -in 'unselected', 'selected-skip') { $env:PRODUCT_RESULT = 'skipped' }
        $index = 0
        foreach ($os in @($env:PRODUCT_OS | ConvertFrom-Json)) {
            foreach ($shard in 1..$(if ($os -eq 'windows-11-arm') { 1 } else { 4 })) {
                if ($case -in 'unselected', 'selected-skip' -or ($case -eq 'missing-os' -and $os -eq 'windows-latest') -or
                    ($case -eq 'missing-shard' -and $os -eq 'windows-latest' -and $shard -eq 4)) { continue }
                $row = @{ os = $os; shard = $shard; status = 'success'; sha = $env:GITHUB_SHA; run = '123'; attempt = 1 }
                if ($index -eq 0) {
                    switch ($case) {
                        'duplicate' { $row.shard = 2 }
                        'failed' { $row.status = 'failure' }
                        'cancelled' { $row.status = 'cancelled' }
                        'foreign-run' { $row.run = '122' }
                        'foreign-sha' { $row.sha = 'b' * 40 }
                        'future-attempt' { $row.attempt = 3 }
                    }
                }
                if ($os -eq 'windows-11-arm' -and $case -in 'arm-failure', 'arm-cancelled') { $row.status = $case -eq 'arm-failure' ? 'failure' : 'cancelled' }
                $slot = New-Item -ItemType Directory (Join-Path $dir.FullName "$index")
                $row | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $slot.FullName 'result.json')
                $index++
            }
        }
        $refused = $false
        try { & (Join-Path $PSScriptRoot 'product-shard-gate.ps1') -Results $dir.FullName } catch { $refused = $true }
        if ($refused -ne ($case -notin 'complete', 'linux-only', 'arm-failure', 'unselected')) { throw "Shard completeness case failed: $case" }
    }
    Write-Host 'PASS product shard completeness: missing whole OS, missing/duplicate/failed/cancelled shards, stale identity and exact Arm64 waiver.'
} finally {
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-Item -LiteralPath $root -Recurse -Force
}

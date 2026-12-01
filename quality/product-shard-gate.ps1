#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_SHA -cnotmatch '^[0-9a-f]{40}$' -or $env:GITHUB_RUN_ID -cnotmatch '^[1-9][0-9]*$' -or
    $env:GITHUB_RUN_ATTEMPT -cnotmatch '^[1-9][0-9]*$') { throw 'Missing CI identity.' }
if ($env:PLAN_RESULT -cne 'success' -or $env:PRODUCT_SELECTED -cnotin @('true', 'false') -or
    $env:WHOLE_RING -cnotin @('true', 'false')) { throw 'The product selection is unavailable.' }
$files = @(if (Test-Path -LiteralPath $Results) { Get-ChildItem -LiteralPath $Results -Recurse -File -Filter result.json })
if ($env:PRODUCT_SELECTED -ceq 'false' -and $env:WHOLE_RING -ceq 'false') {
    if ($files.Count -or $env:PRODUCT_RESULT -cne 'skipped') { throw 'Unselected product work ran.' }
    Write-Host 'No product work was selected.'
    return
}
$expected = @{}
$oses = @($env:PRODUCT_OS | ConvertFrom-Json)
if (-not $oses.Count -or @($oses | Select-Object -Unique).Count -ne $oses.Count) { throw 'Missing or duplicate product OS plan.' }
foreach ($os in $oses) {
    if ($os -cnotin @('ubuntu-latest', 'windows-latest', 'windows-11-arm')) { throw 'Unknown product OS.' }
    foreach ($shard in 1..$(if ($os -ceq 'windows-11-arm') { 1 } else { 4 })) { $expected["$os/$shard"] = $os }
}
if ($files.Count -ne $expected.Count) { throw 'Missing or extra product shard evidence.' }
$seen = @{}
$armFailure = $false
foreach ($file in $files) {
    $row = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
    $key = "$($row.os)/$($row.shard)"
    if (-not $expected.ContainsKey($key) -or $seen.ContainsKey($key) -or
        $row.sha -cne $env:GITHUB_SHA -or $row.run -cne $env:GITHUB_RUN_ID -or
        "$($row.attempt)" -cnotmatch '^[1-9][0-9]*$' -or [long]$row.attempt -gt [long]$env:GITHUB_RUN_ATTEMPT -or
        ($row.status -cne 'success' -and -not ($row.os -ceq 'windows-11-arm' -and $row.status -ceq 'failure'))) {
        throw 'Stale, duplicate, foreign or failed product shard evidence.'
    }
    $armFailure = $armFailure -or $row.status -ceq 'failure'
    $seen[$key] = $true
}
if ($env:PRODUCT_RESULT -cne $(if ($armFailure) { 'failure' } else { 'success' })) { throw 'Product result disagrees with shard evidence.' }
Write-Host 'Every planned product shard completed; only the exact existing Arm64 failure waiver is permitted.'

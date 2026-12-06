#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Trx)
$ErrorActionPreference = 'Stop'
$helper = Join-Path $PSScriptRoot 'stage-ci-diagnostics.ps1'
$scratch = Join-Path ([IO.Path]::GetTempPath()) "ab-public-diagnostics-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $scratch | Out-Null
$coverage = '<coverage line-rate="0.5" branch-rate="0.25" lines-covered="10" lines-valid="20" branches-covered="1" branches-valid="4"><sources><source>C:\Users\quagga\ZEBRABOX</source></sources><packages><class filename="/home/quokka/private.cs" name="okapi" /></packages></coverage>'
$cause = '{"failed":true,"exitCode":1,"failedChecks":["C:\\Users\\quagga","ZEBRABOX"],"stderr":"\\\\private\\share /home/quokka","okapi":{"path":"C:\\private"}}'
function Run-Diagnostics([string]$Kind, [string]$Name, [string]$Xml = $coverage, [string]$Json = $cause) {
    $root = Join-Path $scratch $Name
    $input = Join-Path $root 'input'
    $retry = Join-Path $root 'retry'
    New-Item -ItemType Directory $input, $retry -Force | Out-Null
    $Trx | Set-Content -LiteralPath (Join-Path $input 'quagga_ZEBRABOX.trx')
    if ($Xml) { $Xml | Set-Content -LiteralPath (Join-Path $input 'coverage.cobertura.xml') }
    foreach ($directory in $input, $retry) {
        $Json | Set-Content -LiteralPath (Join-Path $directory 'app-exit-cause.json')
        '{"path":"C:\\Users\\quagga"}' | Set-Content -LiteralPath (Join-Path $directory 'result.json')
        'ZEBRABOX C:\Users\quagga /home/quokka' | Set-Content -LiteralPath (Join-Path $directory 'app.log')
    }
    $out = Join-Path $root 'out'
    $said = @(& $helper -Kind $Kind -Results $input -RetryResults $retry -Out $out 6>&1) -join "`n"
    [pscustomobject]@{ Code = $LASTEXITCODE; Said = $said; Out = $out; Input = $input }
}
function Check-Public($Case) {
    if ($Case.Code) { throw "Expected rebuilt diagnostics: $($Case.Said)" }
    $files = @(Get-ChildItem -LiteralPath $Case.Out -File -Recurse)
    $bytes = ($files | ForEach-Object { $_.Name; Get-Content -LiteralPath $_.FullName -Raw }) -join "`n"
    if ("$bytes`n$($Case.Said)" -match 'zebrabox|quagga|quokka|okapi|C:\\|/home/|\\\\private|computerName|runUser|StdOut|StackTrace') {
        throw 'Private diagnostic content survived.'
    }
}
try {
    $r = Run-Diagnostics 'coverage' 'coverage'
    Check-Public $r
    $summary = Get-Content -LiteralPath (Join-Path $r.Out 'coverage-summary.json') -Raw | ConvertFrom-Json -AsHashtable
    if ($summary.Count -ne 7 -or $summary['lines-covered'] -ne 10 -or
        @(Get-ChildItem -LiteralPath $r.Out -Recurse -Filter *.trx).Count -ne 1) { throw 'Coverage counts or safe TRX lost.' }
    $r = Run-Diagnostics 'selftest' 'selftest'
    Check-Public $r
    $files = @(Get-ChildItem -LiteralPath $r.Out -File)
    $first = Get-Content -LiteralPath $files[0].FullName -Raw | ConvertFrom-Json -AsHashtable
    if ($files.Count -ne 2 -or $first.Count -ne 4 -or -not $first.failed -or $first.exitCode -ne 1 -or
        $first.failedCheckCount -ne 2 -or -not $first.resultPresent) { throw 'Self-test failure/retry evidence lost.' }
    foreach ($bad in '<coverage', ($coverage.Replace('0.5', 'quagga')), ($coverage.Replace('0.5', 'NaN')),
        ($coverage.Replace('lines-covered="10"', 'lines-covered="1.5"')), ("<!DOCTYPE coverage [<!ENTITY x 'private'>]>" + $coverage)) {
        $r = Run-Diagnostics 'coverage' ([guid]::NewGuid().ToString('N')) $bad
        if ($r.Code -ne 1 -or (Test-Path -LiteralPath $r.Out) -or $r.Said -match 'quagga|ZEBRABOX|C:\\') { throw 'Unsafe coverage did not fail closed.' }
    }
    foreach ($json in '{"failed":false,"exitCode":0,"failedChecks":[]}', '{"failed":true,"exitCode":null,"failedChecks":[]}') {
        $r = Run-Diagnostics 'selftest' ([guid]::NewGuid().ToString('N')) $coverage $json
        Check-Public $r
        $actual = Get-Content -LiteralPath (Join-Path $r.Out 'attempt-1.json') -Raw | ConvertFrom-Json
        $expected = $json | ConvertFrom-Json
        if ($actual.failed -ne $expected.failed -or $actual.exitCode -ne $expected.exitCode -or $actual.failedCheckCount -ne 0) { throw 'Success/timeout evidence changed.' }
    }
    foreach ($bad in '{', ($cause.Replace('true', '"quagga"')), ($cause.Replace('"exitCode":1', '"exitCode":"C:\\Users\\quagga"')), '{}') {
        $r = Run-Diagnostics 'selftest' ([guid]::NewGuid().ToString('N')) $coverage $bad
        if ($r.Code -ne 1 -or (Test-Path -LiteralPath $r.Out) -or $r.Said -match 'quagga|ZEBRABOX|C:\\') { throw 'Unsafe self-test did not fail closed.' }
    }
    $r = Run-Diagnostics 'coverage' 'missing-coverage' ''
    Check-Public $r
    if ((Get-Content -LiteralPath (Join-Path $r.Out 'coverage-summary.json') -Raw | ConvertFrom-Json).available) { throw 'Missing coverage was invented.' }
    & $helper -Kind 'coverage' -Results $r.Input -Out $r.Out *> $null
    if ($LASTEXITCODE -ne 1 -or -not (Test-Path -LiteralPath (Join-Path $r.Out 'coverage-summary.json'))) { throw 'Existing staging was not left alone.' }
    Remove-Item -LiteralPath (Join-Path $r.Input 'app-exit-cause.json')
    $absent = Join-Path $scratch 'absent'
    & $helper -Kind 'selftest' -Results $r.Input -Out $absent *> $null
    if ($LASTEXITCODE -ne 1 -or (Test-Path -LiteralPath $absent)) { throw 'Missing self-test evidence was published.' }
    Write-Host 'PASS: public coverage/self-test diagnostics retain typed evidence only, including retries; malformed/stale inputs fail closed.'
} finally { Remove-Item -LiteralPath $scratch -Recurse -Force }

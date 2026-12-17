#Requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidateSet('coverage', 'selftest')][string]$Kind,
    [Parameter(Mandatory)][string]$Results,
    [Parameter(Mandatory)][string]$Out,
    [string]$RetryResults
)
$ErrorActionPreference = 'Stop'
$owned = $false
function Assert-Unlinked([string]$Path) {
    for ($item = Get-Item -LiteralPath $Path; $item; $item = $item -is [IO.FileInfo] ? $item.Directory : $item.Parent) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked diagnostic input refused.' }
    }
}
try {
    if (Test-Path -LiteralPath $Out) { throw 'Fresh output required.' }
    Assert-Unlinked $Results
    $Out = (New-Item -ItemType Directory -Path $Out).FullName
    $owned = $true
    if ($Kind -eq 'coverage') {
        & (Join-Path $PSScriptRoot 'stage-test-results.ps1') -Results $Results -Out (Join-Path $Out 'trx')
        if ($LASTEXITCODE) { throw 'No publishable test results.' }
        $safe = [ordered]@{ available = $false }
        $path = Join-Path $Results 'coverage.cobertura.xml'
        if (Test-Path -LiteralPath $path) {
            Assert-Unlinked $path
            $settings = [Xml.XmlReaderSettings]::new()
            $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
            $settings.XmlResolver = $null
            $reader = [Xml.XmlReader]::Create($path, $settings)
            try {
                $xml = [Xml.XmlDocument]::new()
                $xml.XmlResolver = $null
                $xml.Load($reader)
            } finally { $reader.Dispose() }
            if ($xml.DocumentElement.Name -cne 'coverage') { throw 'Unknown coverage format.' }
            $safe.available = $true
            foreach ($name in 'line-rate', 'branch-rate', 'lines-covered', 'lines-valid', 'branches-covered', 'branches-valid') {
                [decimal]$value = 0
                if (-not [decimal]::TryParse($xml.DocumentElement.GetAttribute($name), [Globalization.NumberStyles]::AllowDecimalPoint,
                    [cultureinfo]::InvariantCulture, [ref]$value) -or $value -lt 0 -or
                    ($name.EndsWith('-rate') ? $value -gt 1 : $value -ne [decimal]::Truncate($value))) { throw 'Invalid coverage count.' }
                $safe[$name] = $value
            }
        }
        $safe | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Out 'coverage-summary.json')
    } else {
        $published = 0
        foreach ($source in @($Results, $RetryResults) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }) {
            Assert-Unlinked $source
            $path = Join-Path $source 'app-exit-cause.json'
            if (-not (Test-Path -LiteralPath $path)) { continue }
            Assert-Unlinked $path
            $cause = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
            if ($cause.failed -isnot [bool] -or $cause.failedChecks -isnot [array] -or -not $cause.ContainsKey('exitCode') -or
                ($null -ne $cause.exitCode -and $cause.exitCode -isnot [long] -and $cause.exitCode -isnot [int])) { throw 'Invalid self-test evidence.' }
            # Never copy free text, unknown keys, paths or filenames.
            $published++
            $attempt = $source -eq $Results ? 1 : 2
            [ordered]@{ failed = $cause.failed; exitCode = $cause.exitCode; failedCheckCount = $cause.failedChecks.Count
                resultPresent = (Test-Path -LiteralPath (Join-Path $source 'result.json') -PathType Leaf) } |
                ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Out "attempt-$attempt.json")
        }
        if (-not $published) { throw 'No self-test evidence.' }
    }
    Write-Host 'Public diagnostics rebuilt; original files are not published.'
    exit 0
} catch {
    if ($owned) { Remove-Item -LiteralPath $Out -Recurse -Force }
    Write-Host '::error title=Public diagnostic staging::input refused; no diagnostic artifact is publishable.'
    exit 1
}
